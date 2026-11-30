#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using T3.Core.DataTypes;

namespace T3.Core.Output.Libera;

/// <summary>What a streaming controller needs from the scheduler this cycle.</summary>
public readonly record struct LaserPointFillRequest(int MinimumPointsRequired,
                                                    int MaximumPointsRequired,
                                                    long EstimatedFirstPointRenderTime = 0,
                                                    ulong CurrentPointIndex = 0);

/// <summary>What a frame-ingester controller needs from the scheduler this cycle.</summary>
public readonly record struct LaserFramePullRequest(int MaximumPointsRequired,
                                                    int BlankFramePointCount = 0,
                                                    long EstimatedFirstPointRenderTime = 0,
                                                    ulong CurrentPointIndex = 0,
                                                    bool AdvanceWhenAvailable = false,
                                                    bool RepeatCurrentFrameWhenIdle = true);

/// <summary>
/// Queues submitted frames and hands out points in submission order, looping/holding the last
/// frame when the renderer is late.
///
/// Ported from libera-laser's <c>FrameScheduler</c>
/// (https://github.com/sebleedelisle/libera-laser, MIT License, Copyright (c) 2025 Seb Lee-Delisle).
/// The algorithm, gating rules and transition blanking are unchanged; coordinates are TiXL's
/// signed 16-bit field and time is <see cref="Stopwatch"/> ticks.
///
/// Why this matters for TiXL: it gives every transport the same behaviour - a bounded backlog,
/// a dark cubic-eased transition between two frames instead of a lit seam, chunking of oversized
/// frames instead of dropping them, and an idle deadline that fails closed.
///
/// All methods are thread-safe. <see cref="FillPoints"/> and <see cref="FillFrame"/> append to the
/// caller's list; clear it first.
/// </summary>
public sealed class LaserFrameScheduler
{
    private const float FieldHalfExtent = 32767f;

    /// <summary>A frame-to-frame move shorter than this (normalized field units) needs no ramp.</summary>
    private const float BlankTransitionDistanceThreshold = 0.2f;

    /// <summary>Blank samples per unit of travel at each end of a transition.</summary>
    private const float BlankPointsPerUnitDistance = 20f;

    private const int MinBlankPointsPerEnd = 2;
    private const int MaxTransitionPoints = 4096;

    private readonly List<LaserScheduledFrame> _pendingFrames = new();
    private readonly List<LaserScheduledFrame> _frameQueue = new();
    private readonly List<LaserPoint> _pendingTransitionPoints = new();
    private readonly object _gate = new();
    private readonly Func<long> _clock;

    private int _nominalFramePointCount = 1;

    public LaserFrameScheduler(Func<long>? clock = null)
    {
        _clock = clock ?? Stopwatch.GetTimestamp;
    }

    /// <summary>Times are <see cref="Stopwatch"/> ticks by default; tests can inject a clock.</summary>
    public long Now => _clock();

    public bool EnqueueFrame(LaserScheduledFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Count <= 0)
            return false;

        lock (_gate)
        {
            _nominalFramePointCount = Math.Max(frame.Count, 1);
            _pendingFrames.Add(frame);
            return true;
        }
    }

    /// <summary>Enqueues only if the queue is under budget. Never blocks: a busy scheduler reports
    /// "not ready" so the render thread skips a submission instead of waiting on the send thread.</summary>
    public bool TryEnqueueFrame(LaserScheduledFrame frame, int queuedPointBudget, int minimumQueuedPointsPerFrame = 1)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Count <= 0)
            return false;

        if (!Monitor.TryEnter(_gate))
            return false;

        try
        {
            if (QueuedPointCountUnsafe(minimumQueuedPointsPerFrame) > queuedPointBudget)
                return false;

            _nominalFramePointCount = Math.Max(frame.Count, 1);
            _pendingFrames.Add(frame);
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _pendingFrames.Clear();
            _frameQueue.Clear();
            _pendingTransitionPoints.Clear();
            _nominalFramePointCount = 1;
        }
    }

    public bool IsReadyForNewFrame(int queuedPointBudget, int minimumQueuedPointsPerFrame = 1)
    {
        lock (_gate)
            return QueuedPointCountUnsafe(minimumQueuedPointsPerFrame) <= queuedPointBudget;
    }

    public int QueuedFrameCount
    {
        get
        {
            lock (_gate)
                return _pendingFrames.Count + _frameQueue.Count;
        }
    }

    public int NominalFramePointCount
    {
        get
        {
            lock (_gate)
                return _nominalFramePointCount;
        }
    }

    /// <summary>
    /// Streaming mode: fills <paramref name="output"/> with as many queued points as fit, at least
    /// <see cref="LaserPointFillRequest.MinimumPointsRequired"/>. Emits centre-blanks when there is
    /// nothing to play, so the receiver never holds a lit stale frame.
    /// </summary>
    public void FillPoints(in LaserPointFillRequest request,
                           uint pointRate,
                           TimeSpan maxFrameHoldTime,
                           List<LaserPoint> output,
                           bool verbose = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        var minPoints = Math.Max(0, request.MinimumPointsRequired);
        var maxPoints = request.MaximumPointsRequired;
        if (maxPoints <= 0 || output.Count >= maxPoints)
            return;

        var holdTicks = ToTicks(maxFrameHoldTime);

        lock (_gate)
        {
            DrainPendingFramesUnsafe();

            DrainPendingTransitionUnsafe(output, maxPoints);
            if (output.Count >= maxPoints)
                return;

            var estimatedFirstRenderTime = request.EstimatedFirstPointRenderTime != 0
                                               ? request.EstimatedFirstPointRenderTime
                                               : _clock();

            if (_frameQueue.Count == 0)
            {
                AppendBlankPoints(output, Math.Min(minPoints, maxPoints - output.Count));
                return;
            }

            SkipStaleFramesUnsafe(estimatedFirstRenderTime);

            // The schedule only gates the first play of a frame.
            if (_frameQueue[0].PlayCount == 0 && !FrameIsDueAt(_frameQueue[0], estimatedFirstRenderTime))
            {
                AppendBlankPoints(output, Math.Min(minPoints, maxPoints - output.Count));
                return;
            }

            var rate = pointRate == 0 ? 1u : pointRate;

            while (true)
            {
                var current = _frameQueue[0];
                if (current.PlayCount == 0)
                {
                    current.FirstPlayTime = _clock();
                    current.PlayCount++;
                }

                var available = current.Count - current.NextPoint;
                var spaceLeft = maxPoints - output.Count;
                var toAdd = Math.Min(available, spaceLeft);
                for (var i = 0; i < toAdd; i++)
                    output.Add(current.Points[current.NextPoint + i]);
                current.NextPoint += toAdd;

                if (output.Count >= minPoints && current.NextPoint >= current.Count)
                    return;
                if (output.Count >= maxPoints)
                    return;

                // The transition starts where the frame ends, not where the submission stopped.
                var lastPoint = current.Points[current.Count - 1];

                if (_frameQueue.Count > 1
                    && FrameIsDueAt(_frameQueue[1], RenderTimeForBufferedPoints(estimatedFirstRenderTime, output.Count, rate)))
                {
                    _frameQueue.RemoveAt(0);
                }
                else
                {
                    if (holdTicks > 0 && _clock() - current.FirstPlayTime >= holdTicks)
                    {
                        _frameQueue.RemoveAt(0);
                        var needed = Math.Max(0, minPoints - output.Count);
                        AppendBlankPoints(output, Math.Min(needed, maxPoints - output.Count));
                        return;
                    }

                    current.Rewind();
                    current.PlayCount++;
                }

                if (_frameQueue.Count == 0)
                {
                    AppendBlankPoints(output, Math.Min(minPoints, maxPoints - output.Count));
                    return;
                }

                var next = _frameQueue[0];
                var firstPoint = next.Points[next.NextPoint];
                var distance = Distance(lastPoint, firstPoint);
                if (distance > BlankTransitionDistanceThreshold * FieldHalfExtent)
                {
                    GenerateTransitionPoints(lastPoint, firstPoint);
                    DrainPendingTransitionUnsafe(output, maxPoints);
                    if (output.Count >= maxPoints)
                        return;
                }
            }
        }
    }

    /// <summary>
    /// Frame mode: returns exactly one submission's worth of points, chunking an oversized frame
    /// across calls. Idle output is a full dark frame (never an empty one), and
    /// <see cref="LaserFramePullRequest.RepeatCurrentFrameWhenIdle"/> lets current-pattern
    /// receivers opt out of host-side replay.
    /// </summary>
    /// <param name="outputTime">Presentation time of the returned chunk in scheduler ticks; 0 when
    /// the chunk carries no schedule.</param>
    public void FillFrame(in LaserFramePullRequest request,
                          TimeSpan maxFrameHoldTime,
                          List<LaserPoint> output,
                          out long outputTime)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();
        outputTime = 0;

        var maxPoints = request.MaximumPointsRequired;
        if (maxPoints <= 0)
            return;

        var holdTicks = ToTicks(maxFrameHoldTime);

        lock (_gate)
        {
            DrainPendingFramesUnsafe();

            var estimatedFirstRenderTime = request.EstimatedFirstPointRenderTime != 0
                                               ? request.EstimatedFirstPointRenderTime
                                               : _clock();

            // An idle frame is always dark and full: a receiver that replays its last buffer must
            // get a replacement, never an empty submission it might ignore.
            var blankPoints = request.BlankFramePointCount > 0
                                  ? Math.Min(request.BlankFramePointCount, maxPoints)
                                  : maxPoints;

            if (_pendingTransitionPoints.Count > 0)
            {
                DrainPendingTransitionUnsafe(output, maxPoints);
                if (output.Count >= maxPoints)
                    return;
            }

            if (_frameQueue.Count == 0)
            {
                LoadBlankFrame(output, blankPoints);
                return;
            }

            SkipStaleFramesUnsafe(estimatedFirstRenderTime);

            while (true)
            {
                if (_frameQueue.Count == 0)
                {
                    LoadBlankFrame(output, blankPoints);
                    return;
                }

                var current = _frameQueue[0];

                if (current.PlayCount == 0
                    && current.NextPoint == 0
                    && !request.AdvanceWhenAvailable
                    && !FrameIsDueAt(current, estimatedFirstRenderTime))
                {
                    LoadBlankFrame(output, blankPoints);
                    return;
                }

                if (current.NextPoint >= current.Count)
                {
                    if (_frameQueue.Count > 1
                        && (request.AdvanceWhenAvailable
                            || FrameIsDueAt(_frameQueue[1], estimatedFirstRenderTime)))
                    {
                        var lastPoint = current.Points[current.Count - 1];
                        _frameQueue.RemoveAt(0);

                        var next = _frameQueue[0];
                        var firstPoint = next.Points[next.NextPoint];
                        var distance = Distance(lastPoint, firstPoint);
                        if (distance > BlankTransitionDistanceThreshold * FieldHalfExtent)
                        {
                            GenerateTransitionPoints(lastPoint, firstPoint);
                            DrainPendingTransitionUnsafe(output, maxPoints);
                            if (output.Count >= maxPoints)
                                return;
                        }

                        continue;
                    }

                    if (current.PlayCount > 0
                        && holdTicks > 0
                        && _clock() - current.FirstPlayTime >= holdTicks)
                    {
                        _frameQueue.RemoveAt(0);
                        LoadBlankFrame(output, blankPoints);
                        return;
                    }

                    if (!request.RepeatCurrentFrameWhenIdle)
                        return;

                    current.Rewind();
                    continue;
                }

                if (current.NextPoint == 0)
                {
                    if (current.PlayCount == 0)
                        current.FirstPlayTime = _clock();
                    current.PlayCount++;
                }

                var toCopy = Math.Min(current.Count - current.NextPoint, maxPoints);
                if (output.Count == 0)
                    outputTime = current.Time;

                for (var i = 0; i < toCopy; i++)
                    output.Add(current.Points[current.NextPoint + i]);

                current.NextPoint += toCopy;
                return;
            }
        }
    }

    private int QueuedPointCountUnsafe(int minimumQueuedPointsPerFrame)
    {
        var frameFloor = Math.Max(minimumQueuedPointsPerFrame, 1);
        var queued = 0;

        foreach (var frame in _pendingFrames)
        {
            var remaining = frame.Count - Math.Min(frame.NextPoint, frame.Count);
            if (remaining > 0)
                queued += Math.Max(remaining, frameFloor);
        }

        foreach (var frame in _frameQueue)
        {
            var remaining = frame.Count - Math.Min(frame.NextPoint, frame.Count);
            if (remaining > 0)
                queued += Math.Max(remaining, frameFloor);
        }

        return queued;
    }

    private void DrainPendingFramesUnsafe()
    {
        if (_pendingFrames.Count == 0)
            return;

        _frameQueue.AddRange(_pendingFrames);
        _pendingFrames.Clear();
    }

    private void SkipStaleFramesUnsafe(long estimatedFirstRenderTime)
    {
        // Only frames that never played may be dropped: a frame the audience has seen must finish
        // its turn, otherwise the picture flickers.
        while (_frameQueue.Count > 1
               && _frameQueue[0].PlayCount == 0
               && FrameIsDueAt(_frameQueue[1], estimatedFirstRenderTime))
        {
            _frameQueue.RemoveAt(0);
        }
    }

    private static void AppendBlankPoints(List<LaserPoint> buffer, int count)
    {
        for (var i = 0; i < count; i++)
            buffer.Add(LaserPoint.Zero);
    }

    /// <summary>Resets the submission to a full dark frame (never empty) and clears its schedule.</summary>
    private static void LoadBlankFrame(List<LaserPoint> output, int blankPoints)
    {
        output.Clear();
        AppendBlankPoints(output, blankPoints);
    }

    /// <summary>
    /// A dark, cubic-eased travel from one frame's exit to the next frame's first lit point:
    /// both ends get blank samples so the shutter has time to close and the scanners get bounded
    /// steps instead of one maximal jump.
    /// </summary>
    private void GenerateTransitionPoints(in LaserPoint from, in LaserPoint to)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var distance = MathF.Sqrt((float)dx * dx + (float)dy * dy);
        var normalized = distance / FieldHalfExtent;
        var countPerEnd = Math.Max(MinBlankPointsPerEnd, (int)(normalized * BlankPointsPerUnitDistance));
        var total = Math.Clamp(countPerEnd * 2, 2, MaxTransitionPoints);

        _pendingTransitionPoints.Clear();
        _pendingTransitionPoints.Capacity = Math.Max(_pendingTransitionPoints.Capacity, total);

        for (var i = 0; i < total; i++)
        {
            var t = i / (float)Math.Max(total - 1, 1);
            var eased = CubicEaseInOut(t);
            var x = from.X + (int)MathF.Round(dx * eased);
            var y = from.Y + (int)MathF.Round(dy * eased);
            _pendingTransitionPoints.Add(LaserPoint.CreateBlanked(x, y));
        }
    }

    private void DrainPendingTransitionUnsafe(List<LaserPoint> output, int maxPoints)
    {
        if (_pendingTransitionPoints.Count == 0)
            return;

        var spaceLeft = Math.Max(0, maxPoints - output.Count);
        var toDrain = Math.Min(spaceLeft, _pendingTransitionPoints.Count);
        for (var i = 0; i < toDrain; i++)
            output.Add(_pendingTransitionPoints[i]);

        if (toDrain > 0)
            _pendingTransitionPoints.RemoveRange(0, toDrain);
    }

    private static bool FrameIsDueAt(LaserScheduledFrame frame, long estimatedFirstRenderTime)
        => frame.Time == 0 || frame.Time <= estimatedFirstRenderTime;

    private static float Distance(in LaserPoint a, in LaserPoint b)
    {
        var dx = (float)(b.X - a.X);
        var dy = (float)(b.Y - a.Y);
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static long RenderTimeForBufferedPoints(long estimatedFirstRenderTime, int bufferedPointCount, uint pointRate)
        => estimatedFirstRenderTime + ToTicks(bufferedPointCount, pointRate);

    private static long ToTicks(int pointCount, uint pointRate)
    {
        if (pointCount <= 0 || pointRate == 0)
            return 0;

        return (long)Math.Round(pointCount * (double)Stopwatch.Frequency / pointRate);
    }

    private static long ToTicks(TimeSpan duration)
        => duration <= TimeSpan.Zero ? 0 : (long)Math.Round(duration.TotalSeconds * Stopwatch.Frequency);

    private static float CubicEaseInOut(float t)
    {
        var clamped = Math.Clamp(t, 0f, 1f);
        if (clamped < 0.5f)
            return 4f * clamped * clamped * clamped;

        var inv = -2f * clamped + 2f;
        return 1f - inv * inv * inv / 2f;
    }
}
