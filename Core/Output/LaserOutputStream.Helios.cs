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


namespace T3.Core.Output;

public sealed partial class LaserOutputStream : IDisposable
{
    #region Helios transport
    /// <summary>
    /// Streams to a Helios Laser DAC over USB via <see cref="HeliosUsbDac"/>: one frame at a time
    /// (up to 4096 points), polled for buffer-ready before each write, repeating at the plug's
    /// scan rate until the next frame. The DAC owns galvo safety at the hardware level (it stops
    /// and centers on Stop); this transport still blanks every fresh frame's approach itself.
    /// </summary>
    private sealed class HeliosStream : IStream
    {
        public HeliosStream(LaserPlug plug)
        {
            _plug = plug;
            var device = plug.HeliosSettings;
            _scanRate = NormalizeScanRate(device.ScanRate);
            _plugName = plug.Address ?? string.Empty;
            _maxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _swapColorChannels = device.SwapColorChannels;

            // The plug picker lists DACs while a stream runs - start the shared enumeration with
            // the stream.
            LaserPlugDiscovery.EnsureHeliosEnumeration();

            StartConnection();
        }

        private readonly LaserPlug _plug;
        private readonly string _plugName;

        /** Read per frame by the send loop, so a settings edit applies without a reconnect. */
        private volatile int _scanRate;
        private volatile int _probePps;
        private volatile float _maxBrightness;
        private volatile bool _swapColorChannels;

        private HeliosUsbDac? _dac;
        private CancellationTokenSource? _connectionCts;
        private readonly LaserPointQueue _pointQueue = new(MaxQueuedFrames);
        private volatile LaserPoint[]? _lastFrame = DarkFrame;
        private LaserPoint[] _convertScratch = Array.Empty<LaserPoint>();
        private LaserPoint[] _approachScratch = Array.Empty<LaserPoint>();
        private LaserPoint[] _padScratch = Array.Empty<LaserPoint>();

        private int _disposed;
        private volatile bool _isConnected;
        private long _lastEnqueueTimestamp;
        private volatile bool _watchdogBlanked;
        private bool _masterStopped;
        private int _subsampleReported;

        private volatile StatusInfo _status = new("Disconnected", IStatusProvider.StatusLevel.Notice);

        private const int MaxQueuedFrames = 2;
        private const int RepeatIntervalMs = 33;
        private const int ReconnectPollDelayMs = 2000;
        private const int ReadyTimeoutMs = 500;
        private const int MaxConsecutiveSendErrors = 3;

        public bool IsConnected => _isConnected;
        public IStatusProvider.StatusLevel StatusLevel => _status.Level;
        public string StatusMessage => _status.Message;

        /// <summary>The DAC is addressed by its reported name; scan rate, brightness ceiling and
        /// channel order are read per frame.</summary>
        public void ApplyLiveSettings(LaserPlug plug)
        {
            var device = plug.HeliosSettings;
            _scanRate = NormalizeScanRate(device.ScanRate);
            _maxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _swapColorChannels = device.SwapColorChannels;
        }

        /// <summary>The calibration scan-rate search's probe pacing (see IStream.SetProbeRate):
        /// overrides the configured rate until the next live-settings pass restores the plug.</summary>
        public void SetProbeRate(int pps)
        {
            // A dedicated field the per-frame live-settings pass never touches: the sync loop
            // re-asserts the plug's own rate into _scanRate every pump, so a probe written
            // there would flap on and off - the DAC would see a mix averaging the plug rate.
            _probePps = pps > 0 ? NormalizeScanRate(pps) : 0;
        }

        /// <summary>The rate the transport actually paces at: the calibration probe while one
        /// is pushed, the plug's configured rate otherwise.</summary>
        private int ActiveScanRate => _probePps > 0 ? _probePps : _scanRate;

        public string? DescribeMismatch(LaserPlug plug)
        {
            var name = plug.Address ?? string.Empty;
            if (name != _plugName)
                return $"device '{_plugName}' -> '{plug.Address}'";

            return null;
        }

        public void SubmitFrame(in LaserFrame frame)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var copy = _pointQueue.Copy(frame);
            if (copy == null)
                return;

            Interlocked.Exchange(ref _lastEnqueueTimestamp, Environment.TickCount64);
            _watchdogBlanked = false;
            _pointQueue.Enqueue(copy);
        }

        /// <summary>
        /// Runs on a background thread: waits for the named DAC to appear (enumeration costs a
        /// few ms and must not run on the render thread), then streams until cancelled or the
        /// device disappears for good. Reconnects are bounded: an unplugged DAC is re-probed
        /// every couple of seconds instead of hammered.
        /// </summary>
        private void StartConnection()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            TearDown();
            _lastFrame = DarkFrame;

            var cts = new CancellationTokenSource();
            _connectionCts = cts;
            var token = cts.Token;
            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await ConnectionLoopAsync(token);
                                }
                                finally
                                {
                                    cts.Dispose();
                                }
                            });
        }

        private void TearDown()
        {
            var cts = Interlocked.Exchange(ref _connectionCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            var dac = Interlocked.Exchange(ref _dac, null);
            if (dac != null)
            {
                StopBeforeDispose(dac);
            }

            _isConnected = false;
            _pointQueue.Clear();
            // Teardown races the send loop; drop the retained frame rather than pooling it.
            _lastFrame = null;
        }

        /// <summary>Stops the DAC before disposing it: closing the USB interface alone does not
        /// command the scanners to stop, and a powered DAC would keep replaying its last buffer.
        /// Shared by TearDown and the connection-loss recovery path.</summary>
        private static void StopBeforeDispose(HeliosUsbDac? dac)
        {
            if (dac == null)
                return;

            try { dac.Stop(); }
            catch { /* device may already be unplugged */ }
            dac.Dispose();
        }

        private void SetLastFrame(LaserPoint[]? frame)
        {
            var previous = _lastFrame;
            _lastFrame = frame;
            if (!ReferenceEquals(previous, frame))
                _pointQueue.Release(previous);
        }

        private async Task ConnectionLoopAsync(CancellationToken token)
        {
            var attempt = 0;
            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                attempt++;
                HeliosUsbDac? dac = null;
                try
                {
                    SetStatus(string.IsNullOrWhiteSpace(_plugName)
                                  ? "Looking for a Helios DAC..."
                                  : $"Looking for Helios DAC '{_plugName}'...",
                              IStatusProvider.StatusLevel.Notice);

                    dac = await Task.Run(() => HeliosUsbDac.TryOpen(_plugName), token);
                    if (dac == null)
                    {
                        if (attempt == 1)
                            Log.Warning($"Helios stream: no Helios DAC found (name '{_plugName}')");

                        // USB enumeration is cheap but not free; a DAC plugged in mid-show is
                        // picked up on the next pass.
                        try { await Task.Delay(ReconnectPollDelayMs, token); }
                        catch (OperationCanceledException) { return; }

                        continue;
                    }

                    if (token.IsCancellationRequested)
                    {
                        dac.Dispose();
                        return;
                    }

                    _dac = dac;
                    _isConnected = true;
                    _masterStopped = false;
                    LaserPlugDiscovery.SetConnectedDevice("Helios", dac.Name);
                    SetStatus($"Connected to {dac.Name}", IStatusProvider.StatusLevel.Success);
                    await SendLoopAsync(dac, token);
                    return;
                }
                catch (OperationCanceledException)
                {
                    StopBeforeDispose(dac);
                    return;
                }
                catch (Exception e) when (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    // Stop BEFORE disposing: a powered DAC keeps replaying its last buffer on its
                    // own - the hazard TearDown's comment documents - and the frame watchdog can
                    // not cover this state, because once the device is disposed the host stops
                    // writing frames for the watchdog to act on. A failing transfer must blank,
                    // not abandon a lit buffer.
                    StopBeforeDispose(dac);
                    _isConnected = false;
                    SetStatus($"Connection lost: {e.Message} - retrying...", IStatusProvider.StatusLevel.Warning);
                    if (attempt == 1)
                        Log.Warning($"Helios stream: connection to '{_plugName}' failed - {e.Message}");

                    try { await Task.Delay(ReconnectPollDelayMs, token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        /// <summary>Streams queued frames: fresh ones first, then blanked/repeated fallbacks of
        /// the last one so the DAC keeps playing geometry while the show is dark or stalled.</summary>
        private async Task SendLoopAsync(HeliosUsbDac dac, CancellationToken token)
        {
            var consecutiveErrors = 0;
            var lastRepeatTicks = 0L;
            var exitX = 0;
            var exitY = 0;
            var masterOffReported = false;

            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                var now = Environment.TickCount64;
                var masterOff = !LaserMasterEnable.Enabled;
                if (masterOff != masterOffReported)
                {
                    masterOffReported = masterOff;
                    if (masterOff)
                    {
                        SetStatus("Laser master off - DAC stopped", IStatusProvider.StatusLevel.Notice);
                        Log.Debug("Helios stream: master off - DAC stopped");
                    }
                }

                if (masterOff)
                {
                    // The DAC's stop blanks the beam and centers the scanners (settled blanking,
                    // the hardware's own); the session stays warm for the master's return.
                    _pointQueue.Clear();
                    SetLastFrame(null);
                    if (!_masterStopped)
                    {
                        _masterStopped = true;
                        try { dac.Stop(); }
                        catch (Exception e)
                        {
                            SetStatus($"Master off, stop failed: {e.Message}", IStatusProvider.StatusLevel.Warning);
                        }
                    }

                    try { await Task.Delay(5, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                if (_masterStopped)
                {
                    // Master came back: the scanners are parked at center - ramp from there.
                    _masterStopped = false;
                    exitX = 0;
                    exitY = 0;
                }

                LaserPoint[]? frame = null;
                if (_pointQueue.TryDequeue(out var queued) && queued.Length > 0)
                {
                    frame = queued;
                    lastRepeatTicks = 0;
                }
                else if (_lastFrame is { Length: > 0 } && now - lastRepeatTicks >= RepeatIntervalMs)
                {
                    var watchdogBlank = WatchdogElapsed(ref _lastEnqueueTimestamp);
                    if (watchdogBlank && !_watchdogBlanked)
                    {
                        _watchdogBlanked = true;
                        Log.Warning("Helios stream: frame watchdog - no new frames, blanking output");
                        SetStatus("Frame watchdog - no new frames, output blanked", IStatusProvider.StatusLevel.Warning);
                    }

                    frame = watchdogBlank ? BlankFrame(_lastFrame, ref _convertScratch) : _lastFrame;
                    lastRepeatTicks = now;
                }

                if (frame == null)
                {
                    try { await Task.Delay(2, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                // Galvo safety: the DAC replays the written frame at scan rate, so the travel
                // from the previous frame's exit (or from center after a stop) must happen
                // beam-off and in bounded steps.
                var rawFrame = frame;
                var approached = PrependDarkApproach(frame, exitX, exitY, ref _approachScratch);

                try
                {
                    WriteFrame(dac, approached);
                    consecutiveErrors = 0;
                    exitX = rawFrame[^1].X;
                    exitY = rawFrame[^1].Y;
                    if (rawFrame != _convertScratch && rawFrame != _approachScratch)
                        SetLastFrame(rawFrame);
                    if (_status.Level != IStatusProvider.StatusLevel.Success && !_watchdogBlanked)
                        SetStatus("Streaming", IStatusProvider.StatusLevel.Success);
                }
                catch (Exception) when (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    if (!ReferenceEquals(rawFrame, _lastFrame)
                        && !ReferenceEquals(rawFrame, _convertScratch)
                        && !ReferenceEquals(rawFrame, _approachScratch))
                    {
                        _pointQueue.Release(rawFrame);
                    }

                    consecutiveErrors++;
                    if (consecutiveErrors >= MaxConsecutiveSendErrors)
                        throw;

                    SetStatus($"Connection problems - retrying ({consecutiveErrors}/{MaxConsecutiveSendErrors})...",
                              IStatusProvider.StatusLevel.Warning);
                    try { await Task.Delay(50, token); }
                    catch (OperationCanceledException) { return; }
                }

                try { await Task.Delay(2, token); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>The device write: converts, subsamples oversized frames (the SDK's own
        /// behavior for frames past the 4096-point buffer), waits for the buffer and writes.</summary>
        private void WriteFrame(HeliosUsbDac dac, LaserPoint[] frame)
        {
            var convertedCount = ConvertPoints(frame);
            ReadOnlySpan<LaserPoint> convert = _convertScratch.AsSpan(0, convertedCount);

            // A frame past the DAC's 4096-point buffer is subsampled evenly (every Nth point)
            // at the same play duration - the SDK's own behavior - with a once-per-incident
            // warning: subsampling thins geometry, so the content should be reduced instead.
            if (convertedCount > HeliosUsbDac.MaxPoints)
            {
                var stride = (convertedCount + HeliosUsbDac.MaxPoints - 1) / HeliosUsbDac.MaxPoints;
                if (_padScratch.Length < HeliosUsbDac.MaxPoints)
                    _padScratch = new LaserPoint[HeliosUsbDac.MaxPoints];

                var kept = 0;
                for (var i = 0; i < convertedCount && kept < HeliosUsbDac.MaxPoints; i += stride)
                {
                    _padScratch[kept++] = convert[i];
                }

                convert = _padScratch.AsSpan(0, kept);
                if (Interlocked.Exchange(ref _subsampleReported, 1) == 0)
                {
                    Log.Warning($"Helios stream: frame with {frame.Length} points exceeds the DAC's {HeliosUsbDac.MaxPoints}-point buffer - subsampled. Reduce the point count for full fidelity.");
                    SetStatus("Frame exceeds the DAC's point buffer - subsampled", IStatusProvider.StatusLevel.Warning);
                }
            }
            else
            {
                Interlocked.Exchange(ref _subsampleReported, 0);
            }

            // The DAC answers not-ready on the first poll sometimes (the SDK requires polling);
            // a persistent not-ready throws and the connection loop reopens the device.
            if (!dac.WaitReady(ReadyTimeoutMs))
                throw new InvalidOperationException("Helios DAC did not become ready in time.");

            dac.WriteFrame(convert, ActiveScanRate);
        }

        /// <summary>Final audit pass: blanks zero-intensity points on every projector, scales the
        /// colors by the brightness ceiling and applies the channel order into the reusable
        /// scratch buffer. Returns the written count.</summary>
        private int ConvertPoints(LaserPoint[] points)
        {
            if (_convertScratch.Length < points.Length)
                _convertScratch = new LaserPoint[points.Length];

            var scale = _maxBrightness;
            var swap = _swapColorChannels;
            for (var i = 0; i < points.Length; i++)
            {
                var p = points[i];
                if (p.I <= 0)
                    p = LaserPoint.CreateBlanked(p.X, p.Y); // dark on every projector, also those that ignore I

                _convertScratch[i] = new LaserPoint
                                         {
                                             X = Math.Clamp(p.X, short.MinValue, short.MaxValue),
                                             Y = Math.Clamp(p.Y, short.MinValue, short.MaxValue),
                                             R = (int)Math.Clamp((int)MathF.Round(Math.Max(swap ? p.B : p.R, 0) * scale), 0, 65535),
                                             G = (int)Math.Clamp((int)MathF.Round(Math.Max(p.G, 0) * scale), 0, 65535),
                                             B = (int)Math.Clamp((int)MathF.Round(Math.Max(swap ? p.R : p.B, 0) * scale), 0, 65535),
                                             I = (int)Math.Clamp((int)MathF.Round(Math.Max(p.I, 0) * scale), 0, 65535),
                                         };
            }

            return points.Length;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            TearDown();
        }

        private void SetStatus(string message, IStatusProvider.StatusLevel level)
        {
            // One immutable snapshot: the UI must never see the new message with the old level.
            _status = new StatusInfo(message, level);
        }
    }

    #endregion
}
