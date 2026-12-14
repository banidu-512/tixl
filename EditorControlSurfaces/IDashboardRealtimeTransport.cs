#nullable enable
using System;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Optional realtime path for the dashboard: a WebRTC data channel that pushes state instantly and
/// receives control values without HTTP round trips. Implementations must be safe to call from
/// Kestrel request threads and native callback threads. The HTTP poll remains the fallback whenever
/// the transport is unavailable, so the page works with or without an implementation.
/// </summary>
public interface IDashboardRealtimeTransport
{
    /// <summary>
    /// Handles one signaling payload from the browser - an offer (<c>{"t":"offer","sdp":...}</c>)
    /// or an ICE candidate (<c>{"t":"ice","candidate":...,"mid":...}</c>) - and returns the reply
    /// JSON (an answer with bundled local candidates, or <c>{"t":"ice"}</c> acknowledgement), or
    /// null when WebRTC is unavailable and the page should stay on HTTP polling.
    /// </summary>
    string? HandleSignal(string payloadJson);

    /// <summary>Raised for each JSON line received from a connected dashboard peer.</summary>
    event Action<string>? JsonLineReceived;

    /// <summary>Sends one JSON line to the connected peer; a no-op while no channel is open.</summary>
    void SendJsonLine(string json);
}
