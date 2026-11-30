using System;
using System.Collections.Generic;
using System.Linq;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// Invariants the laser pipeline must hold for every content shape, independent of how a stage is
/// implemented. These are the gate for the revamp: a rewrite is only allowed to change the numbers
/// where a stage is deliberately replaced (corner dwell -> velocity profile), never these.
/// </summary>
public class LaserPipelineInvariantTests
{
    private const int Pps = 20000;

    private static LaserPoint Lit(int x, int y, int r = 65535, int g = 65535, int b = 65535) => new(x, y, r, g, b);

    private static LaserProcessingSettings Settings(float colorDelayUs = 0f)
    {
        var settings = new LaserProcessingSettings { Safety = { Calibrated = true } };
        settings.Safety.ColorDelayUs = colorDelayUs;
        return settings;
    }

    private static List<LaserPoint> ClosedSquare(int half = 20000, int samplesPerSide = 40)
    {
        var points = new List<LaserPoint>();
        void Edge(int x0, int y0, int x1, int y1)
        {
            for (var s = 0; s < samplesPerSide; s++)
            {
                var t = s / (double)samplesPerSide;
                points.Add(Lit((int)(x0 + (x1 - x0) * t), (int)(y0 + (y1 - y0) * t)));
            }
        }

        Edge(-half, -half, half, -half);
        Edge(half, -half, half, half);
        Edge(half, half, -half, half);
        Edge(-half, half, -half, -half);
        points.Add(Lit(-half, -half));
        return points;
    }

    private static int RunCount(LaserPoint[] points, int count)
    {
        var runs = 0;
        var inRun = false;
        for (var i = 0; i < count; i++)
        {
            var lit = points[i].I > 0;
            if (lit && !inRun)
                runs++;
            inRun = lit;
        }

        return runs;
    }

    [Fact]
    public void Pipeline_PreservesTheEndpointsOfEveryShape()
    {
        var input = ClosedSquare();
        var session = new LaserPipeline.Session();
        var output = session.Apply(Settings(), input.ToArray(), input.Count, out var count, Pps);
        count = Math.Min(count, output.Length);

        var start = input[0];
        var end = input[^1];

        var startIndex = -1;
        var endIndex = -1;
        for (var i = 0; i < count; i++)
        {
            if (output[i].I <= 0)
                continue;
            if (startIndex < 0 && output[i].X == start.X && output[i].Y == start.Y)
                startIndex = i;
            if (output[i].X == end.X && output[i].Y == end.Y)
                endIndex = i;
        }

        Assert.True(startIndex >= 0, "the shape's first point must still be drawn");
        Assert.True(endIndex > startIndex, "the shape's last point must still be drawn, after the first");
    }

    [Fact]
    public void Pipeline_NeverBlanksInsideAContinuousRun()
    {
        var input = ClosedSquare();
        var session = new LaserPipeline.Session();
        var output = session.Apply(Settings(), input.ToArray(), input.Count, out var count, Pps);
        count = Math.Min(count, output.Length);

        var specks = 0;
        for (var i = 1; i < count - 1; i++)
        {
            if (output[i].I > 0 || output[i - 1].I <= 0 || output[i + 1].I <= 0)
                continue;

            var dx = (float)(output[i + 1].X - output[i - 1].X);
            var dy = (float)(output[i + 1].Y - output[i - 1].Y);
            if (MathF.Sqrt(dx * dx + dy * dy) < 4000f)
                specks++;
        }

        Assert.Equal(0, specks);
    }

    [Fact]
    public void Pipeline_KeepsDotsSeparate()
    {
        var input = new List<LaserPoint>();
        for (var i = 0; i < 8; i++)
        {
            input.Add(Lit(-21000 + i * 6000, 0));
            input.Add(LaserPoint.CreateBlanked(-21000 + i * 6000, 0));
        }

        var session = new LaserPipeline.Session();
        var output = session.Apply(Settings(), input.ToArray(), input.Count, out var count, Pps);
        count = Math.Min(count, output.Length);

        Assert.Equal(8, RunCount(output, count));
    }

    [Fact]
    public void Pipeline_ColourDelayNeverMovesGeometry()
    {
        var input = LaserCalibrationPattern.BuildColorSquare(20000, 40);
        var noDelay = new LaserPipeline.Session();
        var delayed = new LaserPipeline.Session();

        var a = noDelay.Apply(Settings(0f), input, input.Length, out var countA, Pps);
        var b = delayed.Apply(Settings(240f), input, input.Length, out var countB, Pps);
        countA = Math.Min(countA, a.Length);
        countB = Math.Min(countB, b.Length);

        Assert.Equal(countA, countB);
        var colourChanges = 0;
        for (var i = 0; i < countA; i++)
        {
            Assert.Equal(a[i].X, b[i].X);
            Assert.Equal(a[i].Y, b[i].Y);
            Assert.Equal(a[i].I, b[i].I);
            if (a[i].R != b[i].R || a[i].G != b[i].G || a[i].B != b[i].B)
                colourChanges++;
        }

        Assert.True(colourChanges > 0, "a non-zero delay must actually change the colours");
    }

    [Fact]
    public void Pipeline_StaysInsideTheScannerField()
    {
        var input = ClosedSquare(32000, 20);
        var session = new LaserPipeline.Session();
        var output = session.Apply(Settings(), input.ToArray(), input.Count, out var count, Pps);
        count = Math.Min(count, output.Length);

        for (var i = 0; i < count; i++)
        {
            Assert.InRange(output[i].X, -32767, 32767);
            Assert.InRange(output[i].Y, -32767, 32767);
        }
    }

    [Fact]
    public void Pipeline_RespectsTheFramePointBudget()
    {
        // A dense fixture must not explode: worst case is bounded by the optimizer's cap.
        var input = Enumerable.Range(0, 4000)
                              .Select(i => Lit((i * 977) % 60000 - 30000, (i * 1231) % 60000 - 30000))
                              .ToArray();

        var session = new LaserPipeline.Session();
        var output = session.Apply(Settings(), input, input.Length, out var count, Pps);

        Assert.InRange(count, 1, LaserOptimizerTransforms.MaxOutputPoints);
        Assert.True(count < input.Length * 16, $"frame grew from {input.Length} to {count}");
    }
}
