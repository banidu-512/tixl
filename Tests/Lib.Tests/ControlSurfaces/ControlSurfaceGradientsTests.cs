#nullable enable
using System;
using System.Linq;
using Newtonsoft.Json;
using T3.Core.DataTypes;
using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

/// <summary>
/// Round-trip and tolerance checks for the browser gradient payload shared by the dashboard, the
/// web server, and the Control Surfaces window.
/// </summary>
public sealed class ControlSurfaceGradientsTests
{
    [Fact]
    public void RoundTripKeepsStepsAndInterpolation()
    {
        var gradient = new T3.Core.DataTypes.Gradient
                           {
                               Interpolation = T3.Core.DataTypes.Gradient.Interpolations.OkLab,
                               Steps =
                               [
                                   new() { NormalizedPosition = 0.25f, Color = new(0.1f, 0.2f, 0.3f, 0.9f) },
                                   new() { NormalizedPosition = 0f, Color = new(1f, 0f, 0.5f, 1f) },
                                   new() { NormalizedPosition = 1f, Color = new(0.95f, 0.97f, 0.96f, 1f) },
                               ],
                           };

        var json = ControlSurfaceGradients.ToJson(gradient);
        var parsed = ControlSurfaceGradients.TryParse(json);

        Assert.Equal(gradient.Interpolation, parsed.Interpolation);
        // Steps come back sorted by position regardless of their source order.
        Assert.Equal(3, parsed.Steps.Count);
        Assert.Equal(0f, parsed.Steps[0].NormalizedPosition, 4);
        Assert.Equal(0.25f, parsed.Steps[1].NormalizedPosition, 4);
        Assert.Equal(1f, parsed.Steps[2].NormalizedPosition, 4);
        Assert.Equal(0.1f, parsed.Steps[1].Color.X, 4);
        Assert.Equal(0.9f, parsed.Steps[1].Color.W, 4);
    }

    [Fact]
    public void MalformedJsonYieldsDefaultRamp()
    {
        var parsed = ControlSurfaceGradients.TryParse("{not json at all");

        Assert.NotEmpty(parsed.Steps);
        Assert.Equal(T3.Core.DataTypes.Gradient.Interpolations.Linear, parsed.Interpolation);
    }

    [Fact]
    public void EmptyStepsYieldDefaultRamp()
    {
        var parsed = ControlSurfaceGradients.TryParse("{\"interpolation\":\"Hold\",\"steps\":[]}");

        Assert.NotEmpty(parsed.Steps);
        Assert.True(parsed.Steps.Count >= 2);
    }

    [Fact]
    public void PositionsAndColorsAreClamped()
    {
        var parsed = ControlSurfaceGradients.TryParse(
                         "{\"interpolation\":\"Smooth\",\"steps\":[{\"p\":-3,\"c\":[2,-1,0.5]},{\"p\":0.8,\"c\":[0,0,0,1.7]}]}");

        Assert.All(parsed.Steps, step => Assert.InRange(step.NormalizedPosition, 0, 1));
        Assert.All(parsed.Steps, step =>
                                     {
                                         Assert.InRange(step.Color.X, 0, 1);
                                         Assert.InRange(step.Color.Y, 0, 0.5f + 0.001f);
                                         Assert.InRange(step.Color.W, 0, 1);
                                     });
        Assert.Equal(T3.Core.DataTypes.Gradient.Interpolations.Smooth, parsed.Interpolation);
    }

    [Fact]
    public void ExcessStepsAreCapped()
    {
        var steps = string.Join(",", Enumerable.Range(0, 100).Select(i => $"{{\"p\":{i / 99f:0.###},\"c\":[0,0,0,1]}}"));
        var parsed = ControlSurfaceGradients.TryParse($"{{\"steps\":[{steps}]}}");

        Assert.True(parsed.Steps.Count <= ControlSurfaceGradients.MaximumSteps);
    }

    [Fact]
    public void DefaultRampRoundTrips()
    {
        var json = ControlSurfaceGradients.ToJson(null);
        var parsed = ControlSurfaceGradients.TryParse(json);

        Assert.Equal(3, parsed.Steps.Count);
        Assert.Equal(0f, parsed.Steps[0].NormalizedPosition, 4);
        Assert.Equal(1f, parsed.Steps[^1].NormalizedPosition, 4);
    }

    [Fact]
    public void ValidatorAcceptsGradientShapes()
    {
        // New style: one gradient binding, no channels.
        var modern = new ControlSurfaceLayout
                         {
                             Pages =
                             [
                                 new ControlSurfacePage
                                 {
                                     GridColumns = 4,
                                     GridRows = 2,
                                     Controls =
                                     [
                                         new ControlSurfaceControl
                                         {
                                             Type = ControlSurfaceControlType.Gradient,
                                             Label = "Ramp",
                                             Width = 4,
                                             Height = 2,
                                             Binding = new ControlSurfaceBinding
                                                           {
                                                               CompositionChildId = Guid.NewGuid(),
                                                               InputId = Guid.NewGuid(),
                                                               Mode = ControlSurfaceBindingMode.Continuous,
                                                           },
                                         },
                                     ],
                                 },
                             ],
                         };
        Assert.Empty(ControlSurfaceLayoutValidator.Validate(modern));

        // Unbound gradient widgets are allowed (they show a hint); channels are never valid.
        var unbound = new ControlSurfaceLayout
                          {
                              Pages =
                              [
                                  new ControlSurfacePage
                                  {
                                      GridColumns = 4,
                                      GridRows = 2,
                                      Controls =
                                      [
                                          new ControlSurfaceControl { Type = ControlSurfaceControlType.Gradient, Label = "Ramp", Width = 4, Height = 2 },
                                      ],
                                  },
                              ],
                          };
        Assert.Empty(ControlSurfaceLayoutValidator.Validate(unbound));

        var twoChannels = new ControlSurfaceLayout
                              {
                                  Pages =
                                  [
                                      new ControlSurfacePage
                                      {
                                          GridColumns = 4,
                                          GridRows = 2,
                                          Controls =
                                          [
                                              new ControlSurfaceControl
                                              {
                                                  Type = ControlSurfaceControlType.Gradient,
                                                  Label = "Legacy stops",
                                                  Width = 4,
                                                  Height = 2,
                                                  Channels =
                                                  [
                                                      new ControlSurfaceChannel { Binding = new() { CompositionChildId = Guid.NewGuid(), InputId = Guid.NewGuid() } },
                                                      new ControlSurfaceChannel { Binding = new() { CompositionChildId = Guid.NewGuid(), InputId = Guid.NewGuid() } },
                                                  ],
                                              },
                                          ],
                                      },
                                  ],
                              };
        Assert.NotEmpty(ControlSurfaceLayoutValidator.Validate(twoChannels));

        // Three channels and axis bindings stay invalid.
        var threeChannels = new ControlSurfaceLayout
                                {
                                    Pages =
                                    [
                                        new ControlSurfacePage
                                        {
                                            GridColumns = 4,
                                            GridRows = 2,
                                            Controls =
                                            [
                                                new ControlSurfaceControl
                                                {
                                                    Type = ControlSurfaceControlType.Gradient,
                                                    Label = "Too many",
                                                    Width = 4,
                                                    Height = 2,
                                                    Channels =
                                                    [
                                                        new ControlSurfaceChannel(),
                                                        new ControlSurfaceChannel(),
                                                        new ControlSurfaceChannel(),
                                                    ],
                                                },
                                            ],
                                        },
                                    ],
                                };
        Assert.NotEmpty(ControlSurfaceLayoutValidator.Validate(threeChannels));

        var axes = new ControlSurfaceLayout
                       {
                           Pages =
                           [
                               new ControlSurfacePage
                               {
                                   GridColumns = 4,
                                   GridRows = 2,
                                   Controls =
                                   [
                                       new ControlSurfaceControl
                                       {
                                           Type = ControlSurfaceControlType.Gradient,
                                           Label = "Axes",
                                           Width = 4,
                                           Height = 2,
                                           XBinding = new() { CompositionChildId = Guid.NewGuid(), InputId = Guid.NewGuid() },
                                           YBinding = new() { CompositionChildId = Guid.NewGuid(), InputId = Guid.NewGuid() },
                                       },
                                   ],
                               },
                           ],
                       };
        Assert.NotEmpty(ControlSurfaceLayoutValidator.Validate(axes));
    }
}
