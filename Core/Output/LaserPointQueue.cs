#nullable enable
using System;
using System.Collections.Generic;
using T3.Core.DataTypes;

namespace T3.Core.Output;

/// <summary>
/// Bounded, thread-safe handoff between the render thread's reusable pipeline buffers and a
/// transport's send thread. Queued frames are exact-size copies that remain immutable until the
/// consumer releases them; released arrays are reused for later frames of the same length.
/// </summary>
internal sealed class LaserPointQueue
{
    private readonly Queue<LaserPoint[]> _queue = new();
    private readonly object _queueLock = new();
    private readonly int _maxQueuedFrames;
    private readonly object _poolLock = new();
    private readonly Dictionary<int, Stack<LaserPoint[]>> _freeByLength = new();
    private readonly HashSet<LaserPoint[]> _inUse = new(ReferenceEqualityComparer.Instance);
    private int _freeCount;

    public LaserPointQueue(int maxQueuedFrames)
    {
        _maxQueuedFrames = Math.Max(1, maxQueuedFrames);
    }

    public int Count
    {
        get
        {
            lock (_queueLock)
                return _queue.Count;
        }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_queueLock)
                return _queue.Count == 0;
        }
    }

    /// <summary>Copies the exact submitted frame into a pooled buffer and enqueues it. Older
    /// pending frames beyond the queue bound are released.</summary>
    public LaserPoint[]? Copy(in LaserFrame frame)
    {
        var count = frame.Count;
        if (count <= 0 || frame.Points == null)
            return null;

        count = Math.Min(count, frame.Points.Length);
        if (count <= 0)
            return null;

        var copy = Rent(count);
        Array.Copy(frame.Points, copy, count);
        return copy;
    }

    public void Enqueue(LaserPoint[] frame)
    {
        lock (_queueLock)
        {
            while (_queue.Count >= _maxQueuedFrames)
                Release(_queue.Dequeue());

            _queue.Enqueue(frame);
        }
    }

    public bool TryDequeue(out LaserPoint[] frame)
    {
        lock (_queueLock)
        {
            if (_queue.Count > 0)
            {
                frame = _queue.Dequeue();
                return true;
            }
        }

        frame = null!;
        return false;
    }

    public bool TryPeek(out LaserPoint[] frame)
    {
        lock (_queueLock)
        {
            if (_queue.Count > 0)
            {
                frame = _queue.Peek();
                return true;
            }
        }

        frame = null!;
        return false;
    }

    public void Clear()
    {
        lock (_queueLock)
        {
            while (_queue.Count > 0)
                Release(_queue.Dequeue());
        }
    }

    /// <summary>Returns a consumer-owned frame to the pool. Foreign arrays (the static dark
    /// frame, a transport scratch buffer) are ignored; releasing twice is harmless.</summary>
    public void Release(LaserPoint[]? frame)
    {
        if (frame == null)
            return;

        lock (_poolLock)
        {
            if (!_inUse.Remove(frame))
                return;

            // A handful of exact-size frames cover the queue plus the transport's retained and
            // in-flight frames. Beyond that, drop rather than keep a pathological show's peak.
            if (_freeCount >= 16)
                return;

            var length = frame.Length;
            if (!_freeByLength.TryGetValue(length, out var stack))
            {
                stack = new Stack<LaserPoint[]>();
                _freeByLength[length] = stack;
            }

            stack.Push(frame);
            _freeCount++;
        }
    }

    private LaserPoint[] Rent(int count)
    {
        lock (_poolLock)
        {
            if (_freeByLength.TryGetValue(count, out var stack) && stack.Count > 0)
            {
                var pooled = stack.Pop();
                _freeCount--;
                _inUse.Add(pooled);
                return pooled;
            }

            var created = GC.AllocateUninitializedArray<LaserPoint>(count);
            _inUse.Add(created);
            return created;
        }
    }
}
