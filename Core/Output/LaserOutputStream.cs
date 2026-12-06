#nullable enable
using System;
using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LaserCore.EtherDream.Net.Device;
using LaserCore.EtherDream.Net.Discovery;
using LaserCore.EtherDream.Net.Dto;
using LaserCore.EtherDream.Net.Enums;
using T3.Core.DataTypes;
using T3.Core.Logging;
using T3.Core.Operator.Interfaces;
using T3.Core.Utils;

namespace T3.Core.Output;

/// <summary>
/// The device side of a laser output, owned by the Output Setup instead of graph operators: one
/// <see cref="LaserOutputStream"/> per bound laser plug streams the frames the setup's laser
/// pipeline produces to that plug's hardware. The stream runs its own connection/send threads and
/// applies the plug's device settings (scan rate, brightness ceiling, channel order) as the final
/// audit before encoding.
///
/// Safety model: the output's safety limits (safe zone, jump/dwell limits, brightness) are
/// re-applied by <see cref="SubmitFrame"/> at the stream door, so nothing unclamped can reach an
/// encode even from a caller that skipped the setup pipeline; the global
/// <see cref="LaserMasterEnable"/> blanks the beam while the scanners keep scanning the last
/// geometry (settled blanking), a frame watchdog blanks the beam when no fresh frames arrive
/// within its grace period, and every frame leads with dark approach points so a fresh frame
/// never streaks the beam from the scanners' park position.
/// </summary>
public sealed partial class LaserOutputStream : IDisposable
{
    /// <summary>Frame watchdog grace period: no fresh frames for this long blanks the beam.</summary>
    private const float WatchdogTimeoutSec = 1f;

    /// <summary>
    /// The local address a laser protocol's sockets bind, taken from the Settings window's Networking
    /// page (the protocol matrix), never from the plug: an empty string means every adapter, letting
    /// the OS route. Resolving per call is cheap (a dictionary read and the cached adapter list), so
    /// the transports re-check it in their mismatch tests and restart when the user changes it.
    /// </summary>
    private static string ResolveLocalBind(string protocolKey)
        => ProtocolInterfaces.ResolveOptionalAddress(protocolKey) ?? string.Empty;

    public static LaserOutputStream? Create(LaserPlug plug)
    {
        try
        {
            // Optional packages may supply a transport for this kind (see
            // LaserTransportProviders); the built-in protocols stay in the switch below, so a
            // missing package degrades to "not available" instead of failing to load.
            if (LaserTransportProviders.TryCreateExternal(plug) is { } external)
                return new LaserOutputStream(external);

            return plug.Kind switch
                       {
                           LaserPlug.Kinds.EtherDream => new LaserOutputStream(new EtherDreamStream(plug)),
                           LaserPlug.Kinds.Ponk => new LaserOutputStream(new PonkStream(plug)),
                           LaserPlug.Kinds.Citp => new LaserOutputStream(new CitpStream(plug)),
                           LaserPlug.Kinds.ShowNet => new LaserOutputStream(new ShowNetStream(plug)),
                           LaserPlug.Kinds.Helios => new LaserOutputStream(new HeliosStream(plug)),
                           LaserPlug.Kinds.Idn => new LaserOutputStream(new IdnStream(plug)),
                           LaserPlug.Kinds.LaserCube => new LaserOutputStream(new LaserCubeStream(plug)),
                           _ => null,
                       };
        }
        catch (Exception e)
        {
            Log.Warning($"Laser output stream for plug '{plug.Name}' failed to start - {e.Message}");
            return null;
        }
    }

    private LaserOutputStream(ILaserTransport inner)
    {
        _inner = inner;
        _safetyStats = new LaserSafetyTransforms.Stats();
    }

    private readonly ILaserTransport _inner;
    private readonly List<LaserPoint> _safetyWorkList = new(4096);
    private readonly List<LaserPoint> _safetySpareList = new(4096);
    private LaserPoint[] _safetyOutput = Array.Empty<LaserPoint>();
    private LaserSafetyTransforms.Stats _safetyStats;
    private readonly object _safetyLock = new();
    private int _disposed;

    /// <summary>
    /// Thread-safe status snapshot. The send/connection threads write it while the UI and the
    /// driver read it; a two-field write (message + level) could otherwise be observed torn.
    /// </summary>
    private sealed record StatusInfo(string Message, IStatusProvider.StatusLevel Level);

    /// <summary>
    /// Queues a frame for the send thread, re-applying the output's safety limits at the door -
    /// the non-bypassable stage that runs no matter what the caller did upstream. Copies out of
    /// the caller's buffer. Safe to call from the render thread and from a preview/debug caller:
    /// the safety scratch is serialized, and the transports copy the submitted frame before
    /// returning, so the reusable output buffer is never visible to two threads at once.
    /// Callers whose pipeline already ran the same config this frame pass
    /// <paramref name="alreadySafetyApplied"/> to skip the identical second pass.
    /// </summary>
    public void SubmitFrame(in LaserFrame frame, in LaserSafetyTransforms.Config safety, bool alreadySafetyApplied = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var points = frame.Points;
        if (points == null)
            return;

        var count = Math.Min(frame.Count, points.Length);
        if (count <= 0)
            return;

        // The submitted frame may carry a Count smaller than its capacity; always hand the
        // transport an exact frame so it never streams the producer's blanked tail.
        var exactFrame = new LaserFrame(points, count, frame.SafetyApplied, frame.SafetyFingerprint);

        // A provenance flag alone is not proof: settings can change between compute and
        // submission, and this stage is not idempotent (masks dim, dwell dims, color shifts).
        // Skip only when the frame carries the fingerprint of this exact safety configuration.
        var alreadyAppliedToThisConfig = alreadySafetyApplied
                                         && frame.SafetyFingerprint != 0
                                         && frame.SafetyFingerprint == safety.ComputeFingerprint();
        if (alreadyAppliedToThisConfig)
        {
            _inner.SubmitFrame(exactFrame);
            return;
        }

        lock (_safetyLock)
        {
            // The safety transforms are idempotent (clamps, subdivision, dwell blanking), so
            // re-applying the stage the setup pipeline already ran is safe and never inflates
            // the point count. Stats reset inside Apply, so a reused instance stays per-frame.
            _safetyWorkList.Clear();
            for (var i = 0; i < count; i++)
                _safetyWorkList.Add(points[i]);

            var result = LaserSafetyTransforms.Apply(_safetyWorkList, _safetySpareList, in safety, ref _safetyStats);
            var resultCount = Math.Min(result.Count, result.Capacity);
            if (_safetyOutput.Length < resultCount)
                _safetyOutput = new LaserPoint[resultCount];

            for (var i = 0; i < resultCount; i++)
                _safetyOutput[i] = result[i];

            _inner.SubmitFrame(new LaserFrame(_safetyOutput, resultCount, true));
        }
    }

    /// <summary>
    /// Takes the beam dark right away while keeping the connection warm: for a muted output, or
    /// content that went empty. Without it the stream keeps looping the last lit frame until the
    /// frame watchdog fires a second later. A single blanked point at the field centre - the
    /// transports lead it with their dark approach, so the scanners travel there beam-off.
    /// </summary>
    public void SubmitBlank()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _inner.SubmitBlank();
    }

    /// <summary>One blanked point in the centre of the field: the dark frame a transport queues
    /// when the stream asks for a blank. Public because a package-supplied transport uses the
    /// same default through <see cref="ILaserTransport.SubmitBlank"/>.</summary>
    public static readonly LaserPoint[] DarkFrame = [LaserPoint.CreateBlanked(0, 0)];

    public bool IsConnected => _inner.IsConnected;

    public IStatusProvider.StatusLevel StatusLevel => _inner.StatusLevel;
    public string StatusMessage => _inner.StatusMessage;

    /// <summary>
    /// True while the stream still runs with the values it was built from. Device settings are
    /// applied when a stream is created (scan rate, brightness ceiling, channel order, keepalive,
    /// address), so the driver rebuilds the stream when they no longer match - otherwise editing
    /// them on the plug card would only take effect after a restart.
    /// </summary>
    public bool MatchesPlug(LaserPlug plug) => _inner.DescribeMismatch(plug) == null;

    /// <summary>Applies the plug settings that a running stream takes without a reconnect (brightness
    /// ceiling, channel order, scan rate, keepalive). Call it each pump, before <see cref="MatchesPlug"/>.</summary>
    public void ApplyLiveSettings(LaserPlug plug) => _inner.ApplyLiveSettings(plug);

    /// <summary>Paces the stream at a calibration probe rate for the running capture (see
    /// IStream.SetProbeRate). No lasting effect: the per-frame live-settings pass restores
    /// the plug's own rate as soon as the probe stops being pushed.</summary>
    public void SetProbeRate(int pps) => _inner.SetProbeRate(pps);

    /// <summary>The plug setting that no longer matches this stream, or null when it still does.
    /// A persistent mismatch makes the driver rebuild the stream repeatedly - the reason a plug
    /// card can read "connected, then instantly disconnected" over and over.</summary>
    public string? DescribeMismatch(LaserPlug plug) => _inner.DescribeMismatch(plug);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Dispose synchronously: the transport teardown itself is non-blocking (sockets are
        // closed/cancelled, DAC disposal is gated by the transport's own pending-disposal
        // table). Fire-and-forget here used to make a rebuilt stream race the old one for the
        // same DAC - both connected, both sending, the old one's Stop halting the new show.
        try
        {
            _inner.Dispose();
        }
        catch
        {
            // Sockets may already be dead during shutdown.
        }
    }

    /// <summary>The built-in transports conform to the public seam interface, so an optional
    /// package's transport and Core's own run through the identical stream path.</summary>
    private interface IStream : ILaserTransport
    {
        void SubmitFrame(in LaserFrame frame);

        /// <summary>Takes the beam dark now, e.g. for a muted output or a frame that went
        /// empty. The default queues one dark frame; a transport that owns a frame queue drops
        /// the queued content instead, so a blank can never be replayed ahead of later content.</summary>
        void SubmitBlank()
        {
            SubmitFrame(new LaserFrame(DarkFrame, DarkFrame.Length, true));
        }

        bool IsConnected { get; }
        IStatusProvider.StatusLevel StatusLevel { get; }
        string StatusMessage { get; }

        /// <summary>The plug setting that needs a new connection, or null when the live stream still serves the plug.</summary>
        string? DescribeMismatch(LaserPlug plug);

        /// <summary>Applies the plug settings the running stream reads per chunk; transports without any do nothing.</summary>
        void ApplyLiveSettings(LaserPlug plug)
        {
        }

        /// <summary>Lets the calibration scan-rate search pace the transport directly for one capture,
        /// overriding the plug's configured rate without touching stored settings. The driver pushes
        /// this after the sync loop's per-frame live-settings pass, so the probe wins for that frame's
        /// submissions; when the probe stops, the live-settings pass restores the plug's own rate by
        /// itself. Default no-op: the transports without their own pacing (PONK/CITP/LaserCube) pace
        /// through the pipeline's rate math instead.</summary>
        void SetProbeRate(int pps)
        {
        }
    }

    #region Shared helpers (blanking, watchdog, dark approach)

    /// <summary>Returns a blanked copy (positions kept, colors zeroed) via a reusable scratch buffer.</summary>
    internal static LaserPoint[] BlankFrame(LaserPoint[] source, ref LaserPoint[] scratch)
    {
        if (scratch.Length != source.Length)
            scratch = new LaserPoint[source.Length];
        LaserSafetyTransforms.BlankCopyInto(source, scratch);
        return scratch;
    }

    /// <summary>True when no fresh frame has been submitted within the watchdog window.</summary>
    internal static bool WatchdogElapsed(ref long lastSubmitTimestamp)
    {
        var last = Interlocked.Read(ref lastSubmitTimestamp);
        if (last == 0)
            return false;
        return Environment.TickCount64 - last > (long)(WatchdogTimeoutSec * 1000f);
    }

    /// <summary>Leads the frame with a dark ramp from the scanners' current position to the
    /// frame's first point: they travel from wherever they are parked (or wherever the previous
    /// frame ended) with the beam off, in bounded steps instead of one maximal-acceleration
    /// jump. A fresh frame after (re)begin starts from the park position (0,0); while looping,
    /// it starts from the previous frame's exit so consecutive passes chain smoothly.</summary>
    internal static LaserPoint[] PrependDarkApproach(LaserPoint[] frame, int fromX, int fromY, ref LaserPoint[] scratch)
    {
        const int approachPoints = 6;
        var total = frame.Length + approachPoints;
        if (scratch.Length != total)
            scratch = new LaserPoint[total];

        var first = frame[0];
        var targetX = first.X;
        var targetY = first.Y;

        // The ramp fills all but the last sample; the final sample sits on the target so the
        // scanners are settled there before the first lit point arrives.
        for (var i = 0; i < approachPoints; i++)
        {
            var t = (i + 1) / (float)approachPoints;
            var x = (int)MathF.Round(fromX + (targetX - fromX) * t);
            var y = (int)MathF.Round(fromY + (targetY - fromY) * t);
            scratch[i] = LaserPoint.CreateBlanked(x, y);
        }

        Array.Copy(frame, 0, scratch, approachPoints, frame.Length);
        return scratch;
    }

    /// <summary>
    /// Builds one data-command payload for a pull-model DAC: the unsent tail of the current frame,
    /// then - when the frame is small next to the DAC's free room - whole repeats of it (each behind
    /// its own dark approach from the previous end point, same as a fresh loop pass). A small frame
    /// (a 180-point aim rectangle is 6 ms of playback at 30 kpps) otherwise empties the DAC buffer
    /// faster than the sender's wake-up cadence can refill it (a Windows timer tick is ~15 ms), and the
    /// DAC drops to idle and has to be re-prepared over and over. Repeats are added whole, never cut
    /// mid-frame, so the stream always ends on the frame's last point and the next pass continues
    /// seamlessly. <paramref name="frameAfterApproach"/> is what the tail was cut from.
    /// </summary>
    internal static LaserPoint[] BuildTopUpChunk(LaserPoint[] frameAfterApproach, int offset, LaserPoint[] rawFrame, int room,
                                                 ref LaserPoint[] scratch, out int consumedFromFrame)
    {
        var remaining = frameAfterApproach.Length - offset;
        consumedFromFrame = Math.Min(room, remaining);

        if (remaining >= room || rawFrame.Length == 0)
        {
            var plain = new LaserPoint[consumedFromFrame];
            Array.Copy(frameAfterApproach, offset, plain, 0, consumedFromFrame);
            return plain;
        }

        var chunk = new LaserPoint[room];
        Array.Copy(frameAfterApproach, offset, chunk, 0, remaining);
        var count = remaining;

        while (true)
        {
            var last = chunk[count - 1];
            var copyLength = rawFrame.Length + 6; // PrependDarkApproach adds a 6-point ramp
            if (count + copyLength > room)
                break;

            var next = PrependDarkApproach(rawFrame, last.X, last.Y, ref scratch);
            Array.Copy(next, 0, chunk, count, next.Length);
            count += next.Length;
        }

        if (count == room)
            return chunk;

        var trimmed = new LaserPoint[count];
        Array.Copy(chunk, 0, trimmed, 0, count);
        return trimmed;
    }

    /// <summary>
    /// The buffer capacity to hand the device library. Its default is the original Ether Dream's
    /// 1799 points; newer hardware advertises a larger buffer in its discovery broadcast, and a
    /// DAC that is already connected stops broadcasting - so the fill level from its own status is
    /// the fallback proof that the buffer is bigger than the assumption. The library paces its
    /// sends against this number, so the stream must never use a different one.
    /// </summary>
    internal static ushort ResolveBufferCapacity(ushort advertisedCapacity, ushort observedFullness = 0)
    {
        var capacity = advertisedCapacity > 0 ? advertisedCapacity : DefaultBufferCapacity;
        return observedFullness > capacity ? observedFullness : capacity;
    }

    /// <summary>The library's own default for hardware that never advertised its capacity.</summary>
    internal const ushort DefaultBufferCapacity = 1799;

    /// <summary>A plug left at its default scan rate (0) streams at 30 kpps — the rule every
    /// transport shares; the clamp bounds must not drift between protocols.</summary>
    internal static int NormalizeScanRate(int scanRate)
    {
        var clamped = Math.Clamp(scanRate, 100, 100000);
        return clamped == 100 && scanRate < 100 ? 30000 : clamped;
    }

    /// <summary>Copies the submitted frame into the queue's reusable exact-size buffers.</summary>
    internal static LaserPoint[]? CopyForQueue(in LaserFrame frame, LaserPointQueue queue)
        => queue.Copy(frame);
    /// <summary>
    /// One PONK path-metadata entry: an 8-byte key followed by a little-endian float32. The key field
    /// is exactly 8 bytes with no terminator slot - the protocol's own keys (`PATHNUMB`,
    /// `MAXSPEED`) fill it completely and are matched as 8 bytes by receivers - so a shorter key is
    /// zero-padded and an 8-character key must not lose its last byte.
    /// </summary>
    internal static void WriteMetaEntry(Span<byte> destination, string key, float value)
    {
        destination[..8].Clear();
        Encoding.ASCII.GetBytes(key.AsSpan(0, Math.Min(key.Length, 8)), destination[..8]);
        BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(8, 4), value);
    }

    internal static void WriteMetaEntry(BinaryWriter writer, string key, float value)
    {
        Span<byte> entry = stackalloc byte[MetaEntrySize];
        WriteMetaEntry(entry, key, value);
        writer.Write(entry);
    }

    /** 8 byte key + float32 value. */
    internal const int MetaEntrySize = 12;
    #endregion


}
