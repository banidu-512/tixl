#nullable enable
using System;
using System.Diagnostics;

namespace T3.Core.Output.Libera;

/// <summary>
/// Estimates how full a controller's point buffer is between status snapshots, and how much
/// buffer a frame-rate target needs.
///
/// Ported from libera-laser's <c>BufferEstimator</c>
/// (https://github.com/sebleedelisle/libera-laser, MIT License, Copyright (c) 2025 Seb Lee-Delisle).
/// The maths is unchanged; the clock is <see cref="Stopwatch"/> ticks so it matches the rest of
/// TiXL's transport timers instead of <c>steady_clock</c>.
/// </summary>
public static class LaserBufferEstimator
{
    /// <summary>A snapshot fullness projected forward to "now", or the raw snapshot when the
    /// projection is impossible (no rate, no snapshot, non-positive elapsed).</summary>
    public readonly record struct Estimate(int BufferFullness, bool Projected);

    /// <summary>
    /// Projects a buffer fullness reading forward: the controller consumes <paramref name="pointRate"/>
    /// points per second, so a snapshot from <paramref name="snapshotTimestamp"/> is older by that
    /// much playback. Returns the raw fullness when it cannot project.
    /// </summary>
    public static Estimate EstimateFromSnapshot(int snapshotBufferFullness,
                                                long snapshotTimestamp,
                                                uint pointRate,
                                                long now = 0)
    {
        if (pointRate == 0 || snapshotTimestamp == 0)
            return new Estimate(snapshotBufferFullness, false);

        if (now == 0)
            now = Stopwatch.GetTimestamp();

        var elapsed = now - snapshotTimestamp;
        if (elapsed <= 0)
            return new Estimate(snapshotBufferFullness, false);

        var elapsedSeconds = elapsed / (double)Stopwatch.Frequency;
        var consumed = pointRate * elapsedSeconds;
        var estimated = (int)Math.Round(snapshotBufferFullness - consumed, MidpointRounding.AwayFromZero);
        return new Estimate(Math.Max(0, estimated), true);
    }

    /// <summary>Buffer points needed to cover <paramref name="minimumBufferTime"/> of playback,
    /// never below <paramref name="minimumBufferFloor"/>.</summary>
    public static int MinimumBufferPoints(uint pointRate, TimeSpan minimumBufferTime, int minimumBufferFloor)
    {
        var fromTime = pointRate * minimumBufferTime.TotalSeconds;
        return Math.Max((int)Math.Round(fromTime, MidpointRounding.AwayFromZero), minimumBufferFloor);
    }

    /// <summary>The fill level to aim for: enough for <paramref name="targetLatency"/>, clamped
    /// between the minimum floor and the capacity minus the safety headroom.</summary>
    public static int TargetBufferPoints(uint pointRate,
                                         int bufferCapacity,
                                         TimeSpan targetLatency,
                                         int minimumBufferFloor,
                                         int safetyHeadroomPoints)
    {
        if (bufferCapacity <= 0)
            return 0;

        var minimumTarget = Math.Clamp(minimumBufferFloor, 0, bufferCapacity);
        if (pointRate == 0)
            return minimumTarget;

        var requested = (int)Math.Round(pointRate * Math.Max(0, targetLatency.TotalSeconds),
                                        MidpointRounding.AwayFromZero);
        var maxSafetyHeadroom = Math.Max(0, bufferCapacity - minimumTarget);
        var safetyHeadroom = Math.Clamp(safetyHeadroomPoints, 0, maxSafetyHeadroom);
        var maximumTarget = Math.Max(minimumTarget, bufferCapacity - safetyHeadroom);
        return Math.Clamp(requested, minimumTarget, maximumTarget);
    }

    /// <summary>A sleep budget clamped between two sane bounds, with the bounds order-tolerant.</summary>
    public static int ClampSleepMillis(int millis, int minimumSleepMillis, int maximumSleepMillis)
    {
        if (maximumSleepMillis < minimumSleepMillis)
            (minimumSleepMillis, maximumSleepMillis) = (maximumSleepMillis, minimumSleepMillis);

        return Math.Clamp(millis, minimumSleepMillis, maximumSleepMillis);
    }
}
