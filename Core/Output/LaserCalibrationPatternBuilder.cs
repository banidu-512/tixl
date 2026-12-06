#nullable enable
using System;
using System.Collections.Generic;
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
        var points = new List<LaserPoint>(dwell + 2);
        points.Add(LaserPoint.CreateBlanked(x, y));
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
        var points = new List<LaserPoint>(gridSize * (dwell + 2));
        for (var x = 0; x < gridSize; x++)
        {
            var gx = (int)Math.Clamp(MathF.Round(grid[row * gridSize + x].X), -MaxExtent, MaxExtent);
            var gy = (int)Math.Clamp(MathF.Round(grid[row * gridSize + x].Y), -MaxExtent, MaxExtent);
            points.Add(LaserPoint.CreateBlanked(gx, gy));
            points.Add(LaserPoint.CreateBlanked(gx, gy));
            for (var i = 0; i < dwell; i++)
                points.Add(new LaserPoint(gx, gy, intensity, intensity, intensity));
        }

        return points.ToArray();
    }

    /// <summary>The whole grid at once - the round-trip verification step after the fit, and the
    /// idle preview. Same blank-approach + dwell shape as the row step.</summary>
    public static LaserPoint[] BuildGridFrame(Vector2[] grid, int gridSize, int dwell, int intensity)
    {
        dwell = Math.Clamp(dwell, 1, MaxDwell);
        intensity = Math.Clamp(intensity, 0, 65535);
        var points = new List<LaserPoint>(gridSize * gridSize * (dwell + 2));
        for (var i = 0; i < gridSize * gridSize; i++)
        {
            var gx = (int)Math.Clamp(MathF.Round(grid[i].X), -MaxExtent, MaxExtent);
            var gy = (int)Math.Clamp(MathF.Round(grid[i].Y), -MaxExtent, MaxExtent);
            points.Add(LaserPoint.CreateBlanked(gx, gy));
            points.Add(LaserPoint.CreateBlanked(gx, gy));
            for (var d = 0; d < dwell; d++)
                points.Add(new LaserPoint(gx, gy, intensity, intensity, intensity));
        }

        return points.ToArray();
    }
}