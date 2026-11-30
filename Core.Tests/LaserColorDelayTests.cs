using System.Collections.Generic;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The color delay from the ILDA reference (BeamTracer's Color Delay Explained): a µs control,
/// +120 µs starting point, −300…+300 µs window, positive holding the color back to meet the
/// mirrors. The pipeline converts it to points at the plug's scan rate and adds it to the
/// per-channel trim, so these tests pin the conversion, the clamp and the direction.
/// </summary>
public class LaserColorDelayTests
{
    private static LaserProcessingSettings.SafetySettings Safety(float delayUs)
        => new() { ColorDelayUs = delayUs };

    [Fact]
    public void ColorDelay_ConvertsMicrosecondsAtTheScanRate()
    {
        // +120 µs at 20 kpps = 2.4 points, rounded to 2 - the reference's starting value.
        var config = Safety(120f).ToConfig(20000);
        Assert.Equal(2, config.ColorShiftR);
        Assert.Equal(2, config.ColorShiftG);
        Assert.Equal(2, config.ColorShiftB);
    }

    [Fact]
    public void ColorDelay_AddsToThePerChannelTrim()
    {
        var settings = new LaserProcessingSettings.SafetySettings
                           {
                               ColorDelayUs = 100f, // 2 points at 20 kpps
                               ColorShiftR = 3,
                               ColorShiftG = -1,
                               ColorShiftB = 0,
                           };

        var config = settings.ToConfig(20000);
        Assert.Equal(5, config.ColorShiftR);
        Assert.Equal(1, config.ColorShiftG);
        Assert.Equal(2, config.ColorShiftB);
    }

    [Fact]
    public void ColorDelay_ClampsToTheReferenceWindow()
    {
        // +5000 µs is outside the ±300 µs window: clamp to 300 µs = 6 points at 20 kpps.
        Assert.Equal(6, Safety(5000f).ToConfig(20000).ColorShiftR);
        Assert.Equal(-6, Safety(-5000f).ToConfig(20000).ColorShiftR);

        // Unknown scan rate: no conversion, the trim stays where it was.
        Assert.Equal(0, Safety(120f).ToConfig(0).ColorShiftR);
    }

    [Fact]
    public void ColorDelay_DefaultIsTheReferenceStartingPoint()
    {
        Assert.Equal(120f, new LaserProcessingSettings.SafetySettings().ColorDelayUs);
    }

    [Fact]
    public void ColorDelay_DelaysTheColorBehindTheBeam()
    {
        // A positive delay means point i draws the color of point i - shift, and the frame is a
        // loop: the first samples take the colors that wrapped around from the frame's end.
        var points = new List<LaserPoint>
                         {
                             new(0, 0, 65535, 0, 0),
                             new(100, 0, 0, 65535, 0),
                             new(200, 0, 0, 0, 65535),
                             new(300, 0, 65535, 0, 0),
                         };

        var config = Safety(100f).ToConfig(20000); // 2 points
        LaserSafetyTransforms.ApplyColorTimeShift(points, in config);

        // 0 <- 2 (blue), 1 <- 3 (red), 2 <- 0 (red), 3 <- 1 (green)
        Assert.Equal(65535, points[0].B);
        Assert.Equal(65535, points[1].R);
        Assert.Equal(65535, points[2].R);
        Assert.Equal(65535, points[3].G);
    }
}
