using System.Linq;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The colour-timing calibration frame: a square whose sides are four different colours with the
/// transition exactly on the geometric corner, so a colour edge that lands on the corner is aligned
/// with the position. It is streamed through the full pipeline (unlike <see cref="LaserTestFrame"/>),
/// which is what makes the colour delay observable at all.
/// </summary>
public class LaserCalibrationPatternTests
{
    [Fact]
    public void BuildColorSquare_EmitsFourColouredSidesWithEdgesAtTheCorners()
    {
        const int samples = 40;
        const int half = 10000;
        var points = LaserCalibrationPattern.BuildColorSquare(half, samples);

        // Two blanked lead-in samples, then four sides of `samples` lit points.
        Assert.Equal(samples * 4 + 2, points.Length);
        Assert.True(points[0].I <= 0 && points[1].I <= 0);

        var lit = points.Where(p => p.I > 0).ToArray();
        Assert.Equal(samples * 4, lit.Length);

        // Each side is one saturated colour, and the change happens exactly on the side boundary.
        for (var side = 0; side < 4; side++)
        {
            var first = lit[side * samples];
            var last = lit[side * samples + samples - 1];
            Assert.Equal(first.R, last.R);
            Assert.Equal(first.G, last.G);
            Assert.Equal(first.B, last.B);
        }

        Assert.True(lit[0].R > 0 && lit[0].G == 0 && lit[0].B == 0, "bottom side must be red");
        Assert.True(lit[samples].G > 0 && lit[samples].R == 0, "right side must be green");
        Assert.True(lit[samples * 2].B > 0 && lit[samples * 2].R == 0, "top side must be blue");
        Assert.True(lit[samples * 3].R > 0 && lit[samples * 3].G > 0 && lit[samples * 3].B > 0,
                    "left side must be white");

        // Every corner is on the square: the lit points reach all four extremes.
        Assert.Equal(-half, lit.Min(p => p.X));
        Assert.Equal(half, lit.Max(p => p.X));
        Assert.Equal(-half, lit.Min(p => p.Y));
        Assert.Equal(half, lit.Max(p => p.Y));
    }

    [Fact]
    public void ColorDelay_QuantizesToWholeSamplesAtTheScanRate()
    {
        // One sample at 20 kpps is 50 µs, so the delay can only step in 50 µs increments: a 10 µs
        // change does nothing until it crosses a sample boundary. This is why the reference's
        // "10 µs step" procedure is meaningless at a 20 kpps output (and why the sweep was flat).
        Assert.Equal(0, new LaserProcessingSettings.SafetySettings { ColorDelayUs = 0f }.ToConfig(20000).ColorShiftR);
        Assert.Equal(0, new LaserProcessingSettings.SafetySettings { ColorDelayUs = 25f }.ToConfig(20000).ColorShiftR);
        Assert.Equal(1, new LaserProcessingSettings.SafetySettings { ColorDelayUs = 50f }.ToConfig(20000).ColorShiftR);
        Assert.Equal(2, new LaserProcessingSettings.SafetySettings { ColorDelayUs = 75f }.ToConfig(20000).ColorShiftR);
        Assert.Equal(2, new LaserProcessingSettings.SafetySettings { ColorDelayUs = 120f }.ToConfig(20000).ColorShiftR);
        Assert.Equal(5, new LaserProcessingSettings.SafetySettings { ColorDelayUs = 240f }.ToConfig(20000).ColorShiftR);

        // At 30 kpps the quantum is 33 µs, so the same 120 µs becomes 4 samples.
        Assert.Equal(4, new LaserProcessingSettings.SafetySettings { ColorDelayUs = 120f }.ToConfig(30000).ColorShiftR);
    }
}
