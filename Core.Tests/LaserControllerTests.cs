#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using T3.Core.DataTypes;
using T3.Core.Output;
using T3.Core.Output.Libera;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The controller layer that the transport adapters will derive from: lifecycle, status, the
/// streaming/frame-mode content source, and the registry.
/// </summary>
public class LaserControllerTests
{
    private sealed class FakeController : LaserControllerBase
    {
        public FakeController(string id = "fake", int pointRate = 30000, int defaultFramePointCount = 8, Func<long>? clock = null)
            : base(id, "Fake laser",
                   new LaserControllerCapabilities(SupportsStreaming: true,
                                                    SupportsFrameMode: true,
                                                    MaxPointsPerSubmission: 4096,
                                                    DefaultPointRate: pointRate),
                   pointRate,
                   defaultFramePointCount,
                   TimeSpan.FromMilliseconds(100),
                   clock)
        {
        }

        public bool Connected { get; private set; }
        public bool Armed { get; private set; }
        public int StopCount { get; private set; }
        public bool Disposed { get; private set; }
        public Exception? ConnectFailure { get; set; }

        protected override Task ConnectCoreAsync(CancellationToken token)
        {
            if (ConnectFailure != null)
                throw ConnectFailure;

            Connected = true;
            return Task.CompletedTask;
        }

        protected override void OnArm() => Armed = true;

        protected override void OnStop()
        {
            StopCount++;
            Armed = false;
        }

        protected override void DisposeCore() => Disposed = true;
    }

    private static LaserPoint Lit(int x, int y) => new(x, y, 0, 65535, 0, 65535);

    private static LaserFrame Frame(int count, int step = 10)
    {
        var points = new LaserPoint[count];
        for (var i = 0; i < count; i++)
            points[i] = Lit(i * step, 0);

        return new LaserFrame(points, count);
    }

    [Fact]
    public async Task ConnectAsync_ReportsReadyAndArmStopsCleanly()
    {
        using var controller = new FakeController();
        var states = new List<LaserControllerState>();
        controller.StatusChanged += s => states.Add(s.State);

        await controller.ConnectAsync(CancellationToken.None);
        controller.Arm();

        Assert.True(controller.Connected);
        Assert.True(controller.Armed);
        Assert.Equal(LaserControllerState.Ready, controller.Status.State);
        Assert.Contains(LaserControllerState.Connecting, states);
        Assert.Equal("Armed", controller.Status.Message);
    }

    [Fact]
    public async Task ConnectAsync_FailureSurfacesAsFaulted()
    {
        using var controller = new FakeController { ConnectFailure = new InvalidOperationException("no device") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ConnectAsync(CancellationToken.None));

        Assert.Equal(LaserControllerState.Faulted, controller.Status.State);
        Assert.Contains("no device", controller.Status.Message);
    }

    [Fact]
    public async Task SubmitFrame_StreamsTheQueuedPoints()
    {
        using var controller = new FakeController();
        await controller.ConnectAsync(CancellationToken.None);
        Assert.True(controller.SubmitFrame(Frame(4)));

        var output = new List<LaserPoint>();
        var written = controller.RequestPoints(new LaserPointFillRequest(4, 16), output);

        Assert.Equal(4, written);
        Assert.Equal(4, output.Count);
        Assert.Equal(0, output[0].X);
        Assert.Equal(30, output[3].X);
        Assert.Equal(LaserControllerState.Streaming, controller.Status.State);
    }

    [Fact]
    public async Task RequestPoints_WithoutContentBlanksTheMinimum()
    {
        using var controller = new FakeController();
        await controller.ConnectAsync(CancellationToken.None);

        var output = new List<LaserPoint>();
        controller.RequestPoints(new LaserPointFillRequest(8, 32), output);

        Assert.Equal(8, output.Count);
        Assert.All(output, p => Assert.Equal(0, p.I));
    }

    [Fact]
    public async Task RequestFrame_UsesTheDefaultBlankSizeWhenNoneIsAskedFor()
    {
        using var controller = new FakeController(defaultFramePointCount: 8);
        await controller.ConnectAsync(CancellationToken.None);

        var output = new List<LaserPoint>();
        var written = controller.RequestFrame(new LaserFramePullRequest(32), output, out var time);

        Assert.Equal(8, written);
        Assert.Equal(8, output.Count);
        Assert.Equal(0, time);
        Assert.All(output, p => Assert.Equal(0, p.I));
    }

    [Fact]
    public async Task RequestFrame_ChunksOversizedContent()
    {
        using var controller = new FakeController();
        await controller.ConnectAsync(CancellationToken.None);
        controller.SubmitFrame(Frame(20, step: 1));

        var output = new List<LaserPoint>();
        var request = new LaserFramePullRequest(8, BlankFramePointCount: 8, AdvanceWhenAvailable: true);

        controller.RequestFrame(request, output, out _);
        Assert.Equal(8, output.Count);
        Assert.Equal(0, output[0].X);

        controller.RequestFrame(request, output, out _);
        Assert.Equal(8, output[0].X);

        controller.RequestFrame(request, output, out _);
        Assert.Equal(4, output.Count);
        Assert.Equal(16, output[0].X);
    }

    [Fact]
    public async Task Stop_DropsQueuedContentAndDisposeIsIdempotent()
    {
        var controller = new FakeController();
        await controller.ConnectAsync(CancellationToken.None);
        controller.SubmitFrame(Frame(4));
        Assert.Equal(1, controller.QueuedFrameCount);

        controller.Stop();
        Assert.Equal(0, controller.QueuedFrameCount);
        Assert.Equal(1, controller.StopCount);

        controller.Dispose();
        controller.Dispose();
        Assert.True(controller.Disposed);
        Assert.Throws<ObjectDisposedException>(() => controller.SubmitFrame(Frame(4)));
    }

    [Fact]
    public void Manager_RegistersRejectsDuplicatesAndDisposesAll()
    {
        using var manager = new LaserControllerManager();
        using var first = new FakeController();
        using var duplicate = new FakeController();
        using var other = new FakeController("other");

        Assert.True(manager.TryAdd(first));
        Assert.False(manager.TryAdd(duplicate));
        Assert.True(manager.TryAdd(other));

        Assert.Equal(2, manager.Snapshot().Count);
        Assert.True(manager.TryGet("fake", out var found));
        Assert.Same(first, found);

        Assert.True(manager.Remove("fake"));
        Assert.False(manager.TryGet("fake", out _));

        manager.DisposeAll();
        Assert.Empty(manager.Snapshot());
    }
}
