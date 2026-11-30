#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using T3.Core.DataTypes;

namespace T3.Core.Output.Libera;

/// <summary>
/// Content-source half of a libera controller: owns the frame queue and hands points to a
/// transport-specific send loop. Derive and implement the three lifecycle hooks plus the send
/// loop; everything about ordering, gating, looping, chunking and seam blanking stays here.
///
/// Ported/adapted from libera's <c>LaserController</c>
/// (https://github.com/sebleedelisle/libera-laser, MIT License, Copyright (c) 2025 Seb Lee-Delisle).
/// </summary>
public abstract class LaserControllerBase : ILaserController
{
    private readonly LaserFrameScheduler _scheduler;
    private readonly int _defaultFramePointCount;
    private volatile LaserControllerStatus _status;
    private int _pointRate;
    private int _disposed;

    protected LaserControllerBase(string id,
                                  string name,
                                  LaserControllerCapabilities capabilities,
                                  int pointRate,
                                  int defaultFramePointCount = 512,
                                  TimeSpan? maxFrameHoldTime = null,
                                  Func<long>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("A controller needs a stable id.", nameof(id));

        Id = id;
        Name = name;
        Capabilities = capabilities;
        _pointRate = Math.Max(1, pointRate);
        _defaultFramePointCount = Math.Max(1, defaultFramePointCount);
        MaxFrameHoldTime = maxFrameHoldTime ?? TimeSpan.FromMilliseconds(100);
        _scheduler = new LaserFrameScheduler(clock);
        _status = new LaserControllerStatus(LaserControllerState.Disconnected, "Disconnected", _pointRate);
    }

    public string Id { get; }
    public string Name { get; }
    public LaserControllerCapabilities Capabilities { get; }

    public LaserControllerStatus Status => _status;

    public int PointRate => _pointRate;

    public event Action<LaserControllerStatus>? StatusChanged;

    /// <summary>How long a frame keeps looping before the output fails closed to dark.</summary>
    public TimeSpan MaxFrameHoldTime { get; set; }

    /// <summary>Point count used when a frame-mode transport does not ask for a specific idle size.</summary>
    public int DefaultFramePointCount => _defaultFramePointCount;

    public int QueuedFrameCount => _scheduler.QueuedFrameCount;

    public int NominalFramePointCount => _scheduler.NominalFramePointCount;

    public bool IsReadyForNewFrame(int queuedPointBudget, int minimumQueuedPointsPerFrame = 1)
        => _scheduler.IsReadyForNewFrame(queuedPointBudget, minimumQueuedPointsPerFrame);

    public void SetPointRate(int pointRate)
    {
        _pointRate = Math.Max(1, pointRate);
        PublishStatus(new LaserControllerStatus(_status.State, _status.Message, _pointRate,
                                                _status.BufferFullness, _status.BufferCapacity, _status.LastError));
    }

    public bool SubmitFrame(in LaserFrame frame)
    {
        ThrowIfDisposed();
        if (frame.Count <= 0)
            return false;

        var scheduled = LaserScheduledFrame.From(frame);
        if (!_scheduler.EnqueueFrame(scheduled))
            return false;

        if (_status.State != LaserControllerState.Streaming)
            SetStatus(LaserControllerState.Streaming, "Streaming");
        return true;
    }

    public int RequestPoints(in LaserPointFillRequest request, List<LaserPoint> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ThrowIfDisposed();

        var before = output.Count;
        _scheduler.FillPoints(request, (uint)_pointRate, MaxFrameHoldTime, output);
        return output.Count - before;
    }

    public int RequestFrame(in LaserFramePullRequest request, List<LaserPoint> output, out long outputTime)
    {
        ArgumentNullException.ThrowIfNull(output);
        ThrowIfDisposed();

        var effective = request.BlankFramePointCount > 0
                            ? request
                            : request with { BlankFramePointCount = DefaultFramePointCount };

        _scheduler.FillFrame(effective, MaxFrameHoldTime, output, out outputTime);
        return output.Count;
    }

    public void ResetContent() => _scheduler.Reset();

    public async Task ConnectAsync(CancellationToken token)
    {
        ThrowIfDisposed();
        SetStatus(LaserControllerState.Connecting, "Connecting...");
        try
        {
            await ConnectCoreAsync(token).ConfigureAwait(false);
            SetStatus(LaserControllerState.Ready, "Ready");
        }
        catch (OperationCanceledException)
        {
            SetStatus(LaserControllerState.Disconnected, "Connect cancelled");
            throw;
        }
        catch (Exception e)
        {
            SetStatus(LaserControllerState.Faulted, $"Connect failed: {e.Message}", error: e.Message);
            throw;
        }
    }

    public void Arm()
    {
        ThrowIfDisposed();
        OnArm();
        SetStatus(LaserControllerState.Ready, "Armed");
    }

    public void Stop()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        OnStop();
        ResetContent();
        SetStatus(LaserControllerState.Ready, "Stopped");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            OnStop();
        }
        catch
        {
            // Teardown must not throw out of Dispose; the concrete transport logs its own failure.
        }

        try
        {
            DisposeCore();
        }
        catch
        {
            // Same: a broken device must not keep the process from shutting down.
        }

        ResetContent();
        GC.SuppressFinalize(this);
    }

    protected void SetStatus(LaserControllerState state, string message, string? error = null)
    {
        var health = _status;
        PublishStatus(new LaserControllerStatus(state, message, _pointRate,
                                                health.BufferFullness, health.BufferCapacity, error));
    }

    /// <summary>Lets a transport publish buffer readings without restating the whole status.</summary>
    protected void PublishHealth(int bufferFullness, int bufferCapacity, string? message = null)
    {
        var current = _status;
        PublishStatus(new LaserControllerStatus(current.State,
                                                message ?? current.Message,
                                                _pointRate,
                                                bufferFullness,
                                                bufferCapacity,
                                                current.LastError));
    }

    protected void PublishStatus(LaserControllerStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(status);
    }

    protected abstract Task ConnectCoreAsync(CancellationToken token);

    protected abstract void OnArm();

    protected abstract void OnStop();

    protected abstract void DisposeCore();

    protected void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(GetType().Name);
    }
}
