#nullable enable
using System;
using System.Collections.Generic;
using T3.Core.Logging;
using T3.Core.Operator.Interfaces;

namespace T3.Core.Output;

/// <summary>
/// A protocol-specific device transport behind a <see cref="LaserOutputStream"/>: one instance
/// drives one plug's hardware on its own connection/send threads. The stream owns the frame
/// queue, the safety door and the watchdog; the transport owns only talking to the device.
///
/// Implementing this outside Core (an optional operator package) is what makes a laser protocol
/// pluggable: <see cref="LaserTransportProviders"/> asks registered providers for a transport
/// before the built-in switch, so a package can add a DAC Type without editing Core.
/// </summary>
public interface ILaserTransport : IDisposable
{
    /// <summary>Queues one frame for the device. The stream copies the points before this returns,
    /// so the caller's buffer may be reused immediately.</summary>
    void SubmitFrame(in LaserFrame frame);

    /// <summary>Takes the beam dark now, e.g. for a muted output or a frame that went empty. The
    /// default queues one dark frame; a transport that owns a frame queue should drop queued
    /// content instead, so a blank can never be replayed ahead of later content.</summary>
    void SubmitBlank()
    {
        SubmitFrame(new LaserFrame(LaserOutputStream.DarkFrame, LaserOutputStream.DarkFrame.Length, true));
    }

    bool IsConnected { get; }

    IStatusProvider.StatusLevel StatusLevel { get; }

    string StatusMessage { get; }

    /// <summary>The plug setting that needs a new connection, or null when the live stream still
    /// serves the plug.</summary>
    string? DescribeMismatch(LaserPlug plug);

    /// <summary>Applies the plug settings a running stream reads per chunk (scan rate, brightness
    /// ceiling, channel order, keepalive); transports without any do nothing.</summary>
    void ApplyLiveSettings(LaserPlug plug)
    {
    }

    /// <summary>Paces the transport at a calibration probe rate for one capture, overriding the
    /// plug's configured rate without touching stored settings. The driver pushes this after the
    /// sync loop's per-frame live-settings pass, so the probe wins for that frame's submissions;
    /// when the probe stops, the live-settings pass restores the plug's own rate by itself.
    /// Transports without their own pacing (the stream is paced by the pipeline's rate math
    /// instead) do nothing.</summary>
    void SetProbeRate(int pps)
    {
    }
}

/// <summary>
/// The registration point that lets an optional package supply laser transports. A provider
/// claims a plug kind and builds a transport for it; the built-in protocols stay in the
/// fallback switch, so a missing package degrades to "that kind is not available" rather than
/// failing to load.
/// </summary>
public interface ILaserTransportProvider
{
    /// <summary>The <see cref="LaserPlug.Kinds"/> string this provider serves
    /// (e.g. <c>"EtherDream"</c>). Matched case-insensitively against the plug's kind.</summary>
    string PlugKind { get; }

    /// <summary>Builds the transport for one plug, or null when the device cannot be started -
    /// the stream is then not created and the output reports the failure.</summary>
    ILaserTransport? Create(LaserPlug plug);
}

/// <summary>
/// The set of registered transport providers. Additive and thread-safe: providers register when
/// their package loads and unregister when it unloads, and the driver reads a snapshot per
/// stream creation. Nothing here changes built-in protocol behaviour - <see cref="Create"/>
/// consults these first and only then falls back to Core's own transports.
/// </summary>
public static class LaserTransportProviders
{
    private static readonly object Lock = new();
    private static readonly List<ILaserTransportProvider> Registered = [];
    private static volatile ILaserTransportProvider[] _snapshot = [];

    public static void Register(ILaserTransportProvider provider)
    {
        lock (Lock)
        {
            if (Registered.Contains(provider))
                return;

            Registered.Add(provider);
            _snapshot = Registered.ToArray();
        }
    }

    public static void Unregister(ILaserTransportProvider provider)
    {
        lock (Lock)
        {
            if (!Registered.Remove(provider))
                return;

            _snapshot = Registered.ToArray();
        }
    }

    /// <summary>The registered providers as an immutable snapshot: enumeration can never throw
    /// mid-change, and a provider registered during a stream creation is picked up next time.</summary>
    public static IReadOnlyList<ILaserTransportProvider> All => _snapshot;

    /// <summary>Asks the registered providers for a transport of this plug's kind, in
    /// registration order, and returns the first that builds one.</summary>
    public static ILaserTransport? TryCreateExternal(LaserPlug plug)
    {
        foreach (var provider in _snapshot)
        {
            if (!string.Equals(provider.PlugKind, plug.Kind, StringComparison.OrdinalIgnoreCase))
                continue;

            ILaserTransport? transport;
            try
            {
                transport = provider.Create(plug);
            }
            catch (Exception e)
            {
                // A broken package must cost this plug's stream, never the editor.
                Log.Warning($"Laser transport provider '{provider.PlugKind}' failed for plug '{plug.Name}' - {e.Message}");
                continue;
            }

            if (transport != null)
                return transport;
        }

        return null;
    }
}
