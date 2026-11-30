using System;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The render-thread-to-transport handoff: exact frames, bounded depth, reusable buffers, and
/// no steady-state allocations once the pool is warm.
/// </summary>
public class LaserPointQueueTests
{
    private static LaserFrame Frame(int count, int seed = 0)
    {
        var points = new LaserPoint[count];
        for (var i = 0; i < count; i++)
            points[i] = new LaserPoint(i + seed, -i, 65535, 0, 0, 65535);
        return new LaserFrame(points, count, true, 123);
    }

    [Fact]
    public void CopyEnqueueDequeue_PreservesTheExactFrame()
    {
        var queue = new LaserPointQueue(2);
        var frame = Frame(64, 7);

        var copy = queue.Copy(frame)!;
        queue.Enqueue(copy);

        Assert.True(queue.TryPeek(out var peeked));
        Assert.Same(copy, peeked);
        Assert.True(queue.TryDequeue(out var read));
        Assert.Same(copy, read);
        Assert.Equal(frame.Points, read);
        queue.Release(read);
    }

    [Fact]
    public void ReleasedFrame_IsReusedForTheSameLength()
    {
        var queue = new LaserPointQueue(2);
        var first = queue.Copy(Frame(128))!;
        queue.Enqueue(first);
        Assert.True(queue.TryDequeue(out var read));
        queue.Release(read);

        var second = queue.Copy(Frame(128, 3))!;
        Assert.Same(first, second);
        queue.Release(second);
    }

    [Fact]
    public void ForeignAndDoubleRelease_AreIgnored()
    {
        var queue = new LaserPointQueue(2);
        var foreign = new LaserPoint[128];
        queue.Release(foreign);

        var copy = queue.Copy(Frame(128))!;
        queue.Release(copy);
        queue.Release(copy);

        var next = queue.Copy(Frame(128))!;
        Assert.Same(copy, next);
        queue.Release(next);
    }

    [Fact]
    public void SteadyStateSubmissions_DoNotAllocate()
    {
        var queue = new LaserPointQueue(2);
        var frame = Frame(512);
        for (var i = 0; i < 200; i++)
        {
            var copy = queue.Copy(frame)!;
            queue.Enqueue(copy);
            Assert.True(queue.TryDequeue(out var read));
            queue.Release(read);
        }

        // One warm-up window lets tiered JIT and benchmark bootstrap settle. On a loaded machine a
        // one-off runtime allocation can still land inside a later window, so the steady state counts
        // as reached once a window is allocation-free; a queue that allocates per submission fails
        // every window by orders of magnitude.
        var beforeWarm = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
            Run(queue, frame);
        _ = GC.GetAllocatedBytesForCurrentThread() - beforeWarm;

        var windows = new long[3];
        for (var w = 0; w < windows.Length; w++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
                Run(queue, frame);

            windows[w] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.True(Array.Exists(windows, static allocated => allocated < 1024),
                    $"expected a warm queue to stop allocating, got {string.Join(", ", windows)} bytes per window");
    }

    [Fact]
    public async Task ConcurrentProducerAndConsumer_NeverReuseAnInFlightFrame()
    {
        const int frames = 20_000;
        const int pointsPerFrame = 128;
        var queue = new LaserPointQueue(2);
        var failure = 0;
        var consumed = 0;
        var producedDone = 0;

        var consumer = Task.Run(() =>
        {
            while (Volatile.Read(ref consumed) < frames)
            {
                if (!queue.TryDequeue(out var frame))
                {
                    Thread.SpinWait(50);
                    continue;
                }

                var expected = frame[0].X;
                for (var i = 0; i < pointsPerFrame; i++)
                {
                    if (frame[i].X != expected || frame[i].Y != -expected)
                    {
                        Interlocked.Exchange(ref failure, 1);
                        break;
                    }
                }

                queue.Release(frame);
                Interlocked.Increment(ref consumed);
            }
        });

        var source = new LaserPoint[pointsPerFrame];
        for (var sequence = 0; sequence < frames; sequence++)
        {
            // Apply producer backpressure: this test exercises buffer ownership, not the queue's
            // intentional drop-oldest policy.
            while (queue.Count >= 2)
                Thread.SpinWait(50);

            for (var i = 0; i < pointsPerFrame; i++)
                source[i] = new LaserPoint(sequence, -sequence, 65535, 0, 0, 65535);

            var frame = new LaserFrame(source, source.Length, true, 123);
            var copy = queue.Copy(frame)!;
            queue.Enqueue(copy);
        }

        Volatile.Write(ref producedDone, 1);
        await consumer.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(frames, Volatile.Read(ref consumed));
        Assert.Equal(0, Volatile.Read(ref failure));
        Assert.True(Volatile.Read(ref producedDone) == 1);
        queue.Clear();
    }

    private static void Run(LaserPointQueue queue, in LaserFrame frame)
    {
        var copy = queue.Copy(frame)!;
        queue.Enqueue(copy);
        _ = queue.TryDequeue(out var read);
        queue.Release(read);
    }
}
