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
    #region LaserCube transport
    /// <summary>
    /// Streams to a Wicked Lasers LaserCube over UDP (LaserOS protocol per the reference client
    /// github.com/berkut0/LaserCubeSharp): commands to 45457, sample packets (up to 140 twelve-bit
    /// points) to 45458, into the device's ring buffer, which it plays at the plug's scan rate and
    /// reports free space for. Session: output off, ring cleared, buffer replies on, rate set;
    /// frames ride bursts of at most 20 packets with a recovery pause between bursts, and the flow
    /// control only accepts a frame when the reported free space passes its headroom after it.
    /// </summary>
    private sealed class LaserCubeStream : IStream
    {
        public LaserCubeStream(LaserPlug plug)
        {
            _plug = plug;
            var device = plug.LaserCubeSettings;
            _scanRate = NormalizeScanRate(device.ScanRate);
            _plugAddress = plug.Address ?? string.Empty;
            _localAddress = ResolveLocalBind(ProtocolInterfaces.Keys.LaserCube);
            _maxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _swapColorChannels = device.SwapColorChannels;
            _keepalive = device.Keepalive;

            // The plug picker lists cubes while a stream runs - start the shared scanner together
            // with the stream.
            LaserPlugDiscovery.EnsureLaserCubeDiscovery();

            StartConnection();
        }

        private readonly LaserPlug _plug;
        private readonly string _plugAddress;
        private readonly string _localAddress;

        /** Read per frame by the send loop, so a settings edit applies without a reconnect. */
        private volatile int _scanRate;
        private volatile float _maxBrightness;
        private volatile bool _swapColorChannels;

        /** Keepalive: keep streaming live content while the master is off (a preview override). */
        private readonly bool _keepalive;

        private Socket? _commandSocket;
        private Socket? _dataSocket;
        private CancellationTokenSource? _connectionCts;
        private readonly LaserPointQueue _pointQueue = new(MaxQueuedFrames);
        private volatile LaserPoint[]? _lastFrame = DarkFrame;

        /** Flow-control bookkeeping, the reference client's semantics: _queuedNotSent are samples
         *  accepted but not yet on the wire; a reply's free space minus them is the usable estimate. */
        private long _estimatedFree;
        private long _queuedNotSent;

        /** Burst state: at most 20 packets per burst, then a recovery pause until the device
         *  reports buffer space (or the fixed recovery delay passes). */
        private readonly List<byte[]> _burstPackets = new(LaserCubeProtocol.MaxPacketsPerBurst);
        private readonly List<int> _burstSampleCounts = new(LaserCubeProtocol.MaxPacketsPerBurst);
        private int _burstPacketsQueued;
        private byte _messageSequence;
        private byte _frameSequence;
        private volatile bool _rateCommandPending;
        private volatile bool _oversizeBlocked;

        private LaserPoint[] _convertScratch = Array.Empty<LaserPoint>();
        private LaserPoint[] _blankScratch = Array.Empty<LaserPoint>();
        private LaserPoint[] _approachScratch = Array.Empty<LaserPoint>();
        private readonly List<(ushort X, ushort Y, ushort R, ushort G, ushort B)> _sampleScratch = new(4096);

        private int _disposed;
        private volatile bool _isConnected;
        private long _lastEnqueueTimestamp;
        private volatile bool _watchdogBlanked;
        private volatile string? _lastConnectIp;
        private volatile string? _autoSelectedIp;
        private bool _masterStopped;

        private volatile StatusInfo _status = new("Disconnected", IStatusProvider.StatusLevel.Notice);

        private const int MaxQueuedFrames = 2;
        private const int RepeatIntervalMs = 33;
        private const int ConnectRetryDelayMs = 2000;
        private const int DiscoveryPollDelayMs = 500;
        private const int SessionHandshakeTimeoutMs = 700;
        private const int MaxConsecutiveSendErrors = 20;
        private const int SocketBufferSize = 5_250_000; // the reference client's own buffer size
        private const int MaxFramePoints = LaserCubeProtocol.MaxPointsPerPacket * LaserCubeProtocol.MaxPacketsPerBurst * 32;

        private enum LaserCubeSendOutcome
        {
            Accepted,
            Busy,
            OverBudget,
        }

        public bool IsConnected => _isConnected;
        public IStatusProvider.StatusLevel StatusLevel => _status.Level;
        public string StatusMessage => _status.Message;

        /// <summary>Only the endpoint needs a new session; scan rate, brightness ceiling and
        /// channel order are read per frame (the rate goes out with the session's SetRate and
        /// with every reconnect).</summary>
        public void ApplyLiveSettings(LaserPlug plug)
        {
            var device = plug.LaserCubeSettings;
            var scanRate = NormalizeScanRate(device.ScanRate);
            if (scanRate != _scanRate)
                _rateCommandPending = true;
            _scanRate = scanRate;
            _maxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _swapColorChannels = device.SwapColorChannels;
        }

        public string? DescribeMismatch(LaserPlug plug)
        {
            var address = plug.Address ?? string.Empty;
            if (address != _plugAddress && !IsAutoSelectedDevice(address))
                return $"address '{_plugAddress}' -> '{plug.Address}'";
            var localBind = ResolveLocalBind(ProtocolInterfaces.Keys.LaserCube);
            if (localBind != _localAddress)
                return $"local bind '{_localAddress}' -> '{localBind}'";

            return null;
        }

        public void SubmitFrame(in LaserFrame frame)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var copy = _pointQueue.Copy(frame);
            if (copy == null)
                return;

            if (copy.Length <= MaxFramePoints)
                _oversizeBlocked = false;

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

            var command = Interlocked.Exchange(ref _commandSocket, null);
            var data = Interlocked.Exchange(ref _dataSocket, null);
            var ip = _lastConnectIp;
            var remote = ip != null && IPAddress.TryParse(ip, out var commandIp)
                             ? new IPEndPoint(commandIp, LaserCubeProtocol.CommandPort)
                             : null;
            if ((command != null || data != null) && remote != null)
            {
                // The UDP sockets are bound, never connected, so shutdown must address the device
                // explicitly. Close off-thread after a short attempt: a close can block while an
                // abandoned receive unwinds.
                _ = Task.Run(() =>
                                 {
                                     try { SendShutdownCommands(command, remote); } catch { }
                                     try { command?.Close(); } catch { }
                                     try { data?.Close(); } catch { }
                                 });
            }
            else
            {
                try { command?.Close(); } catch { }
                try { data?.Close(); } catch { }
            }

            if (ip != null)
                LaserPlugDiscovery.ClearConnectedDevice(ip);

            _isConnected = false;
            _pointQueue.Clear();
            // Teardown races the send loop; drop the retained frame rather than pooling it.
            _lastFrame = null;
            _burstPackets.Clear();
            _burstSampleCounts.Clear();
            _burstPacketsQueued = 0;
            _estimatedFree = 0;
            _queuedNotSent = 0;
        }

        /// <summary>The teardown's polite part: output off, ring cleared, buffer replies off. Best
        /// effort - a dead link just gets its sockets closed.</summary>
        private static void SendShutdownCommands(Socket? commandSocket, IPEndPoint remote)
        {
            if (commandSocket == null)
                return;

            try
            {
                commandSocket.SendTo(LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.SetOutput, false), remote);
                commandSocket.SendTo(LaserCubeProtocol.BuildSingle(LaserCubeProtocol.ClearRingBuffer), remote);
                commandSocket.SendTo(LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.EnableBufferReplies, false), remote);
            }
            catch
            {
                // The sockets close right after; a failed shutdown command cannot be retried.
            }
        }

        /// <summary>Owns session bring-up: wait for an address (typed or the first scanned cube),
        /// bind the command/data sockets, run the session opener, stream. Retries with a fixed
        /// 2 s delay - a cube that is still booting gets the next pass.</summary>
        private async Task ConnectionLoopAsync(CancellationToken token)
        {
            var attempt = 0;
            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                attempt++;
                Socket? commandSocket = null;
                Socket? dataSocket = null;
                var address = string.Empty;
                try
                {
                    address = ResolveAddress();
                    while (string.IsNullOrWhiteSpace(address))
                    {
                        SetStatus("No LaserCube address (discovering...)", IStatusProvider.StatusLevel.Notice);
                        await Task.Delay(DiscoveryPollDelayMs, token);
                        address = ResolveAddress();
                    }

                    commandSocket = CreateSocket(_localAddress, LaserCubeProtocol.CommandPort);
                    dataSocket = CreateSocket(_localAddress, LaserCubeProtocol.DataPort);
                    if (token.IsCancellationRequested)
                        return;

                    _commandSocket = commandSocket;
                    _dataSocket = dataSocket;
                    _lastConnectIp = address;

                    SetStatus($"Opening session with {address}...", IStatusProvider.StatusLevel.Notice);
                    OpenSession(commandSocket, address);

                    _isConnected = true;
                    // OpenSession leaves the physical output disabled; the send loop's first
                    // master-on transition re-enables it. Starting as "run" skipped that command.
                    _masterStopped = true;
                    _oversizeBlocked = false;
                    LaserPlugDiscovery.SetConnectedDevice("LaserCube", address);
                    SetStatus($"Connected to {address}", IStatusProvider.StatusLevel.Success);

                    // A failed feedback receive path must end the session: sending on with stale
                    // flow-control data can overrun the ring. Whichever loop ends first cancels
                    // the other, then its exception bubbles to the reconnect loop.
                    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var receiveTask = Task.Run(() => ReceiveLoopAsync(commandSocket, dataSocket, address, sessionCts.Token), sessionCts.Token);
                    var sendTask = SendLoopAsync(address, sessionCts.Token);
                    var finished = await Task.WhenAny(sendTask, receiveTask);
                    if (ReferenceEquals(finished, receiveTask))
                    {
                        await receiveTask;
                        throw new IOException("LaserCube feedback receive loop ended");
                    }

                    sessionCts.Cancel();
                    try { await receiveTask; }
                    catch (OperationCanceledException) { }
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e) when (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    CloseQuietly(commandSocket);
                    CloseQuietly(dataSocket);
                    _isConnected = false;
                    if (attempt == 1)
                        Log.Warning($"LaserCube stream: connection to {address} failed - {e.Message}");
                }

                try
                {
                    await Task.Delay(ConnectRetryDelayMs, token);
                }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>
        /// The session opener, the reference client's sequence: output off, ring cleared, buffer
        /// replies enabled, status requested. The rate command follows immediately, so playback
        /// paces by the plug's scan rate from the first fed sample.
        /// </summary>
        private void OpenSession(Socket commandSocket, string address)
        {
            var remote = new IPEndPoint(IPAddress.Parse(address), LaserCubeProtocol.CommandPort);
            commandSocket.SendTo(LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.SetOutput, false), remote);
            commandSocket.SendTo(LaserCubeProtocol.BuildSingle(LaserCubeProtocol.ClearRingBuffer), remote);
            commandSocket.SendTo(LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.EnableBufferReplies, true), remote);
            commandSocket.SendTo(LaserCubeProtocol.BuildSingle(LaserCubeProtocol.GetFullInfo), remote);
            commandSocket.SendTo(LaserCubeProtocol.BuildSetRate((uint)_scanRate), remote);
            _rateCommandPending = false;
        }

        /// <summary>The plug's address, or the first scanned cube when empty (zero-touch).</summary>
        private string ResolveAddress()
        {
            if (!string.IsNullOrWhiteSpace(_plug.Address))
                return _plug.Address;

            try
            {
                var cubes = LaserPlugDiscovery.LaserCubes;
                if (_autoSelectedIp == null
                    || cubes.All(c => !string.Equals(c.Ip, _autoSelectedIp, StringComparison.OrdinalIgnoreCase)))
                {
                    var first = cubes.FirstOrDefault();
                    var picked = first?.Ip;
                    if (!string.IsNullOrWhiteSpace(picked) && picked != _autoSelectedIp)
                    {
                        _autoSelectedIp = picked;
                        Log.Debug($"LaserCube stream: auto-selected cube at {_autoSelectedIp}");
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

        /// <summary>A plug left empty streams to the first scanned cube; the plug card then writes
        /// that cube's address into the plug, which is the connection the stream has.</summary>
        private bool IsAutoSelectedDevice(string address)
        {
            return _plugAddress.Length == 0
                   && address.Length > 0
                   && (address == _autoSelectedIp || address == _lastConnectIp);
        }

        /// <summary>
        /// The command and data sockets. The reference client binds the protocol's local ports
        /// (45457/45458); when another process on this machine already owns them (a second editor
        /// instance, LaserOS itself) an ephemeral port keeps the session alive - the device replies
        /// to the packets' source port either way.
        /// </summary>
        private static Socket CreateSocket(string localAddress, int preferredLocalPort)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { socket.SendBufferSize = SocketBufferSize; }
            catch { /* default buffer size is fine */ }
            try { socket.ReceiveBufferSize = SocketBufferSize; }
            catch { /* default buffer size is fine */ }

            var bindAddress = IPAddress.Any;
            if (IPAddress.TryParse(localAddress, out var pinned) && !pinned.Equals(IPAddress.Any))
                bindAddress = pinned;

            foreach (var port in new[] { preferredLocalPort, 0 })
            {
                try
                {
                    socket.Bind(new IPEndPoint(bindAddress, port));
                    return socket;
                }
                catch (SocketException)
                {
                    // Port owned by another process - retry ephemeral; a pinned interface that
                    // cannot bind falls back to any interface on the same ladder.
                    if (port == 0 && bindAddress.Equals(IPAddress.Any))
                        throw;

                    if (!bindAddress.Equals(IPAddress.Any))
                    {
                        bindAddress = IPAddress.Any;
                        continue;
                    }
                }
            }

            throw new SocketException((int)SocketError.AddressAlreadyInUse);
        }

        private static void CloseQuietly(Socket? socket)
        {
            if (socket == null)
                return;

            try { socket.Close(); }
            catch { /* already dead */ }
        }

        /// <summary>
        /// Drains both sockets for the session: full status payloads and buffer-free replies
        /// refresh the flow-control estimate; anything else is ignored. Exits on cancellation or
        /// a socket fault, which the connection loop treats as the session's end.
        /// </summary>
        private async Task ReceiveLoopAsync(Socket commandSocket, Socket dataSocket, string address, CancellationToken token)
        {
            var commandTask = Task.Run(() => DrainSocketAsync(commandSocket, address, token), token);
            var dataTask = Task.Run(() => DrainSocketAsync(dataSocket, address, token), token);
            await Task.WhenAll(commandTask, dataTask).ConfigureAwait(false);
        }

        private async Task DrainSocketAsync(Socket socket, string address, CancellationToken token)
        {
            var buffer = new byte[128];
            var remote = new IPEndPoint(IPAddress.Parse(address), 0);
            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                int length;
                try
                {
                    length = socket.Receive(buffer);
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    // Windows surfaces ICMP port-unreachable from a probe as ConnectionReset:
                    // ignore, the next receive retries.
                    continue;
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.Interrupted)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (length <= 0)
                    continue;

                var response = buffer.AsSpan(0, length);
                if (LaserCubeProtocol.TryParseStatus(response, out var status) && status != null)
                {
                    lock (_flowLock)
                    {
                        // The report is the receiver's current free space. Samples accepted but
                        // not yet on the wire are still ours to consume from it.
                        _estimatedFree = Math.Max(0, status.ReceiveBufferFree - _queuedNotSent);
                    }
                }
                else if (LaserCubeProtocol.TryParseBufferFree(response, out var free))
                {
                    lock (_flowLock)
                    {
                        _estimatedFree = Math.Max(0, free - _queuedNotSent);
                    }

                    SignalFeedback();
                }
            }
        }

        private readonly object _flowLock = new();

        private void SignalFeedback()
        {
            _lastFeedbackTicks = Environment.TickCount64;
            _feedbackEvent.Set();
        }

        private readonly ManualResetEventSlim _feedbackEvent = new(false);
        private long _lastFeedbackTicks;

        /// <summary>
        /// Streams queued frames into the cube's ring buffer and keeps feeding repeats of the last
        /// one while the flow control allows: fresh frames first, blanked repeats past the frame
        /// watchdog, and a dark approach leading every fed copy so the ring's wrap stays beam-off.
        /// </summary>
        private async Task SendLoopAsync(string address, CancellationToken token)
        {
            var consecutiveErrors = 0;
            var lastRepeatTicks = 0L;
            var exitX = 0;
            var exitY = 0;
            var remoteData = new IPEndPoint(IPAddress.Parse(address), LaserCubeProtocol.DataPort);
            var remoteCommand = new IPEndPoint(IPAddress.Parse(address), LaserCubeProtocol.CommandPort);

            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                var now = Environment.TickCount64;

                if (_oversizeBlocked)
                {
                    // Stay output-off until a frame that fits is queued. Leave the ring untouched:
                    // re-enabling first would only flash the previous content.
                    if (_pointQueue.TryPeek(out var pending) && pending.Length <= MaxFramePoints)
                        _oversizeBlocked = false;
                    else
                    {
                        try { await Task.Delay(2, token); }
                        catch (OperationCanceledException) { return; }
                        continue;
                    }
                }

                if (_rateCommandPending)
                {
                    try
                    {
                        SendCommand(remoteCommand, LaserCubeProtocol.BuildSetRate((uint)_scanRate));
                        _rateCommandPending = false;
                    }
                    catch (Exception e)
                    {
                        SetStatus($"Scan rate update failed: {e.Message}", IStatusProvider.StatusLevel.Warning);
                    }
                }

                var effectiveMasterOff = !LaserMasterEnable.Enabled;
                if (effectiveMasterOff != _masterStopped)
                {
                    _masterStopped = effectiveMasterOff;
                    if (effectiveMasterOff)
                    {
                        // Output off is the cube's hard kill: the scanners stop at the ring's play
                        // position, the session stays up, and nothing lit can leave the device.
                        _pointQueue.Clear();
                        SetLastFrame(null);
                        _burstPackets.Clear();
                        _burstSampleCounts.Clear();
                        _burstPacketsQueued = 0;
                        _queuedNotSent = 0;
                        try
                        {
                            SendCommand(remoteCommand, LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.SetOutput, false));
                            SetStatus("Laser master off - cube output disabled", IStatusProvider.StatusLevel.Notice);
                        }
                        catch (Exception e)
                        {
                            SetStatus($"Master off, command failed: {e.Message}", IStatusProvider.StatusLevel.Warning);
                        }
                    }
                    else
                    {
                        // Master came back: reset the ring (it holds a stale queue) and re-enable
                        // output; the scanners are wherever playback stopped - ramp from there.
                        exitX = 0;
                        exitY = 0;
                        try
                        {
                            SendCommand(remoteCommand, LaserCubeProtocol.BuildSingle(LaserCubeProtocol.ClearRingBuffer));
                            SendCommand(remoteCommand, LaserCubeProtocol.BuildSetRate((uint)_scanRate));
                            SendCommand(remoteCommand, LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.SetOutput, true));
                        }
                        catch (Exception e)
                        {
                            SetStatus($"Master on, command failed: {e.Message}", IStatusProvider.StatusLevel.Warning);
                        }
                    }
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
                        Log.Warning("LaserCube stream: frame watchdog - no new frames, blanking output");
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

                // Galvo safety: every fed copy becomes part of the ring's continuous stream, so
                // each copy leads with the dark ramp from the previous copy's exit point.
                var rawFrame = frame;
                frame = PrependDarkApproach(frame, exitX, exitY, ref _approachScratch);

                try
                {
                    var outcome = FeedFrame(remoteData, remoteCommand, frame);
                    if (outcome == LaserCubeSendOutcome.Accepted)
                    {
                        consecutiveErrors = 0;
                        exitX = rawFrame[^1].X;
                        exitY = rawFrame[^1].Y;
                        if (rawFrame != _blankScratch && rawFrame != _approachScratch)
                            SetLastFrame(rawFrame);
                        if (_status.Level != IStatusProvider.StatusLevel.Success && !_watchdogBlanked)
                            SetStatus("Streaming", IStatusProvider.StatusLevel.Success);
                    }
                    else if (outcome == LaserCubeSendOutcome.Busy)
                    {
                        // Flow control rejected the frame (ring full): the probe goes out with the
                        // rejection and the frame is retried on a later pass - keep it as the
                        // repeat source, its exit anchors are still the last accepted copy's.
                        if (rawFrame != _blankScratch && rawFrame != _approachScratch)
                            SetLastFrame(rawFrame);

                        lastRepeatTicks = 0;
                    }
                    else
                    {
                        // Nothing was sent because the frame cannot fit. Disable the output and
                        // clear the ring so the previous lit content cannot survive; a later
                        // frame that fits re-enables it.
                        SetLastFrame(null);
                        if (!ReferenceEquals(rawFrame, _blankScratch) && !ReferenceEquals(rawFrame, _approachScratch))
                            _pointQueue.Release(rawFrame);
                        _oversizeBlocked = true;
                        _masterStopped = true;
                        try
                        {
                            SendCommand(remoteCommand, LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.SetOutput, false));
                            SendCommand(remoteCommand, LaserCubeProtocol.BuildSingle(LaserCubeProtocol.ClearRingBuffer));
                        }
                        catch (Exception e)
                        {
                            SetStatus($"Oversize blanking failed: {e.Message}", IStatusProvider.StatusLevel.Error);
                        }

                        Log.Warning($"LaserCube stream: frame with {rawFrame.Length} points is too large for the cube's buffer - output blanked. Reduce the point count.");
                        SetStatus("Frame too large for the LaserCube - output blanked, reduce point count", IStatusProvider.StatusLevel.Warning);
                        lastRepeatTicks = 0;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    if (!ReferenceEquals(rawFrame, _lastFrame)
                        && !ReferenceEquals(rawFrame, _blankScratch)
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

        private void SendCommand(IPEndPoint remoteCommand, byte[] command)
        {
            _commandSocket?.SendTo(command, remoteCommand);
        }

        private void SetLastFrame(LaserPoint[]? frame)
        {
            var previous = _lastFrame;
            _lastFrame = frame;
            if (!ReferenceEquals(previous, frame))
                _pointQueue.Release(previous);
        }

        /// <summary>
        /// Flow control first (the reference's accept rule: free space must pass the headroom
        /// after the whole frame), then the samples are converted, split into data packets and
        /// sent as bursts of at most 20 packets with a recovery pause between bursts.
        /// </summary>
        private LaserCubeSendOutcome FeedFrame(IPEndPoint remoteData, IPEndPoint remoteCommand, LaserPoint[] frame)
        {
            var sampleCount = frame.Length;
            if (sampleCount == 0)
                return LaserCubeSendOutcome.Accepted;

            // An oversized frame cannot fit the flow control's headroom at all. The caller turns
            // the output off instead of leaving the previous lit ring playing.
            if (sampleCount > MaxFramePoints)
                return LaserCubeSendOutcome.OverBudget;

            lock (_flowLock)
            {
                if (_estimatedFree - sampleCount < LaserCubeProtocol.MinimumBufferFree)
                {
                    // Not enough reported space: ask the device for a fresh reading; the frame is
                    // retried on a later pass.
                    SendCommand(remoteCommand, LaserCubeProtocol.BuildSingle(LaserCubeProtocol.GetBufferFree));
                    return LaserCubeSendOutcome.Busy;
                }

                // Reserve the report's free space for this frame. Flush only retires the "not on
                // the wire yet" portion; the free-space reservation stays consumed until the
                // device reports a new value.
                _queuedNotSent += sampleCount;
                _estimatedFree -= sampleCount;
            }

            ConvertSamples(frame);

            var offset = 0;
            while (offset < sampleCount)
            {
                var count = Math.Min(LaserCubeProtocol.MaxPointsPerPacket, sampleCount - offset);
                _burstPackets.Add(LaserCubeProtocol.BuildDataPacket(_samples(), offset, count, _messageSequence, _frameSequence));
                _burstSampleCounts.Add(count);
                _burstPacketsQueued++;
                unchecked { _messageSequence++; }
                offset += count;

                if (_burstPacketsQueued >= LaserCubeProtocol.MaxPacketsPerBurst || offset >= sampleCount)
                    FlushBurst(remoteData);
            }

            return LaserCubeSendOutcome.Accepted;
        }

        /** The converted samples, valid until the next ConvertSamples call. */
        private ReadOnlySpan<(ushort X, ushort Y, ushort R, ushort G, ushort B)> _samples() => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_sampleScratch);

        private void FlushBurst(IPEndPoint remoteData)
        {
            foreach (var packet in _burstPackets)
            {
                _dataSocket?.SendTo(packet, remoteData);
            }

            var sentSamples = 0;
            for (var i = 0; i < _burstSampleCounts.Count; i++)
                sentSamples += _burstSampleCounts[i];
            lock (_flowLock)
            {
                _queuedNotSent = Math.Max(0, _queuedNotSent - sentSamples);
            }

            unchecked { _frameSequence++; }
            _burstPackets.Clear();
            _burstSampleCounts.Clear();
            _burstPacketsQueued = 0;

            // The reference waits for a buffer reply (or the fixed recovery delay) between bursts,
            // so the device's receive path can drain what just arrived.
            _feedbackEvent.Reset();
            _feedbackEvent.Wait(LaserCubeProtocol.BurstRecoveryDelayMs);
        }

        /// <summary>Final audit pass: blanks zero-intensity points, scales the colors by the
        /// brightness ceiling, applies the channel order and converts into the cube's 12-bit
        /// unsigned sample range - into a scratch list the packet builder reads.</summary>
        private void ConvertSamples(LaserPoint[] points)
        {
            _sampleScratch.Clear();
            _sampleScratch.EnsureCapacity(points.Length);

            var scale = _maxBrightness;
            var swap = _swapColorChannels;
            for (var i = 0; i < points.Length; i++)
            {
                var p = points[i];
                if (p.I <= 0)
                    p = LaserPoint.CreateBlanked(p.X, p.Y); // dark on every projector, also those that ignore I

                // ILDA-style 16-bit signed field (TiXL's LaserPoint) onto the cube's 12-bit
                // unsigned one: offset by half range, take the high 12 bits. Colors shrink the
                // same way after the brightness ceiling.
                var x = (Math.Clamp(p.X, short.MinValue, short.MaxValue) + 32768) >> 4;
                var y = (Math.Clamp(p.Y, short.MinValue, short.MaxValue) + 32768) >> 4;
                var r = (int)(Math.Clamp((int)MathF.Round(Math.Max(swap ? p.B : p.R, 0) * scale), 0, 65535) >> 4);
                var g = (int)(Math.Clamp((int)MathF.Round(Math.Max(p.G, 0) * scale), 0, 65535) >> 4);
                var b = (int)(Math.Clamp((int)MathF.Round(Math.Max(swap ? p.R : p.B, 0) * scale), 0, 65535) >> 4);
                _sampleScratch.Add(((ushort)x, (ushort)y, (ushort)r, (ushort)g, (ushort)b));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // The send/receive loops may still be inside a Wait when teardown cancels them;
            // disposing the event here could race that wait. The stream object is collected
            // with its event once those loops have left.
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
