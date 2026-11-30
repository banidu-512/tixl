#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using T3.Core.DataTypes;

namespace T3.Core.Output.Libera;

public enum LaserControllerState
{
    Disconnected,
    Connecting,
    Ready,
    Streaming,
    Faulted,
}

/// <summary>What a controller can do, so callers pick the right submission mode without type tests.</summary>
public readonly record struct LaserControllerCapabilities(bool SupportsStreaming,
                                                          bool SupportsFrameMode,
                                                          int MaxPointsPerSubmission,
                                                          int DefaultPointRate);

/// <summary>Connection state, human-readable status and the last health numbers of one controller.</summary>
public sealed record LaserControllerStatus(LaserControllerState State,
                                           string Message,
                                           int PointRate,
                                           int BufferFullness = 0,
                                           int BufferCapacity = 0,
                                           string? LastError = null);

/// <summary>
/// One laser controller: lifecycle, capabilities, status and the libera content-source calls.
///
/// Mirrors libera's <c>LaserController</c> split from
/// (https://github.com/sebleedelisle/libera-laser, MIT License, Copyright (c) 2025 Seb Lee-Delisle):
/// the controller owns I/O, <see cref="LaserControllerBase"/> owns the frame queue and scheduling.
/// Safety stays in TiXL and runs before <see cref="SubmitFrame"/>.
/// </summary>
public interface ILaserController : IDisposable
{
    string Id { get; }
    string Name { get; }
    LaserControllerCapabilities Capabilities { get; }
    LaserControllerStatus Status { get; }
    int PointRate { get; }

    event Action<LaserControllerStatus>? StatusChanged;

    Task ConnectAsync(CancellationToken token);
    void Arm();
    void Stop();

    /// <summary>Queues a processed frame. The controller copies it; the caller keeps its buffer.</summary>
    bool SubmitFrame(in LaserFrame frame);

    /// <summary>Streaming mode: appends up to the request's maximum, at least its minimum.</summary>
    int RequestPoints(in LaserPointFillRequest request, List<LaserPoint> output);

    /// <summary>Frame mode: appends one submission, chunking oversized frames across calls.</summary>
    int RequestFrame(in LaserFramePullRequest request, List<LaserPoint> output, out long outputTime);

    /// <summary>Drops queued content (master off, reconnect, project change).</summary>
    void ResetContent();
}
