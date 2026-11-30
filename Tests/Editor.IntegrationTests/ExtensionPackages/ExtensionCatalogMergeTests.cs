#nullable enable
using System;
using System.Collections.Generic;
using T3.Editor.ExtensionPackages;
using Xunit;

/* Nested types of the catalog (Extension) are used unqualified. */
using static T3.Editor.ExtensionPackages.ExtensionCatalog;

namespace Editor.IntegrationTests.ExtensionPackages;

/// <summary>
/// Merge precedence of the extension catalog: the release index wins over feed entries with the same package id,
/// and feed entries keep the order of their sources.
/// </summary>
public class ExtensionCatalogMergeTests
{
    private static ExtensionCatalog.Extension MakeEntry(string id, string title, string? source = null)
    {
        var name = id.StartsWith("TiXL.", StringComparison.Ordinal) ? id["TiXL.".Length..] : id;
        return new Extension(id, name, title, "", "MIT", ["win-x64"], 1000, "sha256", "4.4.0.11", null, Source: source);
    }

    [Fact]
    public void ReleaseIndexWinsOverFeeds()
    {
        var release = new List<Extension> { MakeEntry("TiXL.Ndi", "NDI") };
        var feedEntry = MakeEntry("TiXL.Ndi", "NDI from feed", source: "nuget.org");
        var feeds = new[] { new NuGetFeedCatalog.FeedListResult([feedEntry], null) };

        var merged = ExtensionCatalog.MergeSources(release, feeds);

        Assert.Single(merged);
        Assert.Null(merged[0].Source);
    }

    [Fact]
    public void FeedOrderDecidesOverlap()
    {
        var feeds = new[]
                        {
                            new NuGetFeedCatalog.FeedListResult([MakeEntry("X.Pack", "First", source: "a.example")], null),
                            new NuGetFeedCatalog.FeedListResult([MakeEntry("X.Pack", "Second", source: "b.example")], null),
                        };

        var merged = ExtensionCatalog.MergeSources([], feeds);

        Assert.Single(merged);
        Assert.Equal("First", merged[0].Title);
    }

    [Fact]
    public void FeedEntriesAreListed()
    {
        var feeds = new[]
                        {
                            new NuGetFeedCatalog.FeedListResult(
                                [MakeEntry("X.Alpha", "Alpha", source: "a"), MakeEntry("X.Beta", "Beta", source: "a")], null),
                            new NuGetFeedCatalog.FeedListResult([MakeEntry("X.Gamma", "Gamma", source: "b")], null),
                        };

        var merged = ExtensionCatalog.MergeSources([], feeds);

        Assert.Equal(3, merged.Count);
        Assert.Equal(["Alpha", "Beta", "Gamma"], merged.Select(extension => extension.Title).ToArray());
    }
}
