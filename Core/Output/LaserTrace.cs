#nullable enable
using System;
using System.Threading;

namespace T3.Core.Output;

/// <summary>
/// One-shot, opt-in trace of the laser send path: a bounded burst of log lines around the
/// frame/chunk seam, for diagnosing why the wall differs from the frame (a gap at a seam, a
/// dropped chunk, a buffer underrun). Off unless <see cref="Start"/> is called, and it stops by
/// itself after the requested window or line budget - it must never flood a show.
///
/// A target point can be given: each line then also reports how many lit samples near it left
/// for the DAC and the longest run of identical samples there - the direct proof that a corner
/// dwell is present in the outgoing data.
/// </summary>
public static class LaserTrace
{
    private static long _untilTimestamp;
    private static int _remainingLines;
    private static int _hasTarget;
    private static int _targetX;
    private static int _targetY;
    private static int _targetRadiusSquared;

    public static void Start(double seconds, int maxLines, int targetX = 0, int targetY = 0, int targetRadius = 0)
    {
        var window = (long)(Math.Clamp(seconds, 0.1, 10.0) * 1000);
        Interlocked.Exchange(ref _untilTimestamp, Environment.TickCount64 + window);
        Interlocked.Exchange(ref _remainingLines, Math.Clamp(maxLines, 1, 2000));
        Volatile.Write(ref _targetX, targetX);
        Volatile.Write(ref _targetY, targetY);
        var radius = Math.Max(0, targetRadius);
        Volatile.Write(ref _targetRadiusSquared, radius * radius);
        Volatile.Write(ref _hasTarget, radius > 0 ? 1 : 0);
    }

    public static bool Active
    {
        get
        {
            if (Volatile.Read(ref _remainingLines) <= 0)
                return false;

            return Environment.TickCount64 < Interlocked.Read(ref _untilTimestamp);
        }
    }

    /// <summary>Consumes one line from the budget; false when the trace has finished.</summary>
    public static bool TakeLine()
    {
        if (!Active)
            return false;

        return Interlocked.Decrement(ref _remainingLines) >= 0;
    }

    public static bool TryGetTarget(out int x, out int y, out int radiusSquared)
    {
        x = Volatile.Read(ref _targetX);
        y = Volatile.Read(ref _targetY);
        radiusSquared = Volatile.Read(ref _targetRadiusSquared);
        return Volatile.Read(ref _hasTarget) != 0;
    }
}
