#nullable enable
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using NuGet.Versioning;
using T3.Editor.ExtensionPackages;
using Xunit;

namespace Editor.IntegrationTests.ExtensionPackages;

/// <summary>
/// Pure logic of the NuGet feed listing: compatibility filter, stable-version selection, and parsing of the feed
/// JSON documents (service index, search response, registration items).
/// </summary>
public class NuGetFeedCatalogTests
{
    private const string ServiceIndexJson = """
                                            {
                                              "resources": [
                                                { "@id": "https://example.test/query", "@type": "SearchQueryService/3.5.0" },
                                                { "@id": "https://example.test/query2", "@type": "SearchQueryService" },
                                                { "@id": "https://example.test/reg36", "@type": "RegistrationsBaseUrl/3.6.0" },
                                                { "@id": "https://example.test/regold", "@type": "RegistrationsBaseUrl" }
                                              ]
                                            }
                                            """;

    [Fact]
    public void SelectFeedResourcesPicksSearchAndBestRegistrations()
    {
        var root = JsonDocument.Parse(ServiceIndexJson).RootElement;
        var resources = NuGetFeedCatalog.SelectFeedResources(root);

        Assert.Equal("https://example.test/query2", resources.SearchUrl);
        Assert.Equal("https://example.test/reg36", resources.RegistrationsUrl);
    }

    [Fact]
    public void IsCompatibleRequiresPackageTypeAndTag()
    {
        var hit = new NuGetFeedCatalog.SearchHit("TiXL.Ndi", "4.4.0.11", "NDI", "desc",
                                                 ["tixl", "tixl-4.4", "win-x64"], ["TixlOperatorPackage"],
                                                 ["4.4.0.11"]);
        Assert.True(NuGetFeedCatalog.IsCompatible(hit, "tixl-4.4"));

        var wrongTag = hit with { Tags = ["tixl", "tixl-4.5", "win-x64"] };
        Assert.False(NuGetFeedCatalog.IsCompatible(wrongTag, "tixl-4.4"));

        var wrongType = hit with { PackageTypes = ["Dependency"] };
        Assert.False(NuGetFeedCatalog.IsCompatible(wrongType, "tixl-4.4"));
    }

    [Fact]
    public void SelectVersionPicksNewestStable()
    {
        var hit = new NuGetFeedCatalog.SearchHit("TiXL.Ndi", "3.0.0-beta", "NDI", "desc", [], [],
                                                 ["1.0.0", "2.0.0-alpha.1", "1.5.0", "3.0.0-beta"]);

        var version = NuGetFeedCatalog.SelectVersion(hit);

        Assert.Equal(NuGetVersion.Parse("1.5.0"), version);
    }

    private const string SearchResponseJson = """
                                             {
                                               "totalHits": 1,
                                               "data": [
                                                 {
                                                   "id": "TiXL.Ndi",
                                                   "version": "4.4.0.11",
                                                   "title": "NDI",
                                                   "description": "Send and receive video.",
                                                   "tags": ["tixl", "tixl-4.4", "win-x64", "linux-x64"],
                                                   "packageTypes": [{ "name": "TixlOperatorPackage" }],
                                                   "versions": [
                                                     { "version": "4.4.0.11", "downloads": 3 }
                                                   ]
                                                 }
                                               ]
                                             }
                                             """;

    [Fact]
    public void ParseSearchResponseReadsFieldsAndPlatformTags()
    {
        var root = JsonDocument.Parse(SearchResponseJson).RootElement;
        var hits = NuGetFeedCatalog.ParseSearchResponse(root);

        var hit = Assert.Single(hits);
        Assert.Equal("TiXL.Ndi", hit.Id);
        Assert.Equal("NDI", hit.Title);
        Assert.Equal(["win-x64", "linux-x64"], NuGetFeedCatalog.PlatformTags(hit.Tags));
    }

    private const string RegistrationItemJson = """
                                                {
                                                  "catalogEntry": {
                                                    "version": "4.4.0.11",
                                                    "listed": true,
                                                    "licenseExpression": "MIT",
                                                    "packageHashAlgorithm": "SHA512",
                                                    "packageHash": "PLACEHOLDER"
                                                  }
                                                }
                                                """;

    [Fact]
    public void ParseRegistrationExtractsLicenceAndSha512()
    {
        var hashBytes = SHA512.HashData("ndi-package-bytes"u8);
        var json = RegistrationItemJson.Replace("PLACEHOLDER", Convert.ToBase64String(hashBytes));
        var item = JsonDocument.Parse(json).RootElement;

        var registration = NuGetFeedCatalog.ParseRegistration(item, NuGetVersion.Parse("4.4.0.11"));

        Assert.NotNull(registration);
        Assert.Equal("MIT", registration!.Licence);
        Assert.Equal(Convert.ToHexStringLower(hashBytes), registration.Sha512Hex);
    }

    [Fact]
    public void ParseRegistrationRejectsOtherVersions()
    {
        var item = JsonDocument.Parse(RegistrationItemJson).RootElement;

        Assert.Null(NuGetFeedCatalog.ParseRegistration(item, NuGetVersion.Parse("9.9.9")));
    }
}
