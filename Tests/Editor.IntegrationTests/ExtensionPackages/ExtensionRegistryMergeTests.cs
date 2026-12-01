#nullable enable
using System.Collections.Generic;
using System.Linq;
using T3.Editor.ExtensionPackages;
using Xunit;

/* Nested types of the catalog (Extension) are used unqualified. */
using static T3.Editor.ExtensionPackages.ExtensionCatalog;

namespace Editor.IntegrationTests.ExtensionPackages;

/// <summary>
/// Merged registry loading: every registry location is read, and the first one listing an id wins, so
/// the reviewed community registry stays authoritative over a mirror.
/// </summary>
public class ExtensionRegistryMergeTests
{
    private static Extension MakeEntry(string id)
    {
        var name = id.Split('.')[1];
        return new Extension(id, name, name, "", "MIT", [], 0, "", "1.0.0", null);
    }

    [Fact]
    public void FirstRegistryWinsForAnId()
    {
        var target = new List<Extension> { MakeEntry("pixtur.DemosByStill") };

        ExtensionRegistry.AddMissing([MakeEntry("pixtur.DemosByStill"), MakeEntry("banidu.Template")], target);

        Assert.Equal(["pixtur.DemosByStill", "banidu.Template"], target.Select(extension => extension.Id));
    }

    [Fact]
    public void IdsAreComparedCaseInsensitively()
    {
        var target = new List<Extension> { MakeEntry("banidu.Template") };

        ExtensionRegistry.AddMissing([MakeEntry("BANIDU.template")], target);

        Assert.Single(target);
    }
}
