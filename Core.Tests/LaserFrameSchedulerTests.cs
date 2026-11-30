#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using T3.Core.DataTypes;
using T3.Core.Output.Libera;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The ported libera frame scheduler: queue gating, looping, oversized-frame chunking, idle
/// blanking and the dark frame-to-frame transition. The clock is injected so every expectation
/// is deterministic.
/// </summary>
public class LaserFrameSchedulerTests
{
    private static LaserPoint Lit(int x, int y) => new(x, y, 0, 65535, 0, 65535);

    private static long Ticks(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000.0);

    private static LaserScheduledFrame MakeFrame(int count, int step = 100, int startX = 0, long time = 0)
    {
        var points = new LaserPoint[count];
        for (var i = 0; i < count; i++)
            points[i] = Lit(startX + i * step, 0);

        return new LaserScheduledFrame(points, count, time);
    }

    [Fact]
    public void FillPoints_EmptyQueue_EmitsCentreBlanks()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        var output = new List<LaserPoint>();

        scheduler.FillPoints(new LaserPointFillRequest(64, 128), 30000, TimeSpan.FromMilliseconds(100), output);

        Assert.Equal(64, output.Count);
        Assert.All(output, p =>
        {
            Assert.Equal(0, p.X);
            Assert.Equal(0, p.Y);
            Assert.Equal(0, p.I);
            Assert.Equal(0, p.R + p.G + p.B);
        });
    }

    [Fact]
    public void FillPoints_PlaysAndLoopsTheFrame()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        var frame = MakeFrame(10);
        Assert.True(scheduler.EnqueueFrame(frame));

        var output = new List<LaserPoint>();
        scheduler.FillPoints(new LaserPointFillRequest(20, 64), 30000, TimeSpan.Zero, output);

        // 10 frame points, then a second loop pass until the minimum is met.
        Assert.Equal(20, output.Count);
        Assert.Equal(frame.Points[0].X, output[10].X);
        Assert.Equal(65535, output[10].I);
    }

    [Fact]
    public void FillPoints_SkipsAStaleNeverPlayedFrame()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        var stale = MakeFrame(4, startX: 100);
        var fresh = MakeFrame(4, startX: 9000);
        scheduler.EnqueueFrame(stale);
        scheduler.EnqueueFrame(fresh);

        var output = new List<LaserPoint>();
        scheduler.FillPoints(new LaserPointFillRequest(4, 64, EstimatedFirstPointRenderTime: 1000),
                             30000, TimeSpan.Zero, output);

        Assert.Equal(fresh.Points[0].X, output[0].X);
        Assert.Equal(1, scheduler.QueuedFrameCount);
    }

    [Fact]
    public void FillPoints_NotDueFrame_BlanksInsteadOfShowingItEarly()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        scheduler.EnqueueFrame(MakeFrame(4, time: Ticks(500)));

        var output = new List<LaserPoint>();
        scheduler.FillPoints(new LaserPointFillRequest(16, 64, EstimatedFirstPointRenderTime: 1000),
                             30000, TimeSpan.Zero, output);

        Assert.Equal(16, output.Count);
        Assert.All(output, p => Assert.Equal(0, p.I));
    }

    [Fact]
    public void FillPoints_InsertsADarkTransitionBetweenDistantFrames()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        var right = MakeFrame(3, step: 0, startX: 30000);
        // Due only after the first frame has had its few points of render time, so it is not
        // skipped as stale and the seam between the two frames is exercised.
        var left = MakeFrame(3, step: 0, startX: -30000, time: 1001);
        scheduler.EnqueueFrame(right);
        scheduler.EnqueueFrame(left);

        var output = new List<LaserPoint>();
        scheduler.FillPoints(new LaserPointFillRequest(10, 400), 30000, TimeSpan.Zero, output);

        Assert.True(output.Count > 6, $"expected a transition ramp, got {output.Count} points");
        // The frames themselves are lit; the crossed span must be dark on the way.
        Assert.Contains(output, p => p.I == 0 && p.X is < 29000 and > -29000);
        Assert.Equal(left.Points[^1].X, output[^1].X);
        Assert.Equal(65535, output[^1].I);
    }

    [Fact]
    public void FillFrame_ChunksAnOversizedFrameAcrossSubmissions()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        scheduler.EnqueueFrame(MakeFrame(100, step: 1));

        var output = new List<LaserPoint>();
        var request = new LaserFramePullRequest(30, BlankFramePointCount: 30, AdvanceWhenAvailable: true);

        var counts = new List<int>();
        var firstX = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            scheduler.FillFrame(request, TimeSpan.Zero, output, out _);
            counts.Add(output.Count);
            firstX.Add(output[0].X);
        }

        Assert.Equal(new[] { 30, 30, 30, 10 }, counts);
        Assert.Equal(new[] { 0, 30, 60, 90 }, firstX);
    }

    [Fact]
    public void FillFrame_RepeatsTheLastFrameWhenIdle()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        scheduler.EnqueueFrame(MakeFrame(10));
        var output = new List<LaserPoint>();
        var request = new LaserFramePullRequest(10, BlankFramePointCount: 10, AdvanceWhenAvailable: true);

        scheduler.FillFrame(request, TimeSpan.Zero, output, out _);
        Assert.Equal(10, output.Count);

        scheduler.FillFrame(request, TimeSpan.Zero, output, out _);
        Assert.Equal(10, output.Count);
        Assert.Equal(0, output[0].X);
    }

    [Fact]
    public void FillFrame_StopsWhenRepeatIsDisabled()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        scheduler.EnqueueFrame(MakeFrame(8));
        var output = new List<LaserPoint>();
        var request = new LaserFramePullRequest(8, BlankFramePointCount: 8,
                                                AdvanceWhenAvailable: true,
                                                RepeatCurrentFrameWhenIdle: false);

        scheduler.FillFrame(request, TimeSpan.Zero, output, out _);
        Assert.Equal(8, output.Count);

        scheduler.FillFrame(request, TimeSpan.Zero, output, out _);
        Assert.Empty(output);
    }

    [Fact]
    public void FillFrame_BlanksAfterTheMaximumHoldTime()
    {
        var now = 0L;
        var scheduler = new LaserFrameScheduler(() => now);
        scheduler.EnqueueFrame(MakeFrame(8));
        var output = new List<LaserPoint>();
        var request = new LaserFramePullRequest(8, BlankFramePointCount: 8, AdvanceWhenAvailable: true);
        var hold = TimeSpan.FromMilliseconds(50);

        scheduler.FillFrame(request, hold, output, out _);
        Assert.Equal(65535, output[0].I);

        now = Ticks(120);
        scheduler.FillFrame(request, hold, output, out _);

        Assert.Equal(8, output.Count);
        Assert.All(output, p => Assert.Equal(0, p.I));
    }

    [Fact]
    public void TryEnqueueFrame_RespectsTheQueuedPointBudget()
    {
        var scheduler = new LaserFrameScheduler(() => 1000);
        Assert.True(scheduler.EnqueueFrame(MakeFrame(100)));

        Assert.False(scheduler.TryEnqueueFrame(MakeFrame(20), queuedPointBudget: 50));
        Assert.True(scheduler.TryEnqueueFrame(MakeFrame(20), queuedPointBudget: 500));
    }

    [Fact]
    public void BufferEstimator_ProjectsPlaybackConsumption()
    {
        var snapshot = 1000L;
        var now = snapshot + Ticks(10);

        var estimate = LaserBufferEstimator.EstimateFromSnapshot(1000, snapshot, 30000, now);

        Assert.True(estimate.Projected);
        Assert.Equal(700, estimate.BufferFullness);

        Assert.False(LaserBufferEstimator.EstimateFromSnapshot(1000, snapshot, 0, now).Projected);
        Assert.False(LaserBufferEstimator.EstimateFromSnapshot(1000, 0, 30000, now).Projected);
    }

    [Fact]
    public void BufferEstimator_SizesTheBufferWindow()
    {
        Assert.Equal(150, LaserBufferEstimator.MinimumBufferPoints(30000, TimeSpan.FromMilliseconds(5), 32));
        Assert.Equal(600, LaserBufferEstimator.TargetBufferPoints(30000, 1000, TimeSpan.FromMilliseconds(20), 150, 100));
        // A capacity that cannot hold the headroom collapses to the floor.
        Assert.Equal(150, LaserBufferEstimator.TargetBufferPoints(30000, 200, TimeSpan.FromMilliseconds(20), 150, 100));
        Assert.Equal(2, LaserBufferEstimator.ClampSleepMillis(1, 2, 5));
        Assert.Equal(5, LaserBufferEstimator.ClampSleepMillis(9, 5, 2));
    }
}
