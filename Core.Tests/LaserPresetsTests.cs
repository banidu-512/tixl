using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The three scanner presets: each writes one coherent set of motion, blanking and colour values so
/// the knobs cannot be left fighting each other, and the picker reports "Custom" once any of them is
/// changed by hand.
/// </summary>
public class LaserPresetsTests
{
    [Fact]
    public void Apply_BalancedWritesTheFactoryDefaults()
    {
        var settings = new LaserProcessingSettings();
        LaserPresets.Apply(LaserPresets.Preset.Balanced, settings);

        Assert.Equal(LaserProcessingSettings.MotionSettings.DefaultDrawingSpeedUs, settings.Motion.DrawingSpeedUs);
        Assert.Equal(LaserProcessingSettings.MotionSettings.DefaultDrawingAccelerationUs, settings.Motion.DrawingAccelerationUs);
        Assert.Equal(LaserProcessingSettings.MotionSettings.DefaultMotionResponseUs, settings.Motion.MotionResponseUs);
        Assert.Equal(LaserProcessingSettings.MotionSettings.DefaultCornerSettleUs, settings.Motion.CornerSettleUs);
        Assert.Equal(LaserProcessingSettings.MotionSettings.DefaultTransitionUs, settings.Motion.TransitionUs);
        Assert.Equal(5, settings.Optimizer.BlankingDelayPoints);
        Assert.Equal(3, settings.Optimizer.CornerAnchorCount);

        // Shared by every preset: the delay is hardware compensation, and the soft-close fade
        // darkened seams on closed shapes.
        Assert.Equal(LaserProcessingSettings.SafetySettings.DefaultColorDelayUs, settings.Safety.ColorDelayUs);
        Assert.Equal(0, settings.Optimizer.SoftClosePoints);
    }

    [Fact]
    public void Detect_RecognizesEachPresetItWrote()
    {
        foreach (var preset in new[] { LaserPresets.Preset.Sharp, LaserPresets.Preset.Balanced, LaserPresets.Preset.Fast })
        {
            var settings = new LaserProcessingSettings();
            LaserPresets.Apply(preset, settings);
            Assert.Equal(preset, LaserPresets.Detect(settings));
        }
    }

    [Fact]
    public void Detect_ReportsCustomAfterAHandEdit()
    {
        var settings = new LaserProcessingSettings();
        LaserPresets.Apply(LaserPresets.Preset.Balanced, settings);
        settings.Motion.TransitionUs = 999f;

        Assert.Equal(LaserPresets.Preset.Custom, LaserPresets.Detect(settings));
    }

    [Fact]
    public void Sharp_TradesFrameRateForCornerTime_FastDoesTheOpposite()
    {
        var sharp = new LaserProcessingSettings();
        var fast = new LaserProcessingSettings();
        LaserPresets.Apply(LaserPresets.Preset.Sharp, sharp);
        LaserPresets.Apply(LaserPresets.Preset.Fast, fast);

        // DrawingSpeedUs is µs per 1000 units: higher means a slower beam.
        Assert.True(sharp.Motion.DrawingSpeedUs > fast.Motion.DrawingSpeedUs);
        // Longer acceleration ramp and more blank settle at the corners.
        Assert.True(sharp.Motion.DrawingAccelerationUs > fast.Motion.DrawingAccelerationUs);
        Assert.True(sharp.Motion.MotionResponseUs > fast.Motion.MotionResponseUs);
        Assert.True(sharp.Optimizer.BlankingDelayPoints > fast.Optimizer.BlankingDelayPoints);
    }

    [Fact]
    public void Presets_AreStableWhenAppliedTwice()
    {
        var settings = new LaserProcessingSettings();
        LaserPresets.Apply(LaserPresets.Preset.Sharp, settings);
        var once = LaserPresets.Detect(settings);
        LaserPresets.Apply(once, settings);
        Assert.Equal(LaserPresets.Preset.Sharp, LaserPresets.Detect(settings));
    }
}
