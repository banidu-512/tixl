#nullable enable
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using T3.Core.Settings;
using T3.Core.Settings.ControlSurfaces;
using Xunit;

namespace Core.Tests;

/// <summary>
/// Pins the shipped Dashboard pack example: its embedded Control Surfaces layout must stay
/// validator-clean, and every widget binding must resolve to the example's own Blob child inputs,
/// otherwise the DashboardServer op rejects the layout at start and the example serves nothing.
/// </summary>
public sealed class DashboardExampleLayoutTests
{
    private const string BlobSymbolId = "27b0e1af-cb2e-4603-83f9-5c9b042d87e6";
    private const string ServerSymbolId = "7a2f4c8e-9b1d-4e3f-a5c6-2d8e9f0a1b2c";

    private static readonly string ExamplePath = Path.Combine(AppContext.BaseDirectory,
                                                              "..", "..", "..", "..",
                                                              "Operators", "Dashboard", "Symbols", "Examples", "DashboardExample.t3");

    private static JObject LoadExampleJson()
    {
        Assert.True(File.Exists(ExamplePath), $"example composition is missing: {ExamplePath}");
        return JObject.Parse(File.ReadAllText(ExamplePath));
    }

    private static (ControlSurfaceLayout Layout, JObject Document) LoadLayout()
    {
        var document = LoadExampleJson();
        var layoutToken = document["ProjectSettings"]?["ControlSurfaces"]?.FirstOrDefault();
        Assert.True(layoutToken != null, "the example carries no Control Surfaces layout");

        var layout = layoutToken!.ToObject<ControlSurfaceLayout>();
        Assert.NotNull(layout);
        return (layout!, document);
    }

    [Fact]
    public void ExampleLayoutPassesTheValidator()
    {
        var (layout, _) = LoadLayout();

        var issues = ControlSurfaceLayoutValidator.Validate(layout);
        Assert.True(issues.Count == 0, "validator rejected the example layout: " +
                                       string.Join("; ", issues.Select(i => $"{i.Path}: {i.Message}")));
    }

    [Fact]
    public void EveryBindingResolvesToTheExampleBlobChild()
    {
        var (layout, document) = LoadLayout();

        var blobInputs = new[]
                             {
                                 "33f31c62-b0ea-42f9-a226-d0f5154731ee", // Scale
                                 "77544b82-e897-4e69-bfaf-e861891d1fd4", // Rotate
                                 "f0c128b1-27a1-42e0-a8a4-6fd94d527c05", // Feather
                             };

        var children = document["Children"] as JArray ?? throw new InvalidOperationException("no children");
        var blobChildId = children.OfType<JObject>()
                                  .Where(c => c.Value<string>("SymbolId") == BlobSymbolId)
                                  .Select(c => c.Value<string>("Id"))
                                  .FirstOrDefault();
        Assert.True(blobChildId != null, "the Blob child is missing");
        Assert.Contains(children.OfType<JObject>(), c => c.Value<string>("SymbolId") == ServerSymbolId);

        var bindings = layout.Pages.SelectMany(p => p.Controls)
                                 .SelectMany(c => new[] { c.Binding, c.XBinding, c.YBinding }
                                              .Concat(c.Channels.Select(ch => ch.Binding)))
                                 .Where(b => b != null);
        foreach (var binding in bindings)
        {
            Assert.Equal(blobChildId, binding!.CompositionChildId.ToString());
            Assert.Contains(binding.InputId.ToString(), blobInputs);
        }
    }
}
