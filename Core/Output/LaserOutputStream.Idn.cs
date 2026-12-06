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

public sealed partial class LaserOutputStream : IDisposable
{
    #region IDN transport
    /// <summary>
    /// Streams to an IDN laser receiver (ILDA IDN over UDP 7255 - an FB4, a Helios OpenIDN adapter
    /// or any other IDN laser) via <see cref="IdnProtocol"/>: whole frames encoded as LPGRF
    /// waveform chunks, config re-announced every 250 ms, samples paced by the chunk durations at
    /// the plug's scan rate. UDP is best-effort: frames are dropped, never queued up; blanked
    /// repeats keep the beam honest while the device loops its playing window.
    /// </summary>
    private sealed class IdnStream : IStream
    {
        public IdnStream(LaserPlug plug)
        {
            _plug = plug;
            var device = plug.IdnSettings;
            _scanRate = NormalizeScanRate(device.ScanRate);
            _plugAddress = plug.Address ?? string.Empty;
            _localAddress = ResolveLocalBind(ProtocolInterfaces.Keys.Idn);
            _serviceId = Math.Clamp(device.Channel, 1, 64);
            _maxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _swapColorChannels = device.SwapColorChannels;
            _keepalive = device.Keepalive;

            // The plug picker lists devices while a stream runs - start the shared scanner with
            // the stream.
            LaserPlugDiscovery.EnsureIdnDiscovery();

            StartConnection();
        }

        private readonly LaserPlug _plug;
        private readonly string _plugAddress;
        private readonly string _localAddress;
        private readonly int _serviceId;

        /** Read per frame by the send loop, so a settings edit applies without a reconnect. */
        private volatile int _scanRate;
        private volatile int _probePps;
        private volatile float _maxBrightness;
        private volatile bool _swapColorChannels;

        /** Keepalive: keep streaming live content while the master is off (a preview override). */
        private readonly bool _keepalive;

        private Socket? _socket;
        private CancellationTokenSource? _connectionCts;
        private readonly LaserPointQueue _pointQueue = new(MaxQueuedFrames);
        private volatile LaserPoint[]? _lastFrame = DarkFrame;
        private LaserPoint[] _convertScratch = Array.Empty<LaserPoint>();
        private LaserPoint[] _padScratch = Array.Empty<LaserPoint>();
        private LaserPoint[] _blankScratch = Array.Empty<LaserPoint>();

        /** Session state: the sequence counts up across packets, the timestamp tracks the µs the
         *  receiver has been playing (chunks chain onto it). */
        private ushort _sequence;
        private uint _timestampUs;
        private bool _configDue = true;
        private long _lastConfigTicks;
        private long _nextFrameSendTicks;

        private int _disposed;
        private volatile bool _isConnected;
        private long _lastEnqueueTimestamp;
        private volatile bool _watchdogBlanked;
        private volatile string? _lastConnectIp;
        private volatile string? _autoSelectedIp;

        private volatile StatusInfo _status = new("Disconnected", IStatusProvider.StatusLevel.Notice);

        private const int ConnectRetryDelayMs = 2000;
        private const int MaxConsecutiveSendErrors = 20;
        private const int MaxQueuedFrames = 2;
        private const int RepeatIntervalMs = 33;
        private const int DiscoveryPollDelayMs = 500;
        private const int MaxFrameSamples = 32000; // the reference's buffer limit for XYRGBI

        public bool IsConnected => _isConnected;
        public IStatusProvider.StatusLevel StatusLevel => _status.Level;
        public string StatusMessage => _status.Message;

        /// <summary>Only the endpoint needs a new session; scan rate, brightness ceiling, channel
        /// order and IDN channel are read per frame.</summary>
        public void ApplyLiveSettings(LaserPlug plug)
        {
            var device = plug.IdnSettings;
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
            var address = plug.Address ?? string.Empty;
            if (address != _plugAddress && !IsAutoSelectedDevice(address))
                return $"address '{_plugAddress}' -> '{plug.Address}'";
            var localBind = ResolveLocalBind(ProtocolInterfaces.Keys.Idn);
            if (localBind != _localAddress)
                return $"local bind '{_localAddress}' -> '{localBind}'";

            var channel = Math.Clamp(plug.IdnSettings.Channel, 1, 64);
            if (channel != _serviceId)
                return $"channel {_serviceId} -> {channel}";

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

            var socket = Interlocked.Exchange(ref _socket, null);
            var ip = _lastConnectIp;
            if (socket != null)
            {
                // Give the send loop a moment to leave its current packet, then replace the
                // receiver's waveform with dark output and close the IDN channel. Without this
                // the receiver can keep replaying the last lit frame after TiXL disposes the plug.
                Thread.Sleep(20);
                if (ip != null && IPAddress.TryParse(ip, out var targetIp))
                {
                    try
                    {
                        var remote = new IPEndPoint(targetIp, IdnProtocol.Port);
                        SendFrame(socket, remote, DarkFrame, bypassBudget: true);
                        socket.SendTo(IdnProtocol.BuildClose(_serviceId, _sequence++), remote);
                    }
                    catch
                    {
                        // The link may already be gone; closing below is the last fallback.
                    }
                }

                _ = Task.Run(() =>
                                 {
                                     try { socket.Close(); }
                                     catch { }
                                 });
            }

            if (ip != null)
                LaserPlugDiscovery.ClearConnectedDevice(ip);

            _isConnected = false;
            _pointQueue.Clear();
            // Teardown races the send loop; drop the retained frame rather than pooling it.
            _lastFrame = null;
            _configDue = true;
            _nextFrameSendTicks = 0;
        }

        private void SetLastFrame(LaserPoint[]? frame)
        {
            var previous = _lastFrame;
            _lastFrame = frame;
            if (!ReferenceEquals(previous, frame))
                _pointQueue.Release(previous);
        }

        /// <summary>Owns socket bring-up: wait for an address (typed or the first discovered IDN
        /// device), bind, stream. UDP setup is cheap; retries with a fixed 2 s delay cover a
        /// device that is still booting.</summary>
        private async Task ConnectionLoopAsync(CancellationToken token)
        {
            var attempt = 0;
            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                attempt++;
                Socket? socket = null;
                var address = string.Empty;
                try
                {
                    address = ResolveAddress();
                    while (string.IsNullOrWhiteSpace(address))
                    {
                        SetStatus("No IDN device address (discovering...)", IStatusProvider.StatusLevel.Notice);
                        await Task.Delay(DiscoveryPollDelayMs, token);
                        address = ResolveAddress();
                    }

                    socket = CreateSocket(_localAddress);
                    if (token.IsCancellationRequested)
                        return;

                    _socket = socket;
                    _lastConnectIp = address;
                    _isConnected = true;
                    LaserPlugDiscovery.SetConnectedDevice("IDN", address);
                    SetStatus($"Sending to {address}:{IdnProtocol.Port}", IStatusProvider.StatusLevel.Success);
                    await SendLoopAsync(socket, address, token);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e) when (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    CloseQuietly(socket);
                    _isConnected = false;
                    if (attempt == 1)
                        Log.Warning($"IDN stream: connection to {address} failed - {e.Message}");
                }

                try
                {
                    await Task.Delay(ConnectRetryDelayMs, token);
                }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>The plug's address, or the first discovered IDN device when empty (zero-touch).</summary>
        private string ResolveAddress()
        {
            if (!string.IsNullOrWhiteSpace(_plug.Address))
                return _plug.Address;

            try
            {
                var devices = LaserPlugDiscovery.IdnDevices;
                if (_autoSelectedIp == null
                    || devices.All(d => !string.Equals(d.Ip, _autoSelectedIp, StringComparison.OrdinalIgnoreCase)))
                {
                    var first = devices.FirstOrDefault();
                    var picked = first?.Ip;
                    if (!string.IsNullOrWhiteSpace(picked) && picked != _autoSelectedIp)
                    {
                        _autoSelectedIp = picked;
                        Log.Debug($"IDN stream: auto-selected device at {_autoSelectedIp}");
                    }
                }

                return _autoSelectedIp ?? string.Empty;
            }
            catch
            {
                // The discovery table mutates concurrently - a transient race just skips this poll.
                return _autoSelectedIp ?? string.Empty;
            }
        }

        /// <summary>A plug left empty streams to the first discovered device; the plug card then
        /// writes that device's address into the plug, which is the connection the stream has.</summary>
        private bool IsAutoSelectedDevice(string address)
        {
            return _plugAddress.Length == 0
                   && address.Length > 0
                   && (address == _autoSelectedIp || address == _lastConnectIp);
        }

        /// <summary>A UDP socket on an ephemeral local port, bound to the plug's interface when
        /// one is pinned (falling back to any interface when the pin cannot bind - the NIC may be
        /// away; the retry loop keeps the pin for when it returns).</summary>
        private static Socket CreateSocket(string localAddress)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { socket.SendBufferSize = 256 * 1024; }
            catch { /* default buffer size is fine */ }

            var bindAddress = IPAddress.Any;
            if (IPAddress.TryParse(localAddress, out var pinned) && !pinned.Equals(IPAddress.Any))
                bindAddress = pinned;

            try
            {
                socket.Bind(new IPEndPoint(bindAddress, 0));
            }
            catch (SocketException)
            {
                if (bindAddress.Equals(IPAddress.Any))
                    throw;

                bindAddress = IPAddress.Any;
                socket.Bind(new IPEndPoint(bindAddress, 0));
            }

            return socket;
        }

        private static void CloseQuietly(Socket? socket)
        {
            if (socket == null)
                return;

            try { socket.Close(); }
            catch { /* already dead */ }
        }

        /// <summary>
        /// Streams queued frames and their blanked/repeated fallbacks. Each frame is encoded as
        /// one burst of datagrams (the receiver paces by the chunk durations); a dark approach
        /// leads every frame so the travel from the previous frame's exit happens beam-off.
        /// </summary>
        private async Task SendLoopAsync(Socket socket, string address, CancellationToken token)
        {
            var consecutiveErrors = 0;
            var lastRepeatTicks = 0L;
            var exitX = 0;
            var exitY = 0;
            var approachScratch = Array.Empty<LaserPoint>();
            var remote = new IPEndPoint(IPAddress.Parse(address), IdnProtocol.Port);

            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                // The receiver chains chunk timestamps into one continuous playback timeline.
                // Sending a 5,000-point frame every pump would queue hundreds of milliseconds
                // of stale content; pace the next frame by the current frame's scan duration.
                if (System.Diagnostics.Stopwatch.GetTimestamp() < _nextFrameSendTicks)
                {
                    try { await Task.Delay(1, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                var now = Environment.TickCount64;
                // The global LASER master is a hard kill on every physical transport. Keepalive
                // keeps the session and dark repeats alive, never live content.
                var effectiveMasterOff = !LaserMasterEnable.Enabled;
                if (effectiveMasterOff)
                {
                    // The master is the hard kill for a real-scanner protocol: drop everything
                    // queued and keep blanked repeats going below. Nothing lit can leave this
                    // stream while it is off.
                    _pointQueue.Clear();
                }

                LaserPoint[]? frame = null;
                if (!effectiveMasterOff && _pointQueue.TryDequeue(out var queued) && queued.Length > 0)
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
                        Log.Warning("IDN stream: frame watchdog - no new frames, blanking output");
                        SetStatus("Frame watchdog - no new frames, output blanked", IStatusProvider.StatusLevel.Warning);
                    }

                    frame = effectiveMasterOff || watchdogBlank ? BlankFrame(_lastFrame, ref _blankScratch) : _lastFrame;
                    lastRepeatTicks = now;
                }

                if (frame == null)
                {
                    try { await Task.Delay(2, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                // Galvo safety: the samples form one continuous waveform on the receiver, so
                // every frame leads with the dark ramp from the scanners' last position.
                var rawFrame = frame;
                frame = PrependDarkApproach(frame, exitX, exitY, ref approachScratch);

                try
                {
                    if (!SendFrame(socket, remote, frame))
                    {
                        // The receiver keeps its last valid waveform playing after a rejected
                        // send. Replace it with a dark frame and keep the fail-closed warning.
                        SendFrame(socket, remote, DarkFrame, bypassBudget: true);
                        consecutiveErrors = 0;
                        SetLastFrame(null);
                        if (!ReferenceEquals(rawFrame, _blankScratch) && !ReferenceEquals(rawFrame, approachScratch))
                            _pointQueue.Release(rawFrame);
                        _watchdogBlanked = true;
                        Log.Warning($"IDN stream: frame with {frame.Length} points exceeds the {MaxFrameSamples}-sample budget - output blanked");
                        SetStatus("Frame too large for IDN - output blanked, reduce point count", IStatusProvider.StatusLevel.Warning);
                        continue;
                    }

                    consecutiveErrors = 0;
                    exitX = rawFrame[^1].X;
                    exitY = rawFrame[^1].Y;
                    if (rawFrame != _blankScratch && rawFrame != approachScratch)
                        SetLastFrame(rawFrame);

                    var playSeconds = frame.Length / (float)Math.Max(1, ActiveScanRate);
                    var playTicks = (long)(playSeconds * System.Diagnostics.Stopwatch.Frequency);
                    _nextFrameSendTicks = System.Diagnostics.Stopwatch.GetTimestamp()
                                          + Math.Max(playTicks, System.Diagnostics.Stopwatch.Frequency / 120);
                    if (_status.Level != IStatusProvider.StatusLevel.Success && !_watchdogBlanked)
                        SetStatus("Streaming", IStatusProvider.StatusLevel.Success);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    if (!ReferenceEquals(rawFrame, _lastFrame)
                        && !ReferenceEquals(rawFrame, _blankScratch)
                        && !ReferenceEquals(rawFrame, approachScratch))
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

        /// <summary>Encodes the frame and sends it as one burst of datagrams. False means the
        /// frame exceeded the receiver's sample budget and nothing was sent.</summary>
        private bool SendFrame(Socket socket, IPEndPoint remote, LaserPoint[] frame, bool bypassBudget = false)
        {
            // Final output audit: coordinates clamped into the wire range and colors scaled by
            // the brightness ceiling right before encoding.
            var convertedCount = ConvertPoints(frame);
            if (convertedCount <= 0)
                return true;

            var converted = _convertScratch.AsSpan(0, convertedCount);

            // The receiver rejects frames under the reference's 20-sample minimum; short frames
            // are duplicated with a proportionally raised rate (same play duration, the SDK's
            // own workaround).
            var rate = ActiveScanRate;
            if (convertedCount < IdnProtocol.MinFrameSamples)
            {
                var padFactor = IdnProtocol.MinFrameSamples / convertedCount + 1;
                rate = Math.Clamp(rate * padFactor, 1, 100000);
                var paddedCount = convertedCount * padFactor;
                if (_padScratch.Length < paddedCount)
                    _padScratch = new LaserPoint[paddedCount];
                for (var i = 0; i < paddedCount; i++)
                    _padScratch[i] = converted[i % convertedCount];

                converted = _padScratch.AsSpan(0, paddedCount);
            }

            if (!bypassBudget && converted.Length > MaxFrameSamples)
                return false;

            var includeConfig = _configDue
                                || Environment.TickCount64 - _lastConfigTicks >= IdnProtocol.ConfigRepeatIntervalMs;
            var datagrams = IdnProtocol.EncodeFrame(converted, rate, _serviceId, includeConfig,
                                                    ref _sequence, ref _timestampUs);
            if (includeConfig)
            {
                _configDue = false;
                _lastConfigTicks = Environment.TickCount64;
            }

            foreach (var datagram in datagrams)
                socket.SendTo(datagram, remote);

            return true;
        }

        /// <summary>Final audit pass: blanks zero-intensity points on every projector, scales the
        /// colors by the brightness ceiling and applies the channel order into the reusable
        /// scratch buffer. Returns the written count; the encode consumes a span of it.</summary>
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
