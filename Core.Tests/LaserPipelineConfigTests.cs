using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The single config seam: every stage gets its numbers from <see cref="LaserPipelineConfig"/>, and
/// every µs budget is converted through <see cref="LaserPipelineConfig.UsToPoints"/>. If these drift,
/// two stages can run at different scan rates - the class of bug that made tuning unpredictable.
/// </summary>
public class LaserPipelineConfigTests
{
    [Fact]
    public void FromSettings_ConvertsTheUsBudgetsAtTheScanRate()
    {
        var settings = new LaserProcessingSettings { Safety = { Calibrated = true } };
        settings.Motion.DrawingSpeedUs = 100f;
        settings.Motion.DrawingAccelerationUs = 400f;
        settings.Safety.ColorDelayUs = 120f;

        var config = LaserPipelineConfig.FromSettings(settings, 20000);

        Assert.Equal(20000, config.ScanRatePps);
        Assert.True(config.UseVelocityProfile);

        // 100 µs per 1000 units at 20 kpps = 500 units per sample; 400 µs to reach it = 8 samples,
        // so acceleration = 500 / 8 = 62.5 units per sample squared.
        Assert.Equal(500f, config.Optimizer.VelocityProfileSpeed, 2);
        Assert.Equal(62.5f, config.Optimizer.VelocityProfileAcceleration, 2);

        // 120 µs at 20 kpps = 2.4 samples, rounded to 2 on every channel.
        Assert.Equal(2, config.Safety.ColorShiftR);
        Assert.Equal(2, config.Safety.ColorShiftG);
        Assert.Equal(2, config.Safety.ColorShiftB);
        Assert.Equal(20000, config.Motion.PointsPerSecond);
    }

    [Fact]
    public void FromSettings_WithAnUnknownRate_DisablesTheUsPasses()
    {
        var settings = new LaserProcessingSettings { Safety = { Calibrated = true } };
        settings.Safety.ColorDelayUs = 120f;

        var config = LaserPipelineConfig.FromSettings(settings, 0);

        Assert.False(config.UseVelocityProfile);
        Assert.Equal(0, config.Optimizer.PointsPerSecond);
        Assert.Equal(0, config.Safety.ColorShiftR);
        // The uniform resampler predates the unknown-rate rule and keeps its 30 kpps fallback.
        Assert.Equal(30000, config.Motion.PointsPerSecond);
    }

    [Fact]
    public void UsToPoints_QuantizesToWholeSamples()
    {
        Assert.Equal(0, LaserPipelineConfig.UsToPoints(0f, 20000));
        Assert.Equal(0, LaserPipelineConfig.UsToPoints(25f, 20000));
        Assert.Equal(1, LaserPipelineConfig.UsToPoints(50f, 20000));
        Assert.Equal(2, LaserPipelineConfig.UsToPoints(75f, 20000));
        Assert.Equal(2, LaserPipelineConfig.UsToPoints(120f, 20000));
        Assert.Equal(5, LaserPipelineConfig.UsToPoints(240f, 20000));
        Assert.Equal(-2, LaserPipelineConfig.UsToPoints(-120f, 20000));

        // At 30 kpps one sample is 33.3 µs, so the same 120 µs is 4 samples.
        Assert.Equal(4, LaserPipelineConfig.UsToPoints(120f, 30000));

        // Unknown rate: no conversion.
        Assert.Equal(0, LaserPipelineConfig.UsToPoints(120f, 0));
    }
}
