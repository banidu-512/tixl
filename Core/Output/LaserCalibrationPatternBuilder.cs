#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using T3.Core.DataTypes;

namespace T3.Core.Output;

/// <summary>
/// Builds the calibration pattern frames the [LaserCalibrator] streams to the projector: an NxN
/// dot grid over the laser field, emitted as row-sweep steps — one grid row lit per frame, dots
/// separated by blanked travel and held with a dwell so the camera registers stable blobs.
/// The row sweep gives the detection a temporal cue the camera's viewpoint cannot break: the
/// frame index names the row, and within a row the dots chain from the previous row's first blob,
/// so correspondence survives any camera position that keeps rows apart. Safety: coordinates are
/// clamped to the pattern extent, dwell is hard-capped, intensity is clamped well below damage
/// levels — a stationary full-power beam is the one thing this pattern must never emit.
/// </summary>
public static class LaserCalibrationPatternBuilder
{
    /// <summary>Hard safety caps applied to every frame the builder emits.</summary>
    public const int MaxExtent = 32000;
    public const int MaxDwell = 400;

    /// <summary>The grid: NxN points, row-major from -max to +max on both axes (y grows upward in
    /// laser space — irrelevant to the fit, the homography absorbs orientation).</summary>
    public static Vector2[] BuildGrid(int gridSize, int halfExtent)
    {
        gridSize = Math.Clamp(gridSize, 2, 21);
        halfExtent = Math.Clamp(halfExtent, 2000, MaxExtent);
        var points = new Vector2[gridSize * gridSize];
        var i = 0;
        for (var y = 0; y < gridSize; y++)
        {
            for (var x = 0; x < gridSize; x++)
            {
                var lx = -halfExtent + 2f * halfExtent * x / (gridSize - 1);
                var ly = -halfExtent + 2f * halfExtent * y / (gridSize - 1);
                points[i++] = new Vector2(lx, ly);
            }
        }

        return points;
    }

    /// <summary>The fully blanked ambient frame the camera captures before the dots start - the
    /// background image the detection subtracts.</summary>
    public static LaserPoint[] BuildBackgroundFrame()
    {
        return new[]
                   {
                       LaserPoint.CreateBlanked(0, 0),
                       LaserPoint.CreateBlanked(0, 0),
                       LaserPoint.CreateBlanked(0, 0),
                       LaserPoint.CreateBlanked(0, 0),
                       LaserPoint.CreateBlanked(0, 0),
                       LaserPoint.CreateBlanked(0, 0),
                   };
    }

    /// <summary>One dot alone on the field - the corner anchor step and the round-trip probes.</summary>
    public static LaserPoint[] BuildSinglePointFrame(Vector2 point, int dwell, int intensity)
    {
        dwell = Math.Clamp(dwell, 1, MaxDwell);
        intensity = Math.Clamp(intensity, 0, 65535);
        var x = (int)Math.Clamp(MathF.Round(point.X), -MaxExtent, MaxExtent);
        var y = (int)Math.Clamp(MathF.Round(point.Y), -MaxExtent, MaxExtent);
        // A long blanked approach: the scanner must fully arrive (and stop ringing) before the
        // first lit sample - the anchor dot is the calibration's reference and a motion smear
        // here displaces the whole fit
        var points = new List<LaserPoint>(dwell + 6);
        for (var approach = 0; approach < 5; approach++)
            points.Add(LaserPoint.CreateBlanked(x, y));
        for (var i = 0; i < dwell; i++)
            points.Add(new LaserPoint(x, y, intensity, intensity, intensity));

        return points.ToArray();
    }

    /// <summary>One grid row lit, everything else blank: the row-sweep step. Dots get a blanked
    /// approach (the scanner travels dark), then the dwell hold. The frame loops, so the last dot
    /// also needs the blank jump back to the first - folded into the first dot's approach.</summary>
    public static LaserPoint[] BuildRowFrame(Vector2[] grid, int gridSize, int row, int dwell, int intensity)
    {
        dwell = Math.Clamp(dwell, 1, MaxDwell);
        intensity = Math.Clamp(intensity, 0, 65535);
        var points = new List<LaserPoint>(gridSize * (dwell + 6));
        int previousX = 0, previousY = 0;
        for (var x = 0; x < gridSize; x++)
        {
            var gx = (int)Math.Clamp(MathF.Round(grid[row * gridSize + x].X), -MaxExtent, MaxExtent);
            var gy = (int)Math.Clamp(MathF.Round(grid[row * gridSize + x].Y), -MaxExtent, MaxExtent);

            if (x > 0)
            {
                for (var step = 1; step <= 4; step++)
                {
                    var t = step / 5f;
                    points.Add(LaserPoint.CreateBlanked(
                        (int)Math.Clamp(MathF.Round(previousX + (gx - previousX) * t), -MaxExtent, MaxExtent),
                        (int)Math.Clamp(MathF.Round(previousY + (gy - previousY) * t), -MaxExtent, MaxExtent)));
                }
            }

            var settles = x > 0 ? 3 : 5;
            for (var settle = 0; settle < settles; settle++)
                points.Add(LaserPoint.CreateBlanked(gx, gy));
            for (var i = 0; i < dwell; i++)
                points.Add(new LaserPoint(gx, gy, intensity, intensity, intensity));

            previousX = gx;
            previousY = gy;
        }

        // Close the frame loop: the last dot wraps to the first on every playback loop, and an
        // unblanked full-field jump there draws the diagonal streak the camera photographs
        for (var step = 1; step <= 6; step++)
        {
            var t = step / 6f;
            var firstGx = (int)Math.Clamp(MathF.Round(grid[row * gridSize].X), -MaxExtent, MaxExtent);
            var firstGy = (int)Math.Clamp(MathF.Round(grid[row * gridSize].Y), -MaxExtent, MaxExtent);
            points.Add(LaserPoint.CreateBlanked(
                (int)Math.Clamp(MathF.Round(previousX + (firstGx - previousX) * t), -MaxExtent, MaxExtent),
                (int)Math.Clamp(MathF.Round(previousY + (firstGy - previousY) * t), -MaxExtent, MaxExtent)));
        }

        return points.ToArray();
    }

    /// <summary>The whole grid at once - the round-trip verification step after the fit, and the
    /// idle preview. Same blank-approach + dwell shape as the row step. <paramref name="extraPoints"/>
    /// (e.g. the edge midpoints) are appended as dots after the grid.</summary>
    public static LaserPoint[] BuildGridFrame(Vector2[] grid, int gridSize, int dwell, int intensity, Vector2[]? extraPoints = null)
    {
        dwell = Math.Clamp(dwell, 1, MaxDwell);
        intensity = Math.Clamp(intensity, 0, 65535);
        var extra = extraPoints ?? [];
        var points = new List<LaserPoint>((gridSize * gridSize + extra.Length) * (dwell + 6));
        var hasPrevious = false;
        int previousX = 0, previousY = 0;
        for (var i = 0; i < gridSize * gridSize; i++)
        {
            var gx = (int)Math.Clamp(MathF.Round(grid[i].X), -MaxExtent, MaxExtent);
            var gy = (int)Math.Clamp(MathF.Round(grid[i].Y), -MaxExtent, MaxExtent);

            if (hasPrevious)
            {
                for (var step = 1; step <= 4; step++)
                {
                    var t = step / 5f;
                    points.Add(LaserPoint.CreateBlanked(
                        (int)Math.Clamp(MathF.Round(previousX + (gx - previousX) * t), -MaxExtent, MaxExtent),
                        (int)Math.Clamp(MathF.Round(previousY + (gy - previousY) * t), -MaxExtent, MaxExtent)));
                }
            }
            else
            {
                points.Add(LaserPoint.CreateBlanked(gx, gy));
            }

            for (var settle = 0; settle < 3; settle++)
                points.Add(LaserPoint.CreateBlanked(gx, gy));
            for (var d = 0; d < dwell; d++)
                points.Add(new LaserPoint(gx, gy, intensity, intensity, intensity));

            hasPrevious = true;
            previousX = gx;
            previousY = gy;
        }

        foreach (var extraPoint in extra)
        {
            var ex = (int)Math.Clamp(MathF.Round(extraPoint.X), -MaxExtent, MaxExtent);
            var ey = (int)Math.Clamp(MathF.Round(extraPoint.Y), -MaxExtent, MaxExtent);
            points.Add(LaserPoint.CreateBlanked(ex, ey));
            points.Add(LaserPoint.CreateBlanked(ex, ey));
            for (var d = 0; d < dwell; d++)
                points.Add(new LaserPoint(ex, ey, intensity, intensity, intensity));
        }

        // Close the frame loop back to the first grid dot - the wrap jump is full-field and
        // would draw a diagonal streak on every loop
        if (grid.Length > 0)
        {
            var firstX = (int)Math.Clamp(MathF.Round(grid[0].X), -MaxExtent, MaxExtent);
            var firstY = (int)Math.Clamp(MathF.Round(grid[0].Y), -MaxExtent, MaxExtent);
            for (var step = 1; step <= 6; step++)
            {
                var t = step / 6f;
                points.Add(LaserPoint.CreateBlanked(
                    (int)Math.Clamp(MathF.Round(previousX + (firstX - previousX) * t), -MaxExtent, MaxExtent),
                    (int)Math.Clamp(MathF.Round(previousY + (firstY - previousY) * t), -MaxExtent, MaxExtent)));
            }
        }

        return points.ToArray();
    }

    /// <summary>A square outline for the scan-rate stage: 4 corners, no dwell beyond the travel
    /// approach, uniform samples per side. Corners are the stress point - the scan-rate stage
    /// measures how far the drawn path cuts each corner at the device's current rate.</summary>
    public static LaserPoint[] BuildSquareFrame(int halfExtent, int samplesPerSide, int intensity = 20000)
    {
        halfExtent = Math.Clamp(halfExtent, 2000, MaxExtent);
        samplesPerSide = Math.Clamp(samplesPerSide, 24, 600);
        intensity = Math.Clamp(intensity, 0, 65535);
        var points = new List<LaserPoint>(samplesPerSide * 4 + 8);

        void Side(int x0, int y0, int x1, int y1)
        {
            points.Add(LaserPoint.CreateBlanked(x0, y0));
            points.Add(LaserPoint.CreateBlanked(x0, y0));
            for (var i = 0; i < samplesPerSide; i++)
            {
                var t = i / (float)samplesPerSide;
                points.Add(new LaserPoint((int)Math.Clamp(MathF.Round(x0 + (x1 - x0) * t), -MaxExtent, MaxExtent),
                                          (int)Math.Clamp(MathF.Round(y0 + (y1 - y0) * t), -MaxExtent, MaxExtent),
                                          intensity, intensity, intensity));
            }
        }

        Side(-halfExtent, -halfExtent, halfExtent, -halfExtent);
        Side(halfExtent, -halfExtent, halfExtent, halfExtent);
        Side(halfExtent, halfExtent, -halfExtent, halfExtent);
        Side(-halfExtent, halfExtent, -halfExtent, -halfExtent);
        return points.ToArray();
    }

    /// <summary>Three patches side by side (red, green, blue) at one level for the diode-balance
    /// stage: the camera reads each patch's colour response and the stage derives per-channel
    /// gains that make the three diodes read equal.</summary>
    public static LaserPoint[] BuildBalanceFrame(int halfExtent, int level, int samplesPerSide,
                                                 bool red = true, bool green = true, bool blue = true)
    {
        halfExtent = Math.Clamp(halfExtent, 2000, MaxExtent);
        level = Math.Clamp(level, 2000, 65535);
        samplesPerSide = Math.Clamp(samplesPerSide, 20, 400);

        // Square patches across the middle band, one per AVAILABLE channel (single- and
        // dual-colour lasers: balance is only measured between the channels that exist)
        var patchSize = halfExtent / 2;
        var y = halfExtent / 4;
        var patches = new List<(int X0, int R, int G, int B)>();
        var slot = 0;
        if (red) { patches.Add((-halfExtent + halfExtent / 8 + slot * (patchSize + halfExtent / 8), level, 0, 0)); slot++; }
        if (green) { patches.Add((-halfExtent + halfExtent / 8 + slot * (patchSize + halfExtent / 8), 0, level, 0)); slot++; }
        if (blue) { patches.Add((-halfExtent + halfExtent / 8 + slot * (patchSize + halfExtent / 8), 0, 0, level)); slot++; }

        var points = new List<LaserPoint>((samplesPerSide * 4 + 6) * Math.Max(1, patches.Count));
        foreach (var (x0, r, g, b) in patches)
        {
            for (var corner = 0; corner < 4; corner++)
            {
                var (ax, ay) = corner switch
                                   {
                                       0 => (x0, y),
                                       1 => (x0 + patchSize, y),
                                       2 => (x0 + patchSize, y + patchSize),
                                       _ => (x0, y + patchSize),
                                   };
                var (bx, by) = corner switch
                                   {
                                       0 => (x0 + patchSize, y),
                                       1 => (x0 + patchSize, y + patchSize),
                                       2 => (x0, y + patchSize),
                                       _ => (x0, y),
                                   };
                points.Add(LaserPoint.CreateBlanked(ax, ay));
                points.Add(LaserPoint.CreateBlanked(ax, ay));
                for (var i = 0; i < samplesPerSide; i++)
                {
                    var t = i / (float)samplesPerSide;
                    points.Add(new LaserPoint((int)Math.Clamp(MathF.Round(ax + (bx - ax) * t), -MaxExtent, MaxExtent),
                                              (int)Math.Clamp(MathF.Round(ay + (by - ay) * t), -MaxExtent, MaxExtent),
                                              r, g, b));
                }
            }
        }

        return points.ToArray();
    }

    /// <summary>
    /// The colour square for the colour-timing stage, built from the channels THIS projector
    /// actually has (single- and dual-colour lasers exist): the four sides cycle through the
    /// available colours in travel order, and each corner is then a boundary between two colours
    /// the camera can tell apart. Channel codes: R=0, G=1, B=2, W=3 (white only when all three).
    /// </summary>
    public static LaserPoint[] BuildColorSquareFrame(int halfExtent, int samplesPerSide, int intensity,
                                                     bool red, bool green, bool blue)
    {
        halfExtent = Math.Clamp(halfExtent, 2000, MaxExtent);
        samplesPerSide = Math.Clamp(samplesPerSide, 24, 600);
        intensity = Math.Clamp(intensity, 0, 65535);

        var allThree = red && green && blue;
        var sides = new List<int>();
        if (allThree)
        {
            sides.AddRange([0, 1, 2, 3]); // R G B W - white closes the loop
        }
        else
        {
            var available = new List<int>();
            if (red) available.Add(0);
            if (green) available.Add(1);
            if (blue) available.Add(2);
            if (available.Count == 0)
                return [];

            while (sides.Count < 4)
                sides.Add(available[sides.Count % available.Count]);
        }

        var colors = sides.Select(channel => channel switch
        {
            0 => new[] { intensity, 0, 0 },
            1 => new[] { 0, intensity, 0 },
            2 => new[] { 0, 0, intensity },
            _ => new[] { intensity, intensity, intensity },
        }).ToList();

        var half = halfExtent;
        var points = new List<LaserPoint>(samplesPerSide * 4 + 16);
        points.Add(LaserPoint.CreateBlanked(-half, -half));
        points.Add(LaserPoint.CreateBlanked(-half, -half));

        void Side(int x0, int y0, int x1, int y1, int[] color)
        {
            for (var i = 0; i < samplesPerSide; i++)
            {
                var t = i / (float)samplesPerSide;
                points.Add(new LaserPoint((int)Math.Clamp(MathF.Round(x0 + (x1 - x0) * t), -MaxExtent, MaxExtent),
                                          (int)Math.Clamp(MathF.Round(y0 + (y1 - y0) * t), -MaxExtent, MaxExtent),
                                          color[0], color[1], color[2]));
            }
        }

        Side(-half, -half, half, -half, colors[0]);
        Side(half, -half, half, half, colors[1]);
        Side(half, half, -half, half, colors[2]);
        Side(-half, half, -half, -half, colors[3]);
        return points.ToArray();
    }

    /// <summary>The midpoints between adjacent nodes along each field edge: extra fiducials where
    /// galvo bow shows most. Walks all four edges of the row-major grid (row 0 = -max on y,
    /// column n-1 = +max on x). Never duplicates a node.</summary>
    public static Vector2[] BuildEdgeMidpoints(Vector2[] grid, int gridSize)
    {
        gridSize = Math.Clamp(gridSize, 2, 21);
        var n = gridSize;
        var midpoints = new Vector2[4 * (n - 1)];
        var i = 0;

        // Top row (y = +max), left→right
        for (var x = 0; x < n - 1; x++)
            midpoints[i++] = (grid[(n - 1) * n + x] + grid[(n - 1) * n + x + 1]) * 0.5f;
        // Right column (x = +max), top→bottom
        for (var y = 0; y < n - 1; y++)
            midpoints[i++] = (grid[y * n + (n - 1)] + grid[(y + 1) * n + (n - 1)]) * 0.5f;
        // Bottom row (y = -max), left→right
        for (var x = 0; x < n - 1; x++)
            midpoints[i++] = (grid[x] + grid[x + 1]) * 0.5f;
        // Left column (x = -max), bottom→top
        for (var y = 0; y < n - 1; y++)
            midpoints[i++] = (grid[(n - 1 - y) * n] + grid[(n - 2 - y) * n]) * 0.5f;

        return midpoints;
    }
}