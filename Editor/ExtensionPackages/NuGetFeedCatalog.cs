#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using T3.Core.Compilation;
using T3.Core.Logging;

/* Nested types of the catalog (Extension) are used unqualified throughout. */
using static T3.Editor.ExtensionPackages.ExtensionCatalog;

namespace T3.Editor.ExtensionPackages;

/// <summary>
/// Reads TiXL extension packages from NuGet v3 feeds for the <see cref="ExtensionCatalog"/>. A feed location is the
/// service index URL of a remote v3 feed (nuget.org is built in, custom feeds come from <see cref="FeedSettings"/>)
/// or the path of a local folder feed. Remote feeds are listed through their search resource; local folders are
/// listed by reading each .nupkg's nuspec. Downloads go through <c>FindPackageByIdResource</c>, which serves remote
/// feeds from their flat container and folder feeds from disk.
/// <para>Discovery and compatibility follow a publishing convention: packages declare packageType
/// <c>TixlOperatorPackage</c> (the installer validates it again at staging) and a <c>tixl-{major}.{minor}</c> tag
/// matching the running editor (tixl-4.4 for TiXL 4.4.x). Installer/pack-extensions.py writes the tag automatically
/// and documents the contract for third-party packers.</para>
/// </summary>
internal static class NuGetFeedCatalog
{
    /** The built-in feed queried alongside the release index. Its failure is a per-source error, never fatal. */
    public const string NuGetOrgIndexUrl = "https://api.nuget.org/v3/index.json";

    /** The source label the Extensions page shows for entries of the built-in feed. */
    public const string BuiltInSourceLabel = "nuget.org";

    /** Search narrows server-side on this tag; compatibility is decided client-side per <see cref="IsCompatible"/>. */
    public const string DiscoveryTag = "tixl";

    /** Prefix of the editor-compatibility tag, completed with the editor's major.minor (tixl-4.4). */
    public const string CompatibilityTagPrefix = "tixl-";

    /** The package type a feed entry must declare to be listed; the installer validates it again at staging. */
    public const string PackageType = "TixlOperatorPackage";

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /** The compatibility tag of the running editor, e.g. tixl-4.4. */
    public static string CompatibilityTag =>
        $"{CompatibilityTagPrefix}{RuntimeAssemblies.Version.Major}.{RuntimeAssemblies.Version.Minor}";

    /** Lists the extension packages of one feed location; problems surface in the result's Error, never fatal. */
    public static async Task<FeedListResult> ListAsync(string location, string label)
    {
        try
        {
            if (FeedSettings.IsFolderFeed(location))
                return ListFolderFeed(location);

            return await ListRemoteFeedAsync(location, label);
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // v1 supports anonymous feeds only; a feed wanting auth (e.g. GitHub Packages) stays a per-source notice.
            return new FeedListResult([], "The feed requires authentication, which is not supported.");
        }
        catch (Exception e)
        {
            return new FeedListResult([], DescribeError(e));
        }
    }

    /** Lists a local folder feed by reading the nuspec of every .nupkg in the folder. */
    private static FeedListResult ListFolderFeed(string location)
    {
        var folder = ResolveFolder(location);
        if (folder == null)
            return new FeedListResult([], $"The folder {location} does not exist.");

        var extensions = new List<Extension>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.nupkg"))
        {
            (string, string, string, string[], string, string) identity;
            try
            {
                identity = ExtensionCatalog.ReadPackageIdentity(path);
            }
            catch (Exception e)
            {
                Log.Debug($"Extensions: skipping {Path.GetFileName(path)} in the folder feed: {e.Message}");
                continue;
            }

            var (id, title, version, platforms, description, licence) = identity;
            if (!platforms.Contains(InstalledExtensions.CurrentPlatform) && platforms.Length > 0)
                continue;

            var feedUri = ResolveFolder(location)!;
            extensions.Add(new Extension(id, StripOfficialPrefix(id), title, description, licence, platforms,
                                         Size: 0, Sha256: "", version, PackageUri: null,
                                         Source: FeedSettings.LabelForLocation(location),
                                         FeedUri: new Uri(EnsureTrailingSeparator(feedUri)),
                                         Sha512Hex: null));
        }

        return new FeedListResult(extensions, null);
    }

    /** Lists a remote feed: service index, then search, then per-package registration metadata. */
    private static async Task<FeedListResult> ListRemoteFeedAsync(string location, string label)
    {
        var resources = await ReadServiceIndexAsync(location);
        if (resources.SearchUrl == null)
            return new FeedListResult([], "The feed does not offer a NuGet search resource; automatic listing is not possible.");

        var hits = await SearchExtensionsAsync(resources.SearchUrl);
        var extensions = new List<Extension>();
        foreach (var hit in hits)
        {
            if (!IsCompatible(hit, CompatibilityTag))
                continue;

            var version = SelectVersion(hit);
            if (version == null)
                continue;

            var registration = await TryReadRegistrationAsync(resources, hit.Id, version);
            extensions.Add(new Extension(hit.Id, StripOfficialPrefix(hit.Id), hit.Title, hit.Description,
                                         registration?.Licence ?? "unknown licence", PlatformTags(hit.Tags),
                                         Size: 0, Sha256: "", version.ToFullString(),
                                         PackageUri: null, Source: label,
                                         FeedUri: new Uri(location), Sha512Hex: registration?.Sha512Hex));
        }

        return new FeedListResult(extensions, null);
    }

    /** Fetches the feed's v3 service index and picks the search and registration resources. */
    private static async Task<FeedResources> ReadServiceIndexAsync(string location)
    {
        using var document = await ReadJsonAsync(location);
        return SelectFeedResources(document.RootElement);
    }

    /** Queries the feed's search resource page by page for packages tagged with the discovery tag. */
    private static async Task<List<SearchHit>> SearchExtensionsAsync(string searchUrl)
    {
        var hits = new List<SearchHit>();
        var skip = 0;
        const int take = 100;
        const int maxHits = 500;
        while (true)
        {
            var url = $"{searchUrl}?q=tags:{DiscoveryTag}&packageType={PackageType}&prerelease=false&semVerLevel=2.0.0&skip={skip}&take={take}";
            using var document = await ReadJsonAsync(url);
            var page = ParseSearchResponse(document.RootElement);
            var compatible = page.Where(hit => IsCompatible(hit, CompatibilityTag)).ToList();
            hits.AddRange(compatible);
            if (page.Count < take || hits.Count >= maxHits)
                break;

            skip += take;
        }

        return hits;
    }

    /** Downloads the chosen package version to a temporary file, verifying it against the feed's SHA-512 hash. */
    public static async Task<(string Path, string Sha256)> DownloadToTempAsync(Extension extension, Action<string>? report)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tixl-{extension.Name}-{Guid.NewGuid():N}.nupkg");
        try
        {
            var repository = Repository.Factory.GetCoreV3(extension.FeedUri!.IsFile
                                                               ? extension.FeedUri.LocalPath
                                                               : extension.FeedUri.ToString());
            var downloadResource = await repository.GetResourceAsync<FindPackageByIdResource>();
            var version = NuGetVersion.Parse(extension.Version);
            await using (var stream = File.Create(path))
            {
                using var cacheContext = new SourceCacheContext();
                var found = await downloadResource.CopyNupkgToStreamAsync(extension.Id, version, stream, cacheContext,
                                                                          NullLogger.Instance, CancellationToken.None);
                if (!found)
                    throw new InvalidDataException($"{extension.Title} {version} is not available on the feed.");
            }

            await VerifySha512Async(extension, path);
            await using var fileStream = File.OpenRead(path);
            var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(fileStream));
            return (path, sha256);
        }
        catch (Exception)
        {
            File.Delete(path);
            throw;
        }
    }

    /** Checks the downloaded archive against the SHA-512 hash the feed's registration data pinned at listing time. */
    private static async Task VerifySha512Async(Extension extension, string path)
    {
        if (string.IsNullOrEmpty(extension.Sha512Hex))
            return;

        await using var stream = File.OpenRead(path);
        var sha512Hex = Convert.ToHexStringLower(await SHA512.HashDataAsync(stream));
        if (!string.Equals(sha512Hex, extension.Sha512Hex, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The download of {extension.Title} is damaged (checksum differs). Please try again.");
    }

    /** Reads the registration data of one package version for its licence and SHA-512 hash; null when unavailable. */
    private static async Task<PackageRegistration?> TryReadRegistrationAsync(FeedResources resources, string packageId, NuGetVersion version)
    {
        if (resources.RegistrationsUrl == null)
            return null;

        var indexUrl = $"{resources.RegistrationsUrl.TrimEnd('/')}/{packageId.ToLowerInvariant()}/index.json";
        using var index = await ReadJsonAsync(indexUrl);
        var pages = index.RootElement.TryGetProperty("pages", out var pagesElement) ? pagesElement : index.RootElement;
        foreach (var page in EnumeratePages(pagesElement))
        {
            if (page.ValueKind != JsonValueKind.Object)
                continue;

            JsonElement pageDocument;
            var pageElement = page;
            if (page.TryGetProperty("items", out _))
            {
                pageDocument = pageElement;
            }
            else if (page.TryGetProperty("@id", out var pageId))
            {
                using var pageJson = await ReadJsonAsync(pageId.GetString()!);
                pageDocument = pageJson.RootElement.Clone();
            }
            else
            {
                continue;
            }

            foreach (var item in EnumerateItems(pageDocument))
            {
                var registration = ParseRegistration(item, version);
                if (registration != null)
                    return registration;
            }
        }

        return null;
    }

    /** Yields the pages of a registration index: the pages array when present, otherwise the document itself. */
    private static IEnumerable<JsonElement> EnumeratePages(JsonElement element)
        => element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [element];

    /** Reads a JSON property as a string array; missing or non-array properties yield empty. */
    private static string[] ReadStringArray(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
            return [];

        return array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).ToArray();
    }

    /** Reads a JSON property as an array of objects' "name" values (the packageTypes shape of search results). */
    private static string[] ReadObjectNames(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
            return [];

        return array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out _))
                    .Select(item => item.GetProperty("name").GetString() ?? "").ToArray();
    }

    /** Yields the registration items of one page, so <see cref="ParseRegistration"/> can look at each catalog entry. */
    private static IEnumerable<JsonElement> EnumerateItems(JsonElement page)
    {
        if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("items", out var items))
            yield break;

        foreach (var item in items.EnumerateArray())
            yield return item;
    }

    /** Matches a registration item to the wanted version and extracts licence and SHA-512 hash. */
    internal static PackageRegistration? ParseRegistration(JsonElement item, NuGetVersion version)
    {
        if (!item.TryGetProperty("catalogEntry", out var entry) || entry.ValueKind != JsonValueKind.Object)
            return null;

        var entryVersion = entry.TryGetProperty("version", out var entryVersionElement) ? entryVersionElement.GetString() : null;
        if (entryVersion == null || !NuGetVersion.TryParse(entryVersion, out var parsed) || parsed != version)
            return null;

        var licence = entry.TryGetProperty("licenseExpression", out var licenceElement) && licenceElement.ValueKind == JsonValueKind.String
                          ? licenceElement.GetString()
                          : null;

        var isListed = !entry.TryGetProperty("listed", out var listedElement) || listedElement.ValueKind != JsonValueKind.False;
        if (!isListed)
            return null;

        string? sha512Hex = null;
        if (entry.TryGetProperty("packageHash", out var hashElement) && hashElement.ValueKind == JsonValueKind.String
            && string.Equals(entry.TryGetProperty("packageHashAlgorithm", out var algoElement) ? algoElement.GetString() : null,
                             "SHA512", StringComparison.OrdinalIgnoreCase))
        {
            sha512Hex = Convert.ToHexStringLower(Convert.FromBase64String(hashElement.GetString()!));
        }

        return new PackageRegistration(licence, sha512Hex);
    }

    /** Picks the search and registration resources from a v3 service index document. */
    internal static FeedResources SelectFeedResources(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("resources", out var resources))
            return new FeedResources(null, null);

        string? searchUrl = null;
        var searchRank = -1;
        string? registrationsUrl = null;
        var registrationsRank = -1;
        foreach (var resource in resources.EnumerateArray())
        {
            if (resource.ValueKind != JsonValueKind.Object || !resource.TryGetProperty("@id", out var id))
                continue;

            var types = ReadResourceTypes(resource);
            foreach (var type in types)
            {
                if (type.StartsWith("SearchQueryService", StringComparison.Ordinal))
                {
                    // The plain "SearchQueryService" type is the stable resource; /3.x variants are fallbacks.
                    var searchRankForType = type == "SearchQueryService" ? 2 : 1;
                    if (searchRank < searchRankForType)
                    {
                        searchUrl = id.GetString();
                        searchRank = searchRankForType;
                    }
                }

                var registrationsRankForType = type switch
                {
                    "RegistrationsBaseUrl/3.6.0" => 3,
                    "RegistrationsBaseUrl/3.4.0" => 2,
                    "RegistrationsBaseUrl" => 1,
                    _ => type.StartsWith("RegistrationsBaseUrl", StringComparison.Ordinal) ? 1 : 0,
                };
                if (registrationsRankForType > registrationsRank)
                {
                    registrationsUrl = id.GetString();
                    registrationsRank = registrationsRankForType;
                }
            }
        }

        return new FeedResources(searchUrl, registrationsUrl);
    }

    /** Reads the @type of a service-index resource, which the v3 spec allows as a string or an array of strings. */
    private static string[] ReadResourceTypes(JsonElement resource)
    {
        if (!resource.TryGetProperty("@type", out var typeElement))
            return [];

        return typeElement.ValueKind switch
        {
            JsonValueKind.String => [typeElement.GetString()!],
            JsonValueKind.Array => typeElement.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String)
                                                            .Select(t => t.GetString()!).ToArray(),
            _ => [],
        };
    }

    /** Parses a search response into hits; tolerant of feeds that omit optional fields. */
    internal static List<SearchHit> ParseSearchResponse(JsonElement root)
    {
        var hits = new List<SearchHit>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data))
            return hits;

        foreach (var element in data.EnumerateArray())
        {
            var id = element.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            if (string.IsNullOrEmpty(id))
                continue;

            var latestVersion = element.TryGetProperty("version", out var versionElement) ? versionElement.GetString() ?? "" : "";
            var title = element.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String
                            ? titleElement.GetString()!
                            : id;
            var description = element.TryGetProperty("description", out var descriptionElement)
                                  ? descriptionElement.GetString() ?? ""
                                  : "";
            var tags = ReadStringArray(element, "tags");
            var packageTypes = ReadObjectNames(element, "packageTypes");
            var versions = element.TryGetProperty("versions", out var versionsElement) && versionsElement.ValueKind == JsonValueKind.Array
                               ? versionsElement.EnumerateArray()
                                                .Select(v => v.TryGetProperty("version", out var ve) ? ve.GetString() ?? "" : "")
                                                .Where(v => v.Length > 0)
                                                .ToArray()
                               : [];
            if (versions.Length == 0 && latestVersion.Length > 0)
                versions = [latestVersion];

            hits.Add(new SearchHit(id!, latestVersion, title, description, tags, packageTypes, versions));
        }

        return hits;
    }

    /** True when a search hit declares the TiXL package type and a compatibility tag for this editor. */
    internal static bool IsCompatible(SearchHit hit, string compatibilityTag)
    {
        if (!hit.PackageTypes.Contains(PackageType, StringComparer.OrdinalIgnoreCase))
            return false;

        return hit.Tags.Contains(compatibilityTag, StringComparer.OrdinalIgnoreCase);
    }

    /** The newest stable version of a search hit; null when every listed version is a prerelease. */
    internal static NuGetVersion? SelectVersion(SearchHit hit)
    {
        var best = (NuGetVersion?)null;
        foreach (var versionString in hit.ListedVersions)
        {
            if (!NuGetVersion.TryParse(versionString, out var version) || version.IsPrerelease)
                continue;

            if (best == null || version > best)
                best = version;
        }

        return best;
    }

    /** Platform tags of a search hit: dash tags that are not the compatibility tag (tixl, tixl-4.4, win-x64...). */
    internal static string[] PlatformTags(string[] tags)
        => tags.Where(tag => tag.Contains('-') && !tag.StartsWith(CompatibilityTagPrefix, StringComparison.OrdinalIgnoreCase))
               .ToArray();

    /** The extension folder name for a package id: TiXL.Ndi installs as Ndi, anything else installs as itself. */
    private static string StripOfficialPrefix(string packageId)
        => packageId.StartsWith(ExtensionCatalog.OfficialIdPrefix, StringComparison.Ordinal)
               ? packageId[ExtensionCatalog.OfficialIdPrefix.Length..]
               : packageId;

    /** Resolves a feed location to an existing folder path, or null when it is not a folder. */
    private static string? ResolveFolder(string location)
    {
        if (Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.IsFile)
            location = uri.LocalPath;

        location = location.TrimEnd('/', '\\');
        return Directory.Exists(location) ? Path.GetFullPath(location) : null;
    }

    /** A folder URI must end with a separator, or its last segment would be treated as a file name. */
    private static string EnsureTrailingSeparator(string path)
        => path.EndsWith('/') || path.EndsWith('\\') ? path : path + '/';

    /** GETs a JSON document from the feed. */
    private static async Task<JsonDocument> ReadJsonAsync(string url)
    {
        // One retry on a transient failure: the listing walks several requests per source, and a
        // single flaky request used to empty that feed's entries for the whole Extensions page.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var json = await _http.GetStringAsync(url);
                return JsonDocument.Parse(json);
            }
            catch (Exception e) when (attempt == 1 && IsTransientHttpError(e))
            {
                await Task.Delay(500);
            }
        }
    }

    /** Connection-level failures and server-side errors are worth one retry; timeouts are not
        (the client timeout is 30 s, and retrying a dead feed would double every page load). */
    private static bool IsTransientHttpError(Exception exception) => exception switch
        {
            HttpRequestException { StatusCode: null } => true,
            HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout } => true,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => true,
            HttpRequestException { StatusCode: { } code } => (int)code >= 500,
            _ => false,
        };

    /** Turns a feed problem into the per-source notice shown on the Extensions page. */
    private static string DescribeError(Exception exception)
    {
        return exception switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.NotFound }
                => "The feed could not be found.",
            TaskCanceledException => "Reading the feed timed out.",
            NotSupportedException => "The feed address is not a NuGet v3 service index or folder feed.",
            _ => exception.Message,
        };
    }

    /** The extensions of one feed source, or the reason the source is unusable. */
    internal sealed record FeedListResult(IReadOnlyList<Extension> Extensions, string? Error);

    /** The URLs a remote feed's service index exposed for search and registration lookups. */
    internal sealed record FeedResources(string? SearchUrl, string? RegistrationsUrl);

    /** One package of a search response, reduced to what listing needs. */
    internal sealed record SearchHit(string Id, string LatestVersion, string Title, string Description,
                                     string[] Tags, string[] PackageTypes, string[] ListedVersions);

    /** The registration metadata of the chosen package version: licence and integrity hash. */
    internal sealed record PackageRegistration(string? Licence, string? Sha512Hex);
}
