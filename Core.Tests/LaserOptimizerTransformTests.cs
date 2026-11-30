using System;
using System.Linq;
using T3.Core.DataTypes;
using Xunit;

namespace Core.Tests;

/// <summary>
/// Tests for the laser optimizer transform (Core/DataTypes/LaserOptimizerTransforms.cs) — the
/// algorithm lifted 1:1 from the [LaserOptimizer] operator and shared with the output-setup
/// pipeline. These pin the behavior the pipeline relies on: segment reordering with reversal,
/// distance-scaled blanked jumps, corner dwelling, and the pass-through mode.
/// </summary>
public class LaserOptimizerTransformTests
{
    private static LaserPoint Lit(int x, int y) => new(x, y, 65535, 65535, 65535);

    private static LaserPoint Blank(int x, int y) => LaserPoint.CreateBlanked(x, y);

    private static LaserOptimizerTransforms.Scratch _scratch = new();

    private static LaserOptimizerTransforms.Config Config(bool optimize = true, float maxJump = 5000f,
                                                          int blanking = 5, float cornerAngle = 30f, int anchors = 3)
        => new()
               {
                   EnableOptimization = optimize,
                   MaxJumpDistance = maxJump,
                   BlankingDelayPoints = blanking,
                   CornerAngleThreshold = cornerAngle,
                   CornerAnchorCount = anchors,
               };

    [Fact]
    public void Apply_EmptyInput_ReturnsEmpty()
    {
        var result = LaserOptimizerTransforms.Apply([], 0, Config(), _scratch);
        Assert.Empty(result);
    }

    [Fact]
    public void Apply_ReordersSegmentsIntoSeamOptimalTour()
    {
        // Three dots on a line with UNEQUAL gaps (3000 and 6000): the greedy tour from null
        // visits them near-to-far, but the frame is looped by the DAC continuously, so the
        // tour gets rotated to make the closing seam the shortest link. Starting at the
        // middle dot gives the minimal seam (3000) - that is the correct start now, not the
        // dot nearest the origin.
        var input = new[]
                        {
                            Blank(0, 0),
                            Lit(9000, 0), Blank(9000, 0),      // far
                            Lit(3000, 0), Blank(3000, 0),       // near
                            Lit(6000, 0), Blank(6000, 0),       // middle
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(), _scratch);

        var litPoints = result.Where(p => p.I > 0).ToArray();
        Assert.Equal(3, litPoints.Length);

        // Minimal seam: start and end of the loop are the two closest dots (3000 gap).
        var seamDx = litPoints[^1].X - litPoints[0].X;
        var seamDy = litPoints[^1].Y - litPoints[0].Y;
        Assert.True(MathF.Sqrt(seamDx * (float)seamDx + seamDy * (float)seamDy) <= 3000,
                    $"loop seam must be the shortest link, was {MathF.Sqrt(seamDx * (float)seamDx + seamDy * (float)seamDy)}");
    }

    [Fact]
    public void Apply_ReversesSegmentWhenCloserFromTheOtherEnd()
    {
        // A line segment whose END is nearer the origin than its start: the optimizer emits it
        // reversed (end first) to shorten the jump.
        var input = new[]
                        {
                            Lit(10000, 0), Lit(9000, 0), Lit(8000, 0), Blank(0, 0),
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(), _scratch);
        var litIndex = Array.FindIndex(result, p => p.I > 0);
        Assert.True(litIndex >= 0, "expected a lit point");
        Assert.Equal(8000, result[litIndex].X);
    }

    [Fact]
    public void Apply_InsertsBlankedJumpsBetweenShapes()
    {
        // Two single-point shapes (separated by a blank so they are two segments): the move
        // between them must be blanked, never lit - and it must be a RAMP from the previous
        // shape toward the target, ending settled at the target (a single-sample step is a
        // maximal-acceleration demand on the galvos).
        var input = new[]
                        {
                            Lit(0, 0),
                            Blank(0, 0),
                            Lit(20000, 0),
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(maxJump: 5000, blanking: 4), _scratch);

        // Between the two lit points there must be blanked points marching toward the target.
        var litIndices = new List<int>();
        for (var i = 0; i < result.Length; i++)
        {
            if (result[i].I > 0)
                litIndices.Add(i);
        }

        Assert.Equal(2, litIndices.Count);
        var between = result[(litIndices[0] + 1)..litIndices[1]];
        Assert.NotEmpty(between);
        Assert.All(between, p => Assert.Equal(0, p.I));

        // All travel samples stay on the path (between the two shapes, never past the target)...
        Assert.All(between, p => Assert.InRange(p.X, 0, 20000));

        // ...advance monotonically toward the target...
        for (var i = 1; i < between.Length; i++)
            Assert.True(between[i].X >= between[i - 1].X, "travel samples must advance toward the target");

        // ...and the last samples settle at the target so the scanners stop before the beam opens.
        Assert.Equal(20000, between[^1].X);
    }

    [Fact]
    public void Apply_NoReordering_KeepsOriginalOrder()
    {
        var input = new[]
                        {
                            Blank(0, 0),
                            Lit(9000, 0), Blank(9000, 0),
                            Lit(3000, 0), Blank(3000, 0),
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(optimize: false), _scratch);
        var litIndex = Array.FindIndex(result, p => p.I > 0);
        Assert.True(litIndex >= 0, "expected a lit point");
        Assert.Equal(9000, result[litIndex].X);
    }

    [Fact]
    public void Apply_SharpCornerGetsDwellAnchors()
    {
        // A V shape (sharp corner at the middle point) with an angle threshold high enough to
        // trigger dwelling: the corner point repeats.
        var input = new[]
                        {
                            Lit(0, 0), Lit(1000, 1000), Lit(2000, 0),
                        };

        var anchors = 3;
        var result = LaserOptimizerTransforms.Apply(input, input.Length,
                                                    Config(optimize: false, cornerAngle: 170f, anchors: anchors), _scratch);
        var cornerCount = 0;
        foreach (var p in result)
        {
            if (p.I > 0 && p.X == 1000)
                cornerCount++;
        }

        // The corner point appears once plus (anchors - 1) repeats.
        Assert.Equal(anchors, cornerCount);
    }

    [Fact]
    public void Apply_BlankedOnlyInput_CollapsesToSinglePoint()
    {
        // No lit runs: FindSegments yields nothing and the tour emits the first point only.
        var input = new[] { Blank(100, 100), Blank(200, 200), Blank(300, 300) };
        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(), _scratch);
        Assert.Single(result);
        Assert.Equal(0, result[0].I);
    }

    [Fact]
    public void Apply_ReversedSegment_BlanksToItsEntryEnd()
    {
        // Three two-point segments. The middle one is drawn right-to-left, so the tour visits it
        // reversed (from its END); the seam rotation emits it last. The blanked travel before a
        // segment must land where its first LIT sample is - approaching the other end and then
        // jumping across the whole segment with the beam on is a maximal-acceleration lit stroke
        // (the exact hazard the blanked ramps exist to prevent).
        var input = new[]
                        {
                            Lit(0, 0), Lit(100, 0), Blank(100, 0),
                            Lit(20000, 0), Lit(200, 0), Blank(200, 0),
                            Lit(20050, 0), Lit(20150, 0),
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(maxJump: 5000, blanking: 5), _scratch);

        for (var i = 1; i < result.Length; i++)
        {
            if (result[i].I <= 0 || result[i - 1].I > 0)
                continue;

            var dx = (float)(result[i].X - result[i - 1].X);
            var dy = (float)(result[i].Y - result[i - 1].Y);
            var step = MathF.Sqrt(dx * dx + dy * dy);
            Assert.True(step <= 5000f,
                        $"blanked travel ended at ({result[i - 1].X},{result[i - 1].Y}) but the beam opens at ({result[i].X},{result[i].Y}) - {step} units lit");
        }
    }

    [Fact]
    public void EstimateResultSize_HugeCountStaysPositiveAndCapped()
    {
        // 20M points at the widest blanking/anchor setting overflows the int product
        // (20M * 110 > int.MaxValue): the estimate went negative, the scratch buffer was never
        // grown and a huge frame optimized to nothing instead of to the cap.
        Assert.Equal(LaserOptimizerTransforms.MaxOutputPoints,
                     LaserOptimizerTransforms.EstimateResultSize(20_000_000, 100, 10));

        // Small frames keep the exact worst case.
        Assert.Equal(10 * (1 + 5 + 2) + 1, LaserOptimizerTransforms.EstimateResultSize(10, 5, 3));
    }

    [Fact]
    public void Apply_JoinsRunsWhoseEndpointsMeet()
    {
        // A mesh corner: the generator emits each edge as its own shape, 400 units apart. The
        // wall showed the blanking between them as a gap the preview does not have; the optimizer
        // must fuse the two strokes into one continuous line.
        var input = new[]
                        {
                            Lit(0, 0), Lit(1000, 0),
                            Blank(1000, 0), Blank(1100, 0), Blank(1200, 0), Blank(1300, 0), Blank(1400, 0),
                            Lit(1400, 0), Lit(2400, 0),
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(optimize: false, blanking: 5), _scratch);

        for (var i = 1; i < result.Length; i++)
            Assert.False(result[i - 1].I > 0 && result[i].I <= 0, $"a blank at {i} splits a near seam");
        Assert.Equal(0, result[0].X);
        Assert.Equal(2400, result[^1].X);
        Assert.True(result.Length >= 4);
    }

    [Fact]
    public void Apply_KeepsBlankingBetweenDistantShapes()
    {
        var input = new[]
                        {
                            Lit(0, 0), Lit(1000, 0),
                            Blank(1000, 0), Blank(2000, 0), Blank(3000, 0),
                            Lit(20000, 0), Lit(21000, 0),
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(optimize: false, blanking: 5), _scratch);

        for (var i = 1; i < result.Length; i++)
        {
            if (result[i - 1].I <= 0 || result[i].I > 0)
                continue;

            // The two strokes stay separated: a real jump keeps its dark travel.
            Assert.True(i + 1 < result.Length);
            return;
        }

        Assert.Fail("expected the distant shapes to keep their blanking");
    }

    [Fact]
    public void Apply_DoesNotJoinRunsThatReverseAtTheSeam()
    {
        // Two unrelated strokes end near each other but travel in opposite directions. Joining
        // them makes the beam double back along the same line - the bright spike seen on the wall.
        var input = new[]
                        {
                            Lit(0, 0), Lit(1000, 0),
                            Blank(1000, 0), Blank(1100, 0), Blank(1200, 0),
                            Lit(1200, 0), Lit(200, 0),
                        };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(optimize: false, blanking: 2), _scratch);

        for (var i = 1; i < result.Length; i++)
        {
            if (result[i - 1].I > 0 && result[i].I <= 0)
                return;
        }

        Assert.Fail("reversing strokes must keep their blanking");
    }

    [Fact]
    public void Apply_RotatesTheSeamToAFlatEdge()
    {
        // A dense closed square plus a far dot: the unrotated frame ends at the square's corner,
        // which is exactly where the DAC loop transition lands (the rounded, gapped wall corner).
        var input = new List<LaserPoint>();
        const int samples = 40;
        const int half = 10000;
        var corners = new[]
                          {
                              (-half, -half), (half, -half), (half, half), (-half, half), (-half, -half),
                          };
        for (var side = 0; side < 4; side++)
        {
            var (ax, ay) = corners[side];
            var (bx, by) = corners[side + 1];
            for (var s = 0; s < samples; s++)
            {
                var t = s / (double)samples;
                input.Add(Lit((int)(ax + (bx - ax) * t), (int)(ay + (by - ay) * t)));
            }
        }

        input.Add(input[0]);
        input.Add(Blank(20000, 20000));
        input.Add(Lit(20000, 20000));

        var config = Config(optimize: false, blanking: 1);
        config.RotateSeamToFlatPoint = true;

        var result = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count, config, _scratch);

        Assert.True(result[0].I > 0, "the rotated frame must start on a lit sample");
        var dx = (float)(result[0].X - result[^1].X);
        var dy = (float)(result[0].Y - result[^1].Y);
        var seam = MathF.Sqrt(dx * dx + dy * dy);
        Assert.True(seam < 2000f, $"the loop seam must land on a flat edge, was {seam:0} units");
    }

    [Fact]
    public void Apply_KeepsTheSeamNearItsPreviousFlatSpot()
    {
        // The seam may only move when its spot stops being flat: chasing the flattest point every
        // frame drags the seam (and the DAC turnaround dwell) around the drawing as the content
        // animates, which reads as a bright dot wandering along the lines.
        const int samples = 40;
        const int half = 10000;
        var input = new List<LaserPoint>();
        var corners = new[]
                          {
                              (-half, -half), (half, -half), (half, half), (-half, half), (-half, -half),
                          };
        for (var side = 0; side < 4; side++)
        {
            var (ax, ay) = corners[side];
            var (bx, by) = corners[side + 1];
            for (var s = 0; s < samples; s++)
            {
                var t = s / (double)samples;
                input.Add(Lit((int)(ax + (bx - ax) * t), (int)(ay + (by - ay) * t)));
            }
        }

        input.Add(input[0]);
        input.Add(Blank(20000, 20000));
        input.Add(Lit(20000, 20000));

        var config = Config(optimize: false, blanking: 1);
        config.RotateSeamToFlatPoint = true;

        var first = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count, config, _scratch);
        var anchorX = first[0].X;
        var anchorY = first[0].Y;
        Assert.True(first[0].I > 0);

        // Move the whole drawing: the previous seam spot moved with it, and that is the spot the
        // seam should follow, even though every edge of the square is equally flat.
        const int shift = 3000;
        var moved = input.Select(p => p.I > 0 ? Lit(p.X + shift, p.Y + shift) : Blank(p.X + shift, p.Y + shift))
                         .ToArray();

        var second = LaserOptimizerTransforms.Apply(moved, moved.Length, config, _scratch);
        var dx = (float)second[0].X - (anchorX + shift);
        var dy = (float)second[0].Y - (anchorY + shift);
        var drift = MathF.Sqrt(dx * dx + dy * dy);
        Assert.True(drift < 500f, $"the seam must stay on its previous flat spot, drifted {drift:0} units");
    }

    [Fact]
    public void Apply_ClosesTheShutterAtTheShapeExit()
    {
        // The generator's blank sits at the jump *target*. One dark sample at the exit is what
        // gives the diode time to close; without it the first part of every jump draws lit.
        var input = new[] { Lit(0, 0), Lit(1000, 0), Blank(5000, 0), Lit(6000, 0), Lit(7000, 0) };

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(optimize: false, blanking: 1), _scratch);

        var exit = -1;
        for (var i = 0; i < result.Length; i++)
        {
            if (result[i].X == 1000 && result[i].I > 0)
            {
                exit = i;
                break;
            }
        }

        Assert.True(exit >= 0);
        Assert.True(exit + 1 < result.Length);
        Assert.True(result[exit + 1].I <= 0, "the sample after a shape exit must be dark");
        Assert.Equal(1000, result[exit + 1].X);
        Assert.Equal(0, result[exit + 1].Y);
    }

    [Fact]
    public void Apply_DwellsOnlyAtSimplifiedCorners()
    {
        // A densely sampled regular hexagon: its 120° corners are invisible to the per-sample
        // 30° check, and widening that check caught jitter (the 1741-point explosion). The
        // windowed simplified detector must dwell the six real vertices and nothing on the edges.
        var input = new List<LaserPoint>();
        const int radius = 10000;
        const int samplesPerSide = 20;
        for (var side = 0; side < 6; side++)
        {
            var a0 = side * Math.PI / 3.0;
            var a1 = (side + 1) * Math.PI / 3.0;
            for (var s = 0; s < samplesPerSide; s++)
            {
                var t = s / (double)samplesPerSide;
                var x = (int)(radius * (Math.Cos(a0) + (Math.Cos(a1) - Math.Cos(a0)) * t));
                var y = (int)(radius * (Math.Sin(a0) + (Math.Sin(a1) - Math.Sin(a0)) * t));
                input.Add(Lit(x, y));
            }
        }

        input.Add(input[0]);

        var result = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count,
                                                    Config(optimize: false, blanking: 1, cornerAngle: 30f, anchors: 2),
                                                    _scratch);

        var cornerDwells = 0;
        for (var i = 1; i < result.Length; i++)
        {
            if (result[i].I > 0 && result[i].X == result[i - 1].X && result[i].Y == result[i - 1].Y)
                cornerDwells++;
        }

        Assert.True(cornerDwells >= 5,
                    $"expected the hexagon's corners to dwell, found {cornerDwells}; " +
                    $"input={input.Count} result={result.Length}");
        Assert.True(result.Length <= input.Count + 120,
                    $"corner dwell must stay local, grew {input.Count} -> {result.Length}");
    }

    [Fact]
    public void Apply_DwellsBothEndsOfAClosedRun()
    {
        // The runtime motion settings: CornerAnchorCount 3 plus CornerSettleUs 250 converts to
        // 5 settle points at 20 kpps, so a closed corner must get 8 repeated samples at BOTH of
        // its ends. The exit end is the one that used to get a single lit sample before the
        // transition blank - the rounded bottom-left corner on the wall.
        const int sideSamples = 40;
        const int extent = 23171;
        var input = new List<LaserPoint>();

        void Edge(int x0, int y0, int x1, int y1)
        {
            for (var s = 0; s < sideSamples; s++)
            {
                var t = s / (double)sideSamples;
                input.Add(Lit((int)(x0 + (x1 - x0) * t), (int)(y0 + (y1 - y0) * t)));
            }
        }

        Edge(-extent, -extent, extent, -extent);
        Edge(extent, -extent, extent, extent);
        Edge(extent, extent, -extent, extent);
        Edge(-extent, extent, -extent, -extent);
        input.Add(Lit(-extent, -extent));

        var config = Config(optimize: false, blanking: 5, cornerAngle: 30f, anchors: 3);
        config.CornerSettleUs = 250f;
        config.PointsPerSecond = 20000;

        var result = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count, config, _scratch);

        var runStart = -1;
        var runEnd = -1;
        for (var i = 0; i < result.Length; i++)
        {
            if (result[i].I > 0)
            {
                if (runStart < 0)
                    runStart = i;
                runEnd = i;
            }
            else if (runStart >= 0)
            {
                break;
            }
        }

        Assert.True(runStart >= 0 && runEnd > runStart, "the square must survive as one lit run");

        var startDwell = 1;
        while (runStart + startDwell <= runEnd
               && result[runStart + startDwell].X == result[runStart].X
               && result[runStart + startDwell].Y == result[runStart].Y
               && result[runStart + startDwell].I > 0)
            startDwell++;

        var exitDwell = 1;
        while (runEnd - exitDwell >= runStart
               && result[runEnd - exitDwell].X == result[runEnd].X
               && result[runEnd - exitDwell].Y == result[runEnd].Y
               && result[runEnd - exitDwell].I > 0)
            exitDwell++;

        Assert.True(startDwell >= 8, $"entry corner dwelled only {startDwell} samples");
        Assert.True(exitDwell >= 8, $"exit corner dwelled only {exitDwell} samples");
    }

    [Fact]
    public void Apply_DwellsExitCornerEvenWhenTheEntryIsAlreadyDwelled()
    {
        // The earlier corner pass (and the optimizer's own tour) repeats the run's first
        // samples. The closed-run detector must not measure the turn across those duplicates:
        // a zero-length window used to make it skip the exit corner entirely, which read as
        // the vertical edge stopping short of the bottom-left corner on the wall.
        const int sideSamples = 40;
        const int extent = 23171;
        var input = new List<LaserPoint>();

        void Edge(int x0, int y0, int x1, int y1)
        {
            for (var s = 0; s < sideSamples; s++)
            {
                var t = s / (double)sideSamples;
                input.Add(Lit((int)(x0 + (x1 - x0) * t), (int)(y0 + (y1 - y0) * t)));
            }
        }

        Edge(-extent, -extent, extent, -extent);
        Edge(extent, -extent, extent, extent);
        Edge(extent, extent, -extent, extent);
        Edge(-extent, extent, -extent, -extent);
        input.Add(Lit(-extent, -extent));

        // Pre-repeat the entry corner, exactly like a prior dwell pass does.
        input.InsertRange(1, new[] { Lit(-extent, -extent), Lit(-extent, -extent), Lit(-extent, -extent) });

        var config = Config(optimize: false, blanking: 5, cornerAngle: 30f, anchors: 3);
        config.CornerSettleUs = 250f;
        config.PointsPerSecond = 20000;

        var result = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count, config, _scratch);

        var runStart = -1;
        var runEnd = -1;
        for (var i = 0; i < result.Length; i++)
        {
            if (result[i].I > 0)
            {
                if (runStart < 0)
                    runStart = i;
                runEnd = i;
            }
            else if (runStart >= 0)
            {
                break;
            }
        }

        Assert.True(runStart >= 0 && runEnd > runStart, "the square must survive as one lit run");

        var exitDwell = 1;
        while (runEnd - exitDwell >= runStart
               && result[runEnd - exitDwell].X == result[runEnd].X
               && result[runEnd - exitDwell].Y == result[runEnd].Y
               && result[runEnd - exitDwell].I > 0)
            exitDwell++;

        Assert.True(exitDwell >= 8, $"exit corner dwelled only {exitDwell} samples");
    }

    [Fact]
    public void Apply_CapsStackedRepeatDwell()
    {
        // Mesh vertices and the optimizer's tour both repeat corner samples; the dwell pass used
        // to add its own on top, leaving 20+ identical samples (the beam parks, a bright dot
        // burns, and the drawing reads as slow). No corner may exceed the dwell budget.
        const int extent = 20000;
        var input = new List<LaserPoint>();
        for (var s = 0; s < 40; s++)
            input.Add(Lit(-extent + (int)(s / 39.0 * 2 * extent), -extent));
        for (var d = 0; d < 20; d++)
            input.Add(Lit(extent, -extent));
        for (var s = 0; s < 40; s++)
            input.Add(Lit(extent, -extent + (int)(s / 39.0 * 2 * extent)));

        var config = Config(optimize: false, blanking: 5, cornerAngle: 30f, anchors: 3);
        config.CornerSettleUs = 250f;
        config.PointsPerSecond = 20000;

        var result = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count, config, _scratch);

        var longest = 1;
        var run = 1;
        for (var i = 1; i < result.Length; i++)
        {
            var same = result[i].I > 0 && result[i - 1].I > 0
                       && result[i].X == result[i - 1].X && result[i].Y == result[i - 1].Y;
            run = same ? run + 1 : 1;
            if (run > longest)
                longest = run;
        }

        Assert.True(longest <= 8, $"repeated lit samples must stay within the dwell budget, found {longest}");
    }

    [Fact]
    public void Apply_VelocityProfileRampsIntoAndOutOfTheSegment()
    {
        // 40000 units of straight run at 500 units/sample and 62.5 units/sample²: the beam must
        // leave the start from rest, cruise near 500, and arrive at the end from rest. That is
        // the ofxLaser trapezoid - the corner is sharp because the beam is already stopped.
        var input = new List<LaserPoint>();
        for (var s = 0; s <= 60; s++)
            input.Add(Lit(-20000 + s * 40000 / 60, 0));

        var config = Config(optimize: false, blanking: 5, cornerAngle: 30f, anchors: 3);
        config.PointsPerSecond = 20000;
        config.VelocityProfileSpeed = 500f;
        config.VelocityProfileAcceleration = 62.5f;

        var result = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count, config, _scratch);

        var lit = result.Where(p => p.I > 0).ToArray();
        Assert.True(lit.Length is > 70 and < 120, $"expected ~89 profile samples, got {lit.Length}");
        Assert.Equal(-20000, lit[0].X);
        Assert.Equal(20000, lit[^1].X);

        var firstStep = Math.Abs(lit[1].X - lit[0].X);
        var lastStep = Math.Abs(lit[^1].X - lit[^2].X);
        var midStep = Math.Abs(lit[lit.Length / 2].X - lit[lit.Length / 2 - 1].X);

        Assert.True(firstStep < 100, $"the ramp must start slow, first step was {firstStep}");
        Assert.True(lastStep < 100, $"the ramp must end slow, last step was {lastStep}");
        Assert.True(midStep is > 400 and <= 510, $"the cruise step must be ~500, was {midStep}");
    }

    [Fact]
    public void Apply_VelocityProfileReplacesTheCornerDwell()
    {
        // With the profile on, every corner decelerates to rest, so the static dwell must be
        // gone: at most the two rest samples (one per adjoining segment), never an 8-sample park.
        const int sideSamples = 40;
        const int extent = 23171;
        var input = new List<LaserPoint>();

        void Edge(int x0, int y0, int x1, int y1)
        {
            for (var s = 0; s < sideSamples; s++)
            {
                var t = s / (double)sideSamples;
                input.Add(Lit((int)(x0 + (x1 - x0) * t), (int)(y0 + (y1 - y0) * t)));
            }
        }

        Edge(-extent, -extent, extent, -extent);
        Edge(extent, -extent, extent, extent);
        Edge(extent, extent, -extent, extent);
        Edge(-extent, extent, -extent, -extent);
        input.Add(Lit(-extent, -extent));

        var config = Config(optimize: false, blanking: 5, cornerAngle: 30f, anchors: 3);
        config.CornerSettleUs = 250f;
        config.MotionResponseUs = 0f;
        config.PointsPerSecond = 20000;
        config.VelocityProfileSpeed = 500f;
        config.VelocityProfileAcceleration = 62.5f;

        var result = LaserOptimizerTransforms.Apply(input.ToArray(), input.Count, config, _scratch);

        var longest = 1;
        var run = 1;
        for (var i = 1; i < result.Length; i++)
        {
            var same = result[i].I > 0 && result[i - 1].I > 0
                       && result[i].X == result[i - 1].X && result[i].Y == result[i - 1].Y;
            run = same ? run + 1 : 1;
            if (run > longest)
                longest = run;
        }

        Assert.True(longest <= 2, $"the profile must replace the corner dwell, found {longest} repeats");

        // Every corner must show the deceleration ramp, not just the run's ends: the last step
        // before a corner is far shorter than the cruise. (A skipped window mark used to leave
        // the interior corners unshaped - full-speed samples straight through the turn.)
        var corners = new[] { (-extent, -extent), (extent, -extent), (extent, extent), (-extent, extent) };
        foreach (var (cx, cy) in corners)
        {
            // The profile forces each segment's last sample to the segment end, so the corner is
            // expected on its exact coordinate. Search from the end: that is the exit occurrence,
            // the one with an incoming segment to decelerate.
            var nearest = -1;
            for (var i = result.Length - 1; i >= 0; i--)
            {
                if (result[i].I <= 0)
                    continue;

                var offsetX = result[i].X - cx;
                var offsetY = result[i].Y - cy;
                if (offsetX * (long)offsetX + offsetY * (long)offsetY <= 1)
                {
                    nearest = i;
                    break;
                }
            }

            Assert.True(nearest > 0, $"corner ({cx},{cy}) is missing from the frame");

            var previous = -1;
            for (var i = nearest - 1; i >= 0; i--)
            {
                if (result[i].I > 0 && (result[i].X != cx || result[i].Y != cy))
                {
                    previous = i;
                    break;
                }
            }

            Assert.True(previous >= 0, $"no sample before corner ({cx},{cy})");
            var dx = result[nearest].X - result[previous].X;
            var dy = result[nearest].Y - result[previous].Y;
            var step = Math.Sqrt(dx * dx + dy * dy);
            Assert.True(step < 120, $"corner ({cx},{cy}) must be reached from rest, last step was {step:0}");
        }
    }

    [Fact]
    public void Apply_BoundedOutput_NeverExceedsCap()
    {
        // Many scattered lit points with generous blanking: the result must stay within the
        // hard cap rather than overrunning the scratch buffer.
        var input = new LaserPoint[2000];
        for (var i = 0; i < input.Length; i++)
            input[i] = Lit((i * 977) % 65536 - 32768, (i * 1231) % 65536 - 32768);

        var result = LaserOptimizerTransforms.Apply(input, input.Length, Config(maxJump: 500, blanking: 100, anchors: 10), _scratch);
        Assert.True(result.Length <= LaserOptimizerTransforms.MaxOutputPoints);
    }
}
