using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The soft-close tail: a lit sample followed by a blanked one gains a parked fade-out, so the
/// mirrors decelerate through the tail instead of hard-stopping at the shape end.
/// </summary>
public class LaserSoftCloseTests
{
    private static readonly LaserOptimizerTransforms.Config Config = new()
                                                                        {
                                                                            EnableOptimization = false,
                                                                            BlankingDelayPoints = 0,
                                                                            CornerAngleThreshold = 30f,
                                                                            CornerAnchorCount = 1,
                                                                            SoftClosePoints = 6,
                                                                            PointsPerSecond = 30000,
                                                                        };

    [Fact]
    public void SoftClose_InsertsFadingTailAtShapeExit()
    {
        var input = new[]
                        {
                            new LaserPoint(0, 0, 65535, 0, 0, 65535),
                            new LaserPoint(500, 0, 65535, 0, 0, 65535),
                            LaserPoint.CreateBlanked(500, 0),
                        };

        var scratch = new LaserOptimizerTransforms.Scratch();
        var result = LaserOptimizerTransforms.ApplyIntoBuffer(input, input.Length, Config, scratch, out var count);

        // 2 lit + 1 blank input + 6 soft-close samples, inserted before the blank.
        Assert.Equal(9, count);
        // The samples just before the blank ramp down from full intensity.
        Assert.Equal(65535, result[1].I);
        Assert.True(result[2].I < 65535, $"first tail sample should fade, was {result[2].I}");
        Assert.True(result[7].I > 0 && result[7].I < 65535, $"last tail sample should be dim but lit, was {result[7].I}");
        Assert.Equal(0, result[8].I);
        // The tail parks at the shape's end position.
        Assert.Equal(500, result[7].X);
    }

        [Fact]
    public void SoftClose_Zero_IsOff()
    {
        var input = new[]
                        {
                            new LaserPoint(0, 0, 65535, 0, 0, 65535),
                            new LaserPoint(500, 0, 65535, 0, 0, 65535),
                            LaserPoint.CreateBlanked(500, 0),
                        };

        var config = new LaserOptimizerTransforms.Config
                         {
                             EnableOptimization = false,
                             BlankingDelayPoints = 0,
                             CornerAngleThreshold = 30f,
                             CornerAnchorCount = 1,
                             SoftClosePoints = 0,
                             PointsPerSecond = 30000,
                         };

        var scratch = new LaserOptimizerTransforms.Scratch();
        var result = LaserOptimizerTransforms.ApplyIntoBuffer(input, input.Length, config, scratch, out var count);
        Assert.Equal(3, count);
        Assert.All(result, pt => Assert.True(pt.I is 0 or 65535, $"no tail expected, found intensity {pt.I}"));
    }
}
public class LaserSoftCloseSessionTests
{
    /// <summary>The full pipeline: a settings object with soft close 12 must produce faded
    /// tails in Session.Apply's output - the safety stage must not strip them.</summary>
    [Fact]
    public void SessionApply_WithSoftClose_ProducesFadedTails()
    {
        var settings = new LaserProcessingSettings();
        settings.Optimizer.EnableOptimization = true;
        settings.Optimizer.BlankingDelayPoints = 0;
        settings.Optimizer.CornerAngleThreshold = 30f;
        settings.Optimizer.CornerAnchorCount = 3;
        settings.Optimizer.MaxJumpDistance = 2700f;
        settings.Optimizer.SoftClosePoints = 12;
        settings.Safety.Calibrated = true;
        // Full-field setup zone: a tiny default zone would squeeze the test points inside the
        // max-jump distance, the tour would connect them blank-free and soft close would have
        // no shape exit to latch onto.
        settings.Safety.SetupWidth = 1f;
        settings.Safety.SetupHeight = 1f;

        var input = new[]
                        {
                            new LaserPoint(0, 0, 65535, 65535, 65535, 65535),
                            new LaserPoint(20000, 0, 65535, 65535, 65535, 65535),
                            LaserPoint.CreateBlanked(20000, 0),
                            new LaserPoint(20000, 20000, 65535, 65535, 65535, 65535),
                            LaserPoint.CreateBlanked(20000, 20000),
                        };

        var session = new LaserPipeline.Session();
        var result = session.Apply(settings, input, input.Length, out var count);

        var faded = 0;
        var intensities = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            intensities.Append(result[i].I).Append(' ');
            if (result[i].I is > 0 and < 65535)
                faded++;
        }

        Assert.True(faded >= 2, $"expected faded tail samples, found {faded} of {count}; intensities: {intensities}");
    }
}
