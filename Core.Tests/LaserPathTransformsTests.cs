using System;
using System.Collections.Generic;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// Tests for the ofxIlda-derived path shaping (Core/DataTypes/LaserPathTransforms.cs) and its
/// neutral contract: with every new content setting at 0 the pipeline must produce exactly the
/// same frame as before the stage existed. The behavior tests pin the parts that are easy to get
/// wrong: fixed smoothing endpoints, simplification compaction, endpoint repeat counts and the
/// target-point-count speed derivation.
/// </summary>
public class LaserPathTransformsTests
{
    private const int Pps = 20000;

    private static LaserPoint Lit(int x, int y) => new(x, y, 65535, 65535, 65535);

    private static LaserProcessingSettings Settings()
    {
        var settings = new LaserProcessingSettings { Safety = { Calibrated = true } };
        return settings;
    }

    private static LaserPoint[] Line(params (int X, int Y)[] coordinates)
    {
        var points = new LaserPoint[coordinates.Length];
        for (var i = 0; i < coordinates.Length; i++)
            points[i] = Lit(coordinates[i].X, coordinates[i].Y);

        return points;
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

    [Fact]
    public void NeutralContent_DoesNotChangeTheFrame()
    {
        var input = ClosedSquare();
        var source = input.ToArray();

        var plain = new LaserPipeline.Session().Apply(Settings(), source, source.Length, out var plainCount, Pps);
        // Explicitly neutral: the class defaults are now a recommended starting point
        // (target count, endpoint repeats, path blanks, speck filter), so a fresh object
        // conditions the frame and no longer doubles as the neutral case.
        var neutralSettings = new LaserContentSettings
                                  {
                                      TargetPointCount = 0,
                                      EndpointRepeatPoints = 0,
                                      PathBlanks = 0,
                                      MinPathLength = 0,
                                      MinPathPoints = 0,
                                  };
        var neutral = new LaserPipeline.Session().Apply(Settings(), source, source.Length, out var neutralCount, Pps,
                                                        neutralSettings);

        Assert.Equal(plainCount, neutralCount);
        for (var i = 0; i < plainCount; i++)
        {
            Assert.Equal(plain[i].X, neutral[i].X);
            Assert.Equal(plain[i].Y, neutral[i].Y);
            Assert.Equal(plain[i].R, neutral[i].R);
            Assert.Equal(plain[i].G, neutral[i].G);
            Assert.Equal(plain[i].B, neutral[i].B);
            Assert.Equal(plain[i].I, neutral[i].I);
        }
    }

    [Fact]
    public void NeutralPathTransforms_ArePassthrough()
    {
        var input = Line((0, 0), (10, 10), (20, 0));
        var buffer = Array.Empty<LaserPoint>();

        var smoothed = LaserPathTransforms.ApplySmoothAndSimplify(input, input.Length, 0, 0f, buffer, out var smoothCount);
        Assert.Same(input, smoothed);
        Assert.Equal(input.Length, smoothCount);

        var repeated = LaserPathTransforms.ApplyEndpointRepeat(input, input.Length, 0, 0, buffer, out var repeatCount);
        Assert.Same(input, repeated);
        Assert.Equal(input.Length, repeatCount);

        Assert.Equal(0f, LaserPathTransforms.DeriveTargetSpeed(input, input.Length, 0, 8f));
    }

    [Fact]
    public void Smoothing_KeepsThePathEndpoints()
    {
        var input = Line((0, 0), (10, 20), (20, 0), (30, 20), (40, 0));
        var buffer = new LaserPoint[input.Length];

        var result = LaserPathTransforms.ApplySmoothAndSimplify(input, input.Length, 2, 0f, buffer, out var count);

        Assert.Equal(input.Length, count);
        Assert.Equal(0, result[0].X);
        Assert.Equal(0, result[0].Y);
        Assert.Equal(40, result[count - 1].X);
        Assert.Equal(0, result[count - 1].Y);
        Assert.NotEqual(20, result[1].Y);
    }

    [Fact]
    public void Simplify_DropsCollinearSamplesAndKeepsTheShape()
    {
        var line = Line((0, 0), (10, 0), (20, 0), (30, 0));
        var buffer = new LaserPoint[line.Length];
        var simplified = LaserPathTransforms.ApplySmoothAndSimplify(line, line.Length, 0, 1f, buffer, out var lineCount);
        Assert.Equal(2, lineCount);
        Assert.Equal(0, simplified[0].X);
        Assert.Equal(30, simplified[1].X);

        var bend = Line((0, 0), (10, 0), (20, 5), (30, 0));
        var bendBuffer = new LaserPoint[bend.Length];
        var kept = LaserPathTransforms.ApplySmoothAndSimplify(bend, bend.Length, 0, 1f, bendBuffer, out var bendCount);
        Assert.Equal(4, bendCount);
        Assert.Equal(5, kept[2].Y);
    }

    [Fact]
    public void EndpointRepeat_AddsStartAndEndRepeatsThenBlanks()
    {
        var input = Line((0, 0), (10, 0), (20, 0));
        var buffer = new LaserPoint[64];

        var result = LaserPathTransforms.ApplyEndpointRepeat(input, input.Length, 2, 3, buffer, out var count);

        Assert.Equal(10, count);
        Assert.True(result[0].I > 0);
        Assert.True(result[1].I > 0);
        Assert.Equal(0, result[0].X);
        Assert.Equal(0, result[1].X);

        // The path starts at index 2 and ends at index 4; two end repeats follow at 5 and 6.
        for (var i = 2; i <= 6; i++)
            Assert.True(result[i].I > 0);

        for (var i = 7; i <= 9; i++)
        {
            Assert.Equal(0, result[i].I);
            Assert.Equal(20, result[i].X);
        }
    }

    [Fact]
    public void EndpointRepeat_LeavesClosedPathsUntouched()
    {
        var input = Line((0, 0), (10, 0), (10, 10), (0, 10), (0, 0));
        var buffer = new LaserPoint[64];

        var result = LaserPathTransforms.ApplyEndpointRepeat(input, input.Length, 3, 4, buffer, out var count);

        Assert.Equal(input.Length, count);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(input[i].X, result[i].X);
            Assert.Equal(input[i].Y, result[i].Y);
            Assert.True(result[i].I > 0);
        }
    }

    [Fact]
    public void EndpointRepeat_TreatsNearCoincidentSeamAsClosed()
    {
        // The optimizer cuts a closed loop between two adjacent samples, so the run can start
        // and end one resample step apart rather than exactly on the same coordinate.
        var input = Line((0, 0), (500, 0), (500, 500), (0, 500));
        var buffer = new LaserPoint[64];

        var result = LaserPathTransforms.ApplyEndpointRepeat(input, input.Length, 8, 4, buffer, out var count);

        Assert.Equal(input.Length, count);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(input[i].X, result[i].X);
            Assert.Equal(input[i].Y, result[i].Y);
        }
    }

    [Fact]
    public void PathFilter_NeutralSettingsArePassthrough()
    {
        var input = Line((0, 0), (10, 0), (20, 0));
        var buffer = Array.Empty<LaserPoint>();

        var result = LaserPathTransforms.ApplyPathFilter(input, input.Length, 0f, 0f, 0, 0, 0, 0, 0,
                                                         buffer, out var count);

        Assert.Same(input, result);
        Assert.Equal(input.Length, count);
    }

    [Fact]
    public void PathFilter_DropsRunsShorterThanTheMinimum()
    {
        var input = new[]
                        {
                            Lit(0, 0), Lit(10, 0),
                            LaserPoint.CreateBlanked(10, 0),
                            Lit(0, 0), Lit(100, 0), Lit(200, 0),
                        };
        var buffer = new LaserPoint[64];

        var result = LaserPathTransforms.ApplyPathFilter(input, input.Length, 100f, 0f, 0, 0, 0, 0, 0,
                                                         buffer, out var count);

        Assert.Equal(4, count);
        Assert.Equal(0, result[0].I);
        Assert.Equal(0, result[1].X);
        Assert.Equal(100, result[2].X);
        Assert.Equal(200, result[3].X);
        for (var i = 1; i < count; i++)
            Assert.True(result[i].I > 0);
    }

    [Fact]
    public void PathFilter_KeepsTheLongestPathsWhenTheCountIsLimited()
    {
        var input = new[]
                        {
                            Lit(0, 0), Lit(10, 0),
                            LaserPoint.CreateBlanked(10, 0),
                            Lit(0, 100), Lit(100, 100),
                            LaserPoint.CreateBlanked(100, 100),
                            Lit(0, 200), Lit(50, 200),
                        };
        var buffer = new LaserPoint[64];

        var result = LaserPathTransforms.ApplyPathFilter(input, input.Length, 0f, 0f, 2, 0, 0, 0, 0,
                                                         buffer, out var count);

        // The 10-unit run is dropped; the 100- and 50-unit runs survive with their blanks.
        for (var i = 0; i < count; i++)
        {
            if (result[i].I > 0)
                Assert.NotEqual(0, result[i].Y);
        }

        Assert.Contains(result.AsSpan(0, count).ToArray(), p => p.I > 0 && p.Y == 100);
        Assert.Contains(result.AsSpan(0, count).ToArray(), p => p.I > 0 && p.Y == 200);
    }

    [Fact]
    public void PathFilter_TopsUpShortRunsToTheMinimumPointCount()
    {
        var input = Line((0, 0), (10, 0));
        var buffer = new LaserPoint[64];

        var result = LaserPathTransforms.ApplyPathFilter(input, input.Length, 0f, 0f, 0, 0, 6, 0, 0,
                                                         buffer, out var count);

        Assert.Equal(6, count);
        Assert.Equal(0, result[0].X);
        Assert.Equal(10, result[count - 1].X);
        for (var i = 0; i < count; i++)
            Assert.True(result[i].I > 0);
    }

    [Fact]
    public void PathFilter_FadesThePathEnds()
    {
        var input = Line((0, 0), (10, 0), (20, 0), (30, 0), (40, 0), (50, 0));
        var buffer = new LaserPoint[64];

        var result = LaserPathTransforms.ApplyPathFilter(input, input.Length, 0f, 0f, 0, 0, 0, 2, 2,
                                                         buffer, out var count);

        Assert.Equal(6, count);
        Assert.Equal(65535 / 3, result[0].I);
        Assert.Equal(65535 * 2 / 3, result[1].I);
        Assert.Equal(65535, result[2].I);
        Assert.Equal(65535, result[3].I);
        Assert.Equal(65535 * 2 / 3, result[4].I);
        Assert.Equal(65535 / 3, result[5].I);
    }

    [Fact]
    public void TargetSpeed_ReservesRampOverhead()
    {
        var input = ClosedSquare();
        const int target = 1000;
        const float rampSamples = 10f;

        var speed = LaserPathTransforms.DeriveTargetSpeed(input.ToArray(), input.Count, target, rampSamples);

        // One closed run of ~160000 units, minus one ramp pair (22 samples) of overhead.
        Assert.InRange(speed, 150f, 175f);
    }
}
