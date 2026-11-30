#nullable enable
using System;
using T3.Core.DataTypes;

namespace T3.Core.Output.Libera;

/// <summary>
/// A frame submitted to <see cref="LaserFrameScheduler"/>, plus its playback cursor.
///
/// Ported from libera-laser's <c>Frame</c>
/// (https://github.com/sebleedelisle/libera-laser, MIT License, Copyright (c) 2025 Seb Lee-Delisle).
/// The scheduler owns the point array: submit a copy (use <see cref="From"/>), never a buffer that
/// the render thread may reuse while the scheduler still plays it.
/// </summary>
public sealed class LaserScheduledFrame
{
    /// <summary>Owned point buffer. Only <see cref="Count"/> entries are meaningful.</summary>
    public readonly LaserPoint[] Points;

    public readonly int Count;

    /// <summary>Desired time of the first rendered point, in <see cref="System.Diagnostics.Stopwatch"/>
    /// ticks. 0 means "play as soon as possible".</summary>
    public long Time;

    /// <summary>How many times the frame has started playing (chunks of an oversized frame count
    /// one logical play).</summary>
    public int PlayCount;

    /// <summary>Cursor of the next sample to emit.</summary>
    public int NextPoint;

    /// <summary>When the frame first started playing; enforces the maximum hold time.</summary>
    public long FirstPlayTime;

    public LaserScheduledFrame(LaserPoint[] points, int count, long time = 0)
    {
        ArgumentNullException.ThrowIfNull(points);
        Points = points;
        Count = Math.Clamp(count, 0, points.Length);
        Time = time;
    }

    /// <summary>Copies a frame's points so the caller keeps ownership of its source buffer.</summary>
    public static LaserScheduledFrame From(in LaserFrame frame, long time = 0)
    {
        var copy = new LaserPoint[frame.Count];
        Array.Copy(frame.Points, copy, frame.Count);
        return new LaserScheduledFrame(copy, copy.Length, time);
    }

    public static LaserScheduledFrame From(ReadOnlySpan<LaserPoint> points, long time = 0)
    {
        var copy = points.ToArray();
        return new LaserScheduledFrame(copy, copy.Length, time);
    }

    /// <summary>Rewinds the playback cursor without losing the schedule/hold bookkeeping.</summary>
    internal void Rewind() => NextPoint = 0;
}
