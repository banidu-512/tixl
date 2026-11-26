#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace T3.Editor.ExtensionPackages;

/// <summary>
/// NuGet feeds that the extension catalog reads in addition to the built-in sources (the release index of this
/// repository and nuget.org), persisted in <c>nugetFeeds.json</c> next to the other settings files. Each entry is
/// the service index URL of a NuGet v3 feed or the path of a local folder feed. Authenticated feeds are not
/// supported: a feed that answers 401/403 shows up as an unreachable source on the Extensions page.
/// </summary>
internal sealed class FeedSettings : T3.Core.IO.Settings<FeedSettings.ConfigData>
{
    public static readonly FeedSettings Instance = new();

    private FeedSettings() : base("nugetFeeds.json", saveOnQuit: true) { }

    /** Feeds configured in the settings window. */
    public sealed class ConfigData
    {
        /** Feed service-index URLs or local folder paths, read in order after the built-in sources. */
        public List<string> Feeds = [];
    }

    /** Set to a semicolon-separated list of feed URLs or folder paths to add feeds without the settings window (testing). */
    public const string FeedsOverrideVariable = "TIXL_NUGET_FEEDS";

    /** The configured feeds plus <see cref="FeedsOverrideVariable"/>, in read order. */
    public static IReadOnlyList<string> GetFeedLocations()
    {
        var locations = new List<string>(Config.Feeds);
        var overrideValue = Environment.GetEnvironmentVariable(FeedsOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overrideValue))
            locations.AddRange(overrideValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        return locations;
    }

    /** A short label for the Extensions page: the host of a feed URL, the folder name of a local feed. */
    public static string LabelForLocation(string location)
    {
        if (Uri.TryCreate(location, UriKind.Absolute, out var uri) && !uri.IsFile && uri.Host.Length > 0)
            return uri.Host;

        var path = uri?.IsFile == true ? uri.LocalPath : location;
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return name.Length > 0 ? name : path;
    }

    /** True when the location is a local folder that exists (folder feed). */
    public static bool IsFolderFeed(string location)
        => Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.IsFile
           || Directory.Exists(location);
}
