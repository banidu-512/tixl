using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceTakeoverTests
{
    [Fact]
    public void Catch_SwallowsWriteWhenMovementIntervalMissesParameterValue()
    {
        // Fader sits at 0.2, user grabs it at 0.8 and drags to 0.85 - the jump must not write.
        var result = ControlSurfaceTakeover.FilterWrite(ControlSurfaceTakeoverMode.Catch,
                                                        caught: false,
                                                        previousRaw: 0.8f,
                                                        newRaw: 0.85f,
                                                        parameterValue: 0.2f);
        Assert.Null(result);
    }

    [Fact]
    public void Catch_WritesWhenMovementIntervalCrossesParameterValue()
    {
        // Fader at 0.5, widget displays 0.2; dragging down from 0.25 to 0.15 crosses 0.2.
        var result = ControlSurfaceTakeover.FilterWrite(ControlSurfaceTakeoverMode.Catch,
                                                        caught: false,
                                                        previousRaw: 0.25f,
                                                        newRaw: 0.15f,
                                                        parameterValue: 0.2f);
        Assert.Equal(0.15f, result.Value, 4);
    }

    [Fact]
    public void Catch_WritesWhenNewValueEqualsParameterValue()
    {
        var result = ControlSurfaceTakeover.FilterWrite(ControlSurfaceTakeoverMode.Catch,
                                                        caught: false,
                                                        previousRaw: 0.8f,
                                                        newRaw: 0.2f,
                                                        parameterValue: 0.2f);
        Assert.Equal(0.2f, result.Value, 4);
    }

    [Fact]
    public void Catch_AfterCatchPassesEveryWriteThrough()
    {
        // Once caught, the widget owns the value until release.
        var result = ControlSurfaceTakeover.FilterWrite(ControlSurfaceTakeoverMode.Catch,
                                                        caught: true,
                                                        previousRaw: 0.8f,
                                                        newRaw: 0.9f,
                                                        parameterValue: 0.1f);
        Assert.Equal(0.9f, result.Value, 4);
    }

    [Fact]
    public void Latest_AlwaysWrites()
    {
        var result = ControlSurfaceTakeover.FilterWrite(ControlSurfaceTakeoverMode.Latest,
                                                        caught: false,
                                                        previousRaw: 0.8f,
                                                        newRaw: 0.9f,
                                                        parameterValue: 0.1f);
        Assert.Equal(0.9f, result.Value, 4);
    }

    [Fact]
    public void Override_AlwaysWrites()
    {
        var result = ControlSurfaceTakeover.FilterWrite(ControlSurfaceTakeoverMode.Override,
                                                        caught: false,
                                                        previousRaw: 0.3f,
                                                        newRaw: 0.4f,
                                                        parameterValue: 0.9f);
        Assert.Equal(0.4f, result.Value, 4);
    }
}
