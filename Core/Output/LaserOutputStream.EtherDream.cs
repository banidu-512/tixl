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
using T3.Core.Output.Libera;


namespace T3.Core.Output;

public sealed partial class LaserOutputStream : IDisposable
{
    #region EtherDream transport
    /// <summary>
    /// Streams to an Ether Dream DAC over TCP, lifted from the former [EtherDreamOutput] operator.
    /// The unkillable rules of the send loop carry over unchanged: StreamPoints is only called once
    /// a status poll confirmed buffer room (a full buffer blocks inside the library's socket lock
    /// forever when the engine has halted), that room is computed from the SAME capacity the
    /// library was constructed with (otherwise the two disagree and a healthy link looks stalled),
    /// and a halted engine is recovered IN PLACE (Prepare discards the stuck queue; reconnect churn
    /// is what wedges this DAC's firmware).
    /// </summary>
    private sealed class EtherDreamStream : IStream
    {
        public EtherDreamStream(LaserPlug plug)
        {
            _plug = plug;
            var device = plug.EtherDreamSettings;
            _scanRate = NormalizeScanRate(device.ScanRate);
            _plugAddress = plug.Address ?? string.Empty;
            _maxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _swapColorChannels = device.SwapColorChannels;

            // The plug picker lists DACs while a stream runs: a connected DAC stops its
            // discovery broadcasts, so start the shared listener with the stream.
            LaserPlugDiscovery.EnsureEtherDreamDiscovery();

            StartConnection();
        }

        private readonly LaserPlug _plug;
        private readonly string _plugAddress;

        /** Read per chunk by the send loop, so a settings edit applies without a reconnect. */
        private volatile int _scanRate;
        private volatile int _probePps;
        private volatile float _maxBrightness;
        private volatile bool _swapColorChannels;

        /** Library instances / connection state */
        private Dac? _dac;
        private CancellationTokenSource? _connectionCts;
        private Task? _connectionTask;
        private readonly LaserFrameScheduler _scheduler = new();
        private readonly List<LaserPoint> _chunk = new(4096);
        private const int SessionApproachPoints = 6;   // dark ramp from park into the first frame

        /** Timing / retry tuning (operator-proven values) */
        private const int SendRetryDelayMs = 250;
        private const int WarmupRetryDelayMs = 500;
        private const int MaxWarmupRetries = 120;      // ~60s for the light engine to become ready
        private const int MaxConsecutiveSendErrors = 5;
        private const int SendStallTimeoutMs = 3000;   // StreamPoints spins on a full, stopped buffer — abandon and reconnect
        private const int PlaybackStallDelayMs = 400;  // not-playing for this long while streaming → explicit re-begin
        private const int RebeginMinIntervalMs = 1000;
        private const int PendingDisposeWaitMs = 2000; // bounded wait for a previous session's socket to close
        private const int MaxQueuedFrames = 2;
        private const int MinQueuedPointBudget = 4096;
        private const int MinChunkPoints = 32;
        private const int DiscoveryPollDelayMs = 500;

        public bool IsConnected => _isConnected;
        public IStatusProvider.StatusLevel StatusLevel => _status.Level;
        public string StatusMessage => _status.Message;

        /// <summary>
        /// Only the device address needs a new connection. Closing a session mid-write leaves the DAC's
        /// firmware holding a stale full buffer until it is power-cycled, so everything else is applied
        /// to the running stream here: scan rate, brightness ceiling and channel order are read per
        /// chunk, and the interface is not used by this transport at all.
        /// </summary>
        public void ApplyLiveSettings(LaserPlug plug)
        {
            var device = plug.EtherDreamSettings;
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

            return null;
        }

        /// <summary>A plug left empty streams to the first discovered DAC; the setup card then writes that
        /// DAC's address into the plug, which is the connection the stream already has.</summary>
        private bool IsAutoSelectedDevice(string address)
        {
            return _plugAddress.Length == 0
                   && address.Length > 0
                   && (address == _autoSelectedIp || address == _lastConnectIp);
        }

        public void SubmitFrame(in LaserFrame frame)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame.Count <= 0)
                return;

            // A frame after a session start or a master re-arm leads beam-off: the travel from
            // the parked scanners to its first point must not streak. Inter-frame seams are the
            // scheduler's job (it inserts a dark cubic ramp whenever two frames are far apart).
            var approach = _needsDarkApproach ? SessionApproachPoints : 0;
            var copy = new LaserPoint[frame.Count + approach];
            if (approach > 0)
            {
                var first = frame.Points[0];
                for (var i = 0; i < approach; i++)
                {
                    var t = (i + 1) / (float)approach;
                    copy[i] = LaserPoint.CreateBlanked((int)MathF.Round(first.X * t), (int)MathF.Round(first.Y * t));
                }

                _needsDarkApproach = false;
            }

            Array.Copy(frame.Points, 0, copy, approach, frame.Count);

            Interlocked.Exchange(ref _lastEnqueueTimestamp, Environment.TickCount64);
            _watchdogBlanked = false;

            // Bound the backlog to about two frames: a slow DAC must not let the render thread
            // grow an ever-older queue (the previous transport dropped the oldest frame at two).
            var budget = Math.Max(MinQueuedPointBudget, copy.Length * 2);
            _scheduler.TryEnqueueFrame(new LaserScheduledFrame(copy, copy.Length), budget);
        }

        /// <summary>
        /// Drops queued content and lets the scheduler feed dark centre points while the queue is
        /// empty. Queueing a one-point dark frame (the facade's default) let blank submissions pile
        /// up in the scheduler: each is a normal frame that must play through before the content
        /// behind it, so a burst of "nothing to draw" pumps parked the beam dark for seconds.
        /// </summary>
        public void SubmitBlank()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _scheduler.Reset();
            _needsDarkApproach = true;
        }

        private void StartConnection()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            TearDown();
            _scheduler.Reset();

            var cts = new CancellationTokenSource();
            _connectionCts = cts;
            var token = cts.Token;
            _connectionTask = Task.Run(async () =>
                            {
                                try
                                {
                                    // A plug without an address connects to the first DAC discovery
                                    // reports - the listener starts together with this stream, so
                                    // wait for its first announcement instead of giving up.
                                    var address = ResolveAddress();
                                    while (string.IsNullOrWhiteSpace(address))
                                    {
                                        SetStatus("No DAC address (discovering...)", IStatusProvider.StatusLevel.Notice);
                                        await Task.Delay(DiscoveryPollDelayMs, token);
                                        address = ResolveAddress();
                                    }

                                    await ConnectionLoopAsync(address, token);
                                }
                                catch (OperationCanceledException)
                                {
                                    // Torn down while still waiting for discovery
                                }
                                finally
                                {
                                    // The loop owns the CTS; by the time we get here cancellation was
                                    // already processed, so disposing cannot race with Task.Delay registrations
                                    cts.Dispose();
                                }
                            });
        }

        /// <summary>The plug's address, or the first discovered DAC when empty (zero-touch).</summary>
        private string ResolveAddress()
        {
            if (!string.IsNullOrWhiteSpace(_plug.Address))
                return _plug.Address;

            try
            {
                if (_autoSelectedIp == null || !DeviceDiscovery.DiscoveredDevices.ContainsKey(_autoSelectedIp))
                {
                    var first = DeviceDiscovery.DiscoveredDevices.Values.FirstOrDefault();
                    var picked = first.Ip;
                    if (!string.IsNullOrWhiteSpace(picked) && picked != _autoSelectedIp)
                    {
                        _autoSelectedIp = picked;
                        Log.Debug($"EtherDream stream: auto-selected DAC at {_autoSelectedIp}");
                    }
                }

                return _autoSelectedIp ?? string.Empty;
            }
            catch
            {
                // The discovery loop mutates the dictionary concurrently - a transient
                // race just skips this frame's auto-pick
                return _autoSelectedIp ?? string.Empty;
            }
        }

        private volatile string? _autoSelectedIp;

        /// <summary>
        /// Teardowns in flight, keyed by DAC address. The socket close runs on the thread pool
        /// because it can block on the library's socket lock while an abandoned send unwinds;
        /// without the gate a stream rebuilt onto the same DAC would dial it while the old
        /// session still holds it, and the old session's Stop could halt the new show.
        /// </summary>
        private static readonly ConcurrentDictionary<string, Task> PendingDisposals = new(StringComparer.OrdinalIgnoreCase);

        private static async Task WaitForPreviousSessionAsync(string ipAddress, CancellationToken token)
        {
            if (!PendingDisposals.TryGetValue(ipAddress, out var pending))
                return;

            // Bounded: a teardown stuck on a dead socket must not keep the laser dark.
            await Task.WhenAny(pending, Task.Delay(PendingDisposeWaitMs, token));
            token.ThrowIfCancellationRequested();
        }

        /// <summary>The discovery entry for an address, if the listener heard the DAC while it was idle.</summary>
        private static bool TryGetDiscoveredDevice(string ipAddress, out DacDto device)
        {
            device = default;
            try
            {
                return DeviceDiscovery.DiscoveredDevices.TryGetValue(ipAddress, out device);
            }
            catch
            {
                // The discovery loop mutates the table concurrently
                return false;
            }
        }

        private void TearDown()
        {
            var cts = Interlocked.Exchange(ref _connectionCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            // Give the send loop a bounded chance to leave before its Dac is disposed; otherwise
            // it can call Stop/Ping/StreamPoints on a disposed library object while the teardown
            // task runs. Cancellation aborts its waits, so this is normally milliseconds.
            var connectionTask = Interlocked.Exchange(ref _connectionTask, null);
            if (connectionTask is { IsCompleted: false })
            {
                try { connectionTask.Wait(500); }
                catch { /* the loop's own catch handles its failure */ }
            }

            var dac = Interlocked.Exchange(ref _dac, null);
            if (dac != null)
            {
                var ip = _lastConnectIp ?? string.Empty;
                var disposal = Task.Run(() =>
                                            {
                                                try { DisposeDacQuietly(dac); }
                                                catch { }
                                            });

                // A new stream to the same DAC must wait for this teardown: the device serves one
                // host at a time, and the stop below would otherwise land on the new session.
                if (ip.Length > 0)
                {
                    PendingDisposals[ip] = disposal;
                    _ = disposal.ContinueWith(_ =>
                    {
                        if (PendingDisposals.TryGetValue(ip, out var current) && ReferenceEquals(current, disposal))
                            PendingDisposals.TryRemove(ip, out var removed);
                    }, TaskContinuationOptions.ExecuteSynchronously);
                }

                LaserPlugDiscovery.ClearConnectedDevice(ip);
            }

            _isConnected = false;
            _isPlaying = false;
            _scheduler.Reset();
            _chunk.Clear();
            _needsDarkApproach = true;
        }

        /// <summary>
        /// A session that ended while its queue was still full greets the next connect with points
        /// on an idle engine - a Stop (our own <see cref="DisposeDacQuietly"/> among them) leaves
        /// them in place. Prepare is the protocol's own reset: it discards the queue, so the stream
        /// starts empty instead of waiting for the send loop's in-place recovery at every reconnect.
        /// </summary>
        private static void DiscardStalePoints(Dac dac, DacStatusDto status, string ipAddress)
        {
            if (status.BufferFullness == 0 || status.PlayBackState == PlayBackEngineState.Playing)
                return;

            try
            {
                // 'p' is only accepted from Idle; a session that stopped after a begin reports
                // Prepared, where a Stop is the valid step back to Idle first.
                if (status.PlayBackState != PlayBackEngineState.Idle)
                    dac.Stop();

                var ack = DacResponse.ParseAckCode(dac.Prepare().Response);
                Log.Debug($"EtherDream stream: discarded {status.BufferFullness} stale points at {ipAddress} ({ack})");
            }
            catch (Exception e)
            {
                // The send loop's in-place recovery still covers a failed clear
                Log.Debug($"EtherDream stream: clearing stale points at {ipAddress} failed - {e.Message}");
            }
        }

        /// <summary>
        /// Runs on a background thread because the Dac constructor performs a blocking TCP connect
        /// that can stall for seconds when the device is unreachable. Retries until cancelled with
        /// progressive backoff 1s → 30s — hammering an unreachable or just-rebooted DAC with fixed
        /// fast retries is exactly the churn that wedges its firmware.
        /// </summary>
        private async Task ConnectionLoopAsync(string ipAddress, CancellationToken token)
        {
            var attempt = 0;

            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                attempt++;
                Dac? dac = null;
                var connectedAtUtc = DateTime.UtcNow;
                try
                {
                    SetStatus(attempt == 1
                                  ? $"Connecting to {ipAddress}..."
                                  : $"Connecting to {ipAddress} (attempt {attempt})...", IStatusProvider.StatusLevel.Notice);

                    await WaitForPreviousSessionAsync(ipAddress, token);

                    var discovered = TryGetDiscoveredDevice(ipAddress, out var device);
                    var capacity = ResolveBufferCapacity(discovered ? device.Identity.BufferCapacity : (ushort)0);
                    var maxPointRate = discovered ? device.Identity.MaxPointRate : 0u;

                    dac = new Dac(ipAddress, capacity, maxPointRate);
                    if (token.IsCancellationRequested)
                    {
                        DisposeDacQuietly(dac);
                        return;
                    }

                    try
                    {
                        var helloStatus = dac.Ping().DacStatus;

                        // The status reports the fill level but never the capacity. A DAC that
                        // discovery never heard (a connected device stops broadcasting) leaves the
                        // library on its default 1799-point assumption - its own fullness is the
                        // proof that the buffer is bigger, and the number to pace against.
                        var observedFullness = helloStatus.BufferFullness;
                        var resolved = ResolveBufferCapacity(capacity, observedFullness);
                        if (resolved != capacity)
                        {
                            DisposeDacQuietly(dac);
                            dac = new Dac(ipAddress, resolved, maxPointRate);
                            helloStatus = dac.Ping().DacStatus;
                            Log.Debug($"EtherDream stream: DAC at {ipAddress} reported {observedFullness} buffered points - "
                                      + $"using {resolved} as its buffer capacity instead of {capacity}");
                        }

                        DiscardStalePoints(dac, helloStatus, ipAddress);
                    }
                    catch { /* the normal send path reports connection failures */ }

                    // A stale Dac can still raise events after a reconnect; only the current
                    // session may write this stream's shared playback state.
                    dac.StatusUpdated += (ack, play, light, fullness) =>
                                         {
                                             if (ReferenceEquals(Volatile.Read(ref _dac), dac))
                                                 HandleStatusUpdate(ack, play, light, fullness);
                                         };
                    dac.DeviceConnected += () =>
                                           {
                                               if (ReferenceEquals(Volatile.Read(ref _dac), dac))
                                                   HandleConnectionStateChanged(true);
                                           };
                    dac.DeviceDisconnected += () =>
                                              {
                                                  if (ReferenceEquals(Volatile.Read(ref _dac), dac))
                                                      HandleConnectionStateChanged(false);
                                              };
                    dac.SafetyFaultDetected += reason =>
                           {
                               if (ReferenceEquals(Volatile.Read(ref _dac), dac))
                                   ReportSafetyFault(reason);
                           };

                    // A connected DAC stops its discovery broadcasts — report it so the plug picker
                    // can still offer the device a show is streaming to.
                    LaserPlugDiscovery.SetConnectedDevice("Ether Dream", ipAddress);

                    _dac = dac;
                    _lastConnectIp = ipAddress;

                    // TearDown cancels before it takes _dac, so a teardown that ran during the
                    // hello above missed this DAC - release it here or its session stays open.
                    if (token.IsCancellationRequested)
                    {
                        if (Interlocked.CompareExchange(ref _dac, null, dac) == dac)
                        {
                            DisposeDacQuietly(dac);
                            LaserPlugDiscovery.ClearConnectedDevice(ipAddress);
                        }

                        return;
                    }

                    _isConnected = true;
                    _killedSocket = false;
                    // Arm the stall watchdog from connect time: the light engine NACKs prepare/begin
                    // for a moment while warming up, and a kick fired from stale (default) timestamps
                    // would flag that normal warmup as a stall on the very first send.
                    Interlocked.Exchange(ref _lastPlayingUtcTicks, DateTime.UtcNow.Ticks);
                    SetStatus($"Connected to {ipAddress}", IStatusProvider.StatusLevel.Success);

                    // Runs until cancelled or until a fatal error is thrown
                    await SendLoopAsync(dac, token);
                    return;
                }
                catch (OperationCanceledException)
                {
                    DisposeDacQuietly(dac);
                    return;
                }
                catch (Exception e)
                {
                    DisposeDacQuietly(dac);
                    _isConnected = false;

                    if (token.IsCancellationRequested)
                        return;

                    SetStatus($"Connection lost: {e.Message} - retrying...", IStatusProvider.StatusLevel.Warning);

                    // Name every dropped session, not only the first failed connect: the next
                    // connect reports the stale full queue this drop left behind, and without a
                    // line here the log only ever shows that symptom.
                    var heldFor = DateTime.UtcNow - connectedAtUtc;
                    if (heldFor > TimeSpan.FromSeconds(30))
                    {
                        Log.Warning($"EtherDream stream: connection to {ipAddress} dropped after {heldFor.TotalSeconds:0}s - "
                                    + $"{e.GetType().Name}: {e.Message}");
                    }
                    else if (attempt == 1)
                    {
                        Log.Warning($"EtherDream stream: connection to {ipAddress} failed - {e.Message}");
                    }
                    else
                    {
                        Log.Debug($"EtherDream stream: connection to {ipAddress} attempt {attempt} failed - {e.Message}");
                    }

                    // A connection that held for a while earns a fresh ladder - it served the
                    // show and its death is a new incident, not more of the same failure.
                    if (DateTime.UtcNow - connectedAtUtc > TimeSpan.FromSeconds(30))
                        attempt = 1;
                }

                var backoffMs = (int)Math.Min(1000L << Math.Min(attempt - 1, 5), 30_000);
                try
                {
                    await Task.Delay(backoffMs, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Streams queued points to the DAC under two unkillable rules. (1) StreamPoints is only
        /// called once a status poll confirmed the DAC actually has buffer room - a full buffer
        /// blocks inside the library's socket lock forever when the engine has halted. (2) A
        /// halted engine is recovered IN PLACE: Prepare() discards the stuck queue and the next
        /// send re-runs the library's p→d→b session.
        /// </summary>
        private async Task SendLoopAsync(Dac dac, CancellationToken token)
        {
            var consecutiveErrors = 0;
            var warmupRetries = 0;

            // The same capacity the library paces its own sends against. Growing it from observed
            // fullness (as an earlier version did) made the two disagree: the stream then handed
            // StreamPoints chunks the library considered too big for the buffer, and it pinged
            // inside its socket lock until the send watchdog recycled a healthy connection.
            var capacity = dac.BufferCapacity > 0 ? (int)dac.BufferCapacity : DefaultBufferCapacity;

            var recoverEscalation = 0;              // 0 = soft Prepare, 1+ = full Stop+ClearEStop+Prepare
            var lastRecoverUtc = DateTime.MinValue; // rate-limits the in-place recovery
            var lastPingUtc = DateTime.MinValue;
            var pingFailures = 0;

            // Every call is a NEW DAC session: the firmware starts from an empty buffer with the
            // scanners parked, so nothing carried over from the previous connection is valid. An
            // in-flight frame would continue at its mid-frame offset - the first chunk opens the
            // beam on whatever point that is, one lit maximal jump away from park. Forget the
            // partial frame and the loop frame its approach would ramp from, so the next frame
            // starts with a dark approach from center (the same state a fresh stream has).
            ResetSessionStreamingState();

            // Seed the buffer state from the device before the first send: after a connect that
            // found (or failed to clear) a full queue, a zero fullness would compute room the
            // device does not have.
            PollDac(dac, ref lastPingUtc, ref pingFailures);

            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                if (_isPlaying)
                    recoverEscalation = 0;

                // Master off: STOP the DAC. Streaming a blanked copy of the last frame keeps the
                // scanners sweeping the geometry with zeroed colors - correct for ILDA-compliant
                // blanking, but a projector that emits on zero-color points keeps drawing. The
                // stop command halts playback outright (light source off, engine idle) while the
                // TCP session stays warm, so re-enabling the master resumes within one poll.
                var masterOff = !LaserMasterEnable.Enabled;
                if (masterOff)
                {
                    _scheduler.Reset();
                    _chunk.Clear();
                    _needsDarkApproach = true;

                    if (!_masterStopped)
                    {
                        _masterStopped = true;
                        try
                        {
                            dac.Stop();
                            SetStatus("Laser master off - DAC stopped", IStatusProvider.StatusLevel.Notice);
                        }
                        catch (Exception e)
                        {
                            // A dead stop command takes the normal error ladder; the state below
                            // still skips streaming, so nothing lit can leave this stream.
                            SetStatus($"Master off, stop failed: {e.Message}", IStatusProvider.StatusLevel.Warning);
                        }
                    }

                    // Hold: heartbeat only, no points out. The 5 ms idle poll also detects a
                    // dead link so the connection loop can rebuild it while disabled.
                    PollDac(dac, ref lastPingUtc, ref pingFailures);
                    try { await Task.Delay(5, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                if (_masterStopped)
                {
                    // Master came back: reset the engine's state machine so the send path's
                    // own prepare/begin cycle starts a clean session.
                    _masterStopped = false;

                    // The operator re-armed: this is the one place an E-stop is cleared. A cause
                    // that is still present makes the device report E-stop again, which disarms
                    // the master again (see LatchDeviceEStop).
                    _deviceEStopLatched = false;
                    try
                    {
                        dac.ClearEStop();
                        dac.Prepare();
                    }
                    catch
                    {
                        // The normal send path re-prepares per chunk; a failure here surfaces there.
                    }

                    // The stop left the scanners wherever playback happened to be; the engine now
                    // starts over. Forget the loop frame so the first approach ramps from the park
                    // position instead of from the exit of a frame the scanners never finished.
                    ResetSessionStreamingState();
                }

                // Watchdog: the scheduler loops the last frame until its hold expires, so this only
                // surfaces the transition once; FillPoints starts returning dark frames at the
                // same deadline.
                if (!_watchdogBlanked && WatchdogElapsed(ref _lastEnqueueTimestamp))
                {
                    _watchdogBlanked = true;
                    Log.Warning("EtherDream stream: frame watchdog - no new frames, blanking output");
                    SetStatus("Frame watchdog - no new frames, output blanked", IStatusProvider.StatusLevel.Warning);
                }

                // The library paces against this very number: a fullness above it can only be a
                // transient reading between commands, never extra room to spend.
                var room = capacity - Math.Min(_bufferFullness, capacity);

                // In-place playback recovery: after a halt the engine sits idle while the buffer
                // stays full. Prepare() discards the stuck queue; the chunk sends then re-run the
                // library's own p→d→b session and playback resumes. Gated on a FULL buffer: while
                // there is room, our own chunk sends re-prepare on the fly, and a recovery here
                // would fight the streaming and reset playback every couple of seconds.
                if (!_isPlaying
                    && room < MinChunkPoints
                    && DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastPlayingUtcTicks) > TimeSpan.FromMilliseconds(PlaybackStallDelayMs).Ticks
                    && DateTime.UtcNow - lastRecoverUtc > TimeSpan.FromMilliseconds(RebeginMinIntervalMs))
                {
                    lastRecoverUtc = DateTime.UtcNow;
                    try
                    {
                        if (recoverEscalation == 0)
                        {
                            dac.Prepare();
                        }
                        else
                        {
                            // Soft recovery did not take - reset the DAC's state machine fully.
                            // Never ClearEStop here: an E-stop is released by the operator only.
                            dac.Stop();
                            dac.Prepare();
                        }

                        Log.Warning($"EtherDream stream: playback halt - in-place recovery (level {recoverEscalation}) sent");
                        SetStatus($"Playback halted - recovering (level {recoverEscalation})...", IStatusProvider.StatusLevel.Warning);
                    }
                    catch (Exception e)
                    {
                        Log.Warning($"EtherDream stream: in-place recovery failed - {e.Message} (recycling connection)");
                        throw;
                    }

                    recoverEscalation++;
                    pingFailures = 0;
                    _scheduler.Reset();
                    _chunk.Clear();
                    _needsDarkApproach = true;
                    continue;
                }

                // Chunked streaming: push exactly as many points as the DAC reports room for,
                // in one data command each - the socket lock is held only for milliseconds.
                if (room < MinChunkPoints)
                {
                    PollDac(dac, ref lastPingUtc, ref pingFailures);
                    try { await Task.Delay(2, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                // The scheduler owns ordering, looping, chunking and the dark seam: ask it for
                // exactly the room the DAC reports, and it will hold/blank when content runs out.
                _chunk.Clear();
                var minPoints = Math.Min(MinChunkPoints, room);
                _scheduler.FillPoints(new LaserPointFillRequest(minPoints, room),
                                      (uint)ActiveScanRate,
                                      TimeSpan.FromSeconds(WatchdogTimeoutSec),
                                      _chunk);

                if (_chunk.Count == 0)
                {
                    PollDac(dac, ref lastPingUtc, ref pingFailures);
                    try { await Task.Delay(2, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                var dacPoints = ConvertPoints(_chunk);
                if (LaserTrace.Active && LaserTrace.TakeLine())
                    LogChunkTrace(dacPoints, room);

                try
                {
                    // Each chunk fits the reported room, so this returns after a single data
                    // command. The bounded wait is belt and braces for a socket-level hang; on
                    // timeout the socket is killed (unwinding the abandoned call) and the
                    // connection recycled. Await (not blocking Wait) keeps the send loop off
                    // a thread-pool thread while the library's synchronous call runs.
                    var sendTask = Task.Run(() => dac.StreamPoints(dacPoints, (uint)ActiveScanRate));
                    await sendTask.WaitAsync(TimeSpan.FromMilliseconds(SendStallTimeoutMs), token).ConfigureAwait(false);
                    consecutiveErrors = 0;
                    warmupRetries = 0;
                    pingFailures = 0;

                    // A chunk after a warning (stall, halt recovery) means the show is back - the
                    // status line must not stay on the old warning forever. The frame watchdog's
                    // warning is excluded: it clears when a fresh frame is submitted.
                    if (_status.Level != IStatusProvider.StatusLevel.Success && !_watchdogBlanked)
                        SetStatus("Streaming", IStatusProvider.StatusLevel.Success);
                }
                catch (TimeoutException) when (!token.IsCancellationRequested)
                {
                    // WaitAsync timed out: the library call is abandoned inside the socket
                    // lock. Kill the TCP socket first so that call unwinds, then recycle the
                    // connection - reusing it would deadlock every later command.
                    _killedSocket = true;
                    KillDacSocket(dac);
                    throw;
                }
                catch (InvalidOperationException ex) when (!token.IsCancellationRequested)
                {
                    // Light engine not ready yet - warm-up needs waiting out
                    if (++warmupRetries > MaxWarmupRetries)
                        throw;

                    if (ex.Message.Contains("EmergencyStop"))
                    {
                        LatchDeviceEStop();
                    }
                    else
                    {
                        SetStatus($"Waiting for light engine to become ready ({warmupRetries * WarmupRetryDelayMs / 1000}s)...", IStatusProvider.StatusLevel.Notice);
                    }

                    await Task.Delay(WarmupRetryDelayMs, token);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    consecutiveErrors++;

                    // A timed-out send leaves an abandoned StreamPoints spinning on the library's
                    // socket lock - every later command would deadlock on it. Its socket was
                    // killed, which unwinds that call; recycle the whole connection.
                    if (consecutiveErrors >= MaxConsecutiveSendErrors || _killedSocket)
                        throw;

                    SetStatus($"Connection problems - retrying ({consecutiveErrors}/{MaxConsecutiveSendErrors})...", IStatusProvider.StatusLevel.Warning);
                    await Task.Delay(SendRetryDelayMs, token);
                }
            }
        }

        /// <summary>
        /// Throttled DAC status poll while no points flow (or the buffer is full): refreshes
        /// buffer fullness and playback state straight from the response. Throws after repeated
        /// failures so a silently-dead link gets recycled instead of spinning forever.
        /// </summary>
        private void PollDac(Dac dac, ref DateTime lastPingUtc, ref int pingFailures)
        {
            // Fast while waiting for buffer room: the poll cadence caps sustainable send rate.
            if (DateTime.UtcNow - lastPingUtc < TimeSpan.FromMilliseconds(4))
                return;

            lastPingUtc = DateTime.UtcNow;
            try
            {
                var status = dac.Ping().DacStatus;
                pingFailures = 0;
                _bufferFullness = status.BufferFullness;
                var playing = status.PlayBackState == PlayBackEngineState.Playing;
                _isPlaying = playing;
                if (playing)
                {
                    Interlocked.Exchange(ref _lastPlayingUtcTicks, DateTime.UtcNow.Ticks);
                }
                else
                {
                    _needsDarkApproach = true;
                }
            }
            catch
            {
                if (++pingFailures >= 5)
                    throw new InvalidOperationException("DAC heartbeat lost");
            }
        }

        /// <summary>Drops the streaming state that belongs to one DAC session (see
        /// <see cref="SendLoopAsync"/>): the queued frames and the session's dark approach state.</summary>
        private void ResetSessionStreamingState()
        {
            _scheduler.Reset();
            _chunk.Clear();
            _needsDarkApproach = true;
        }

        private void HandleStatusUpdate(AckCode ack, PlayBackEngineState playBackEngineState, LightEngineState lightEngineState, ushort bufferFullness)
        {
            // Runs on a library callback thread - only plain field writes here.
            if (lightEngineState == LightEngineState.EmergencyStop)
                LatchDeviceEStop();

            _bufferFullness = bufferFullness;
            var playing = playBackEngineState == PlayBackEngineState.Playing;
            _isPlaying = playing;
            if (playing)
            {
                Interlocked.Exchange(ref _lastPlayingUtcTicks, DateTime.UtcNow.Ticks);
            }
            else
            {
                // Engine went idle - the scanners will park. Arm the dark approach so the next
                // frame travels to its start point beam-off.
                _needsDarkApproach = true;
            }
        }

        /// <summary>
/// A device E-stop (hardware interlock, a network E-stop from another host, over-temperature)
/// is never cleared by this stream: restarting after an emergency stop must take a
/// deliberate operator action. The global LASER master is disarmed, so every output goes
/// dark, and re-arming it is that action - the re-arm sends ClearEStop, and if the cause is
/// still there the device reports E-stop again and the master drops again.
/// </summary>
private void LatchDeviceEStop()
{
    if (_deviceEStopLatched)
        return;

    _deviceEStopLatched = true;
    var wasArmed = LaserMasterEnable.Enabled;
    LaserMasterEnable.Enabled = false;
    Log.Warning(wasArmed
                    ? $"EtherDream stream: device at {_lastConnectIp} reports EMERGENCY STOP - LASER master disarmed; clear the cause, then re-arm"
                    : $"EtherDream stream: device at {_lastConnectIp} reports EMERGENCY STOP");
    SetStatus("Device E-stop - clear the cause, then re-arm the LASER master", IStatusProvider.StatusLevel.Error);
}

/// <summary>The library raises a fault on every DAC response while the flag stays set (each
/// poll, every few ms); only a new reason, or the same one after a quiet minute, is logged.</summary>
private void ReportSafetyFault(string reason)
{
    var now = Environment.TickCount64;
    if (reason == _lastFaultReason && now - Interlocked.Read(ref _lastFaultLogTicks) < 60_000)
        return;

    _lastFaultReason = reason;
    Interlocked.Exchange(ref _lastFaultLogTicks, now);
    Log.Warning($"EtherDream stream: safety fault - {reason}");
}

private volatile string? _lastFaultReason;
private long _lastFaultLogTicks;

/// <summary>Set when the device reported E-stop; cleared only by the operator re-arming the master.</summary>
private volatile bool _deviceEStopLatched;

private void HandleConnectionStateChanged(bool isConnected)
        {
            _isConnected = isConnected;
            if (isConnected)
                _needsDarkApproach = true;
            SetStatus(isConnected ? "Connected" : "Disconnected", isConnected ? IStatusProvider.StatusLevel.Success : IStatusProvider.StatusLevel.Notice);
        }

        private DacPointDto[] ConvertPoints(List<LaserPoint> points)
        {
            // Final output audit: coordinates/colors are clamped into hardware range and
            // scaled by the brightness ceiling right before encoding - independent of
            // whatever upstream content sent.
            var scale = _maxBrightness;
            var swap = _swapColorChannels;
            var dacPoints = new DacPointDto[points.Count];
            for (var i = 0; i < points.Count; i++)
            {
                var p = points[i];
                if (p.I <= 0)
                    p = LaserPoint.CreateBlanked(p.X, p.Y); // dark on every projector, also those that ignore I

                dacPoints[i] = new DacPointDto
                                   {
                                       Control = 0,
                                       X = (short)Math.Clamp(p.X, short.MinValue, short.MaxValue),
                                       Y = (short)Math.Clamp(p.Y, short.MinValue, short.MaxValue),
                                       R = (ushort)Math.Clamp((int)MathF.Round(Math.Max(swap ? p.B : p.R, 0) * scale), 0, ushort.MaxValue),
                                       G = (ushort)Math.Clamp((int)MathF.Round(Math.Max(p.G, 0) * scale), 0, ushort.MaxValue),
                                       B = (ushort)Math.Clamp((int)MathF.Round(Math.Max(swap ? p.R : p.B, 0) * scale), 0, ushort.MaxValue),
                                       I = (ushort)Math.Clamp((int)MathF.Round(Math.Max(p.I, 0) * scale), 0, ushort.MaxValue),
                                       U1 = 0,
                                       U2 = 0,
                                   };
            }

            return dacPoints;
        }

        private static void DisposeDacQuietly(Dac? dac)
        {
            if (dac == null)
                return;

            // Ask the DAC to stop, then discard its queue BEFORE the socket dies. Stop alone
            // returns to Idle with the points still buffered - the state the next session then
            // reports as "buffer full while idle"; Prepare clears it. Killing the connection
            // mid-data is what leaves stale points behind in the first place. The stop travels
            // on the still-open socket; the grace lets both commands flush.
            //
            // Both commands take the library's socket lock. On a wedged/half-open DAC they can
            // block forever, so they run on a bounded task: once the bound expires, the socket
            // is killed to unwind them rather than leaking the task and holding the DAC session
            // open for the next stream's connect.
            var graceful = Task.Run(() =>
                                        {
                                            try
                                            {
                                                dac.Stop();
                                                dac.Prepare();
                                                Thread.Sleep(50);
                                            }
                                            catch
                                            {
                                                // Already dead - the kill below is all that's left
                                            }
                                        });
            if (!graceful.Wait(300))
                KillDacSocket(dac);

            try
            {
                KillDacSocket(dac);
            }
            catch
            {
                // Reflection failed - Dispose below still tries the polite path
            }

            try
            {
                dac.Dispose();
            }
            catch
            {
                // Socket may already be dead
            }
        }

        /// <summary>
        /// Closes the DAC's TCP socket directly, bypassing the library's socket lock. The only
        /// writer that can hold that lock forever is an abandoned StreamPoints spinning on a
        /// halted engine - and Dispose itself takes the lock, so without this a stalled send
        /// would deadlock the whole teardown.
        /// </summary>
        private static void KillDacSocket(Dac dac)
        {
            if (DacSocketField?.GetValue(dac) is not TcpClient socket)
            {
                if (Interlocked.Exchange(ref _socketFieldMissingLogged, 1) == 0)
                    Log.Warning("EtherDream stream: Dac._socket is unavailable - a stalled send can no longer be unwound by closing the socket");
                return;
            }

            try { socket.Client?.Close(); }
            catch { }

            try { socket.Close(); }
            catch { }
        }

        /// <summary>Cached once: reflection on the library's private socket is the only way to
        /// unwind an abandoned StreamPoints call, and a per-call lookup on a trimmed build costs
        /// the teardown path its escape hatch.</summary>
        private static readonly FieldInfo? DacSocketField = typeof(Dac).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic);
        private static int _socketFieldMissingLogged;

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

        /** State (send/connection threads write, UI reads) */
        private volatile StatusInfo _status = new("Disconnected", IStatusProvider.StatusLevel.Notice);
        private int _disposed;
        private volatile bool _isConnected;
        private volatile bool _isPlaying;
        private long _lastPlayingUtcTicks = DateTime.UtcNow.Ticks;
        private volatile string? _lastConnectIp;
        private volatile int _bufferFullness;
        private long _lastEnqueueTimestamp;
        private volatile bool _watchdogBlanked;

        /// <summary>True while the master is off and the DAC has been commanded to stop; the
        /// send loop holds (heartbeat only) until the master comes back.</summary>
        private bool _masterStopped;

        private volatile bool _killedSocket;
        private volatile bool _needsDarkApproach;

        /// <summary>Last lit sample of the previous traced chunk; the trace reports the seam gap.</summary>
        private DacPointDto? _tracePrevLast;

        /// <summary>
        /// One line per chunk while <see cref="LaserTrace"/> is armed: how many points actually
        /// leave, where the first and last lit samples are, how many blanks head/tail the chunk,
        /// and the distance from the previous chunk's last lit sample (the frame-loop seam).
        /// </summary>
        private void LogChunkTrace(DacPointDto[] points, int room)
        {
            var first = -1;
            var last = -1;
            var lit = 0;
            for (var i = 0; i < points.Length; i++)
            {
                if (points[i].I == 0)
                    continue;

                lit++;
                if (first < 0)
                    first = i;
                last = i;
            }

            var seam = 0.0;
            if (_tracePrevLast is { } previous && first >= 0)
            {
                var dx = points[first].X - previous.X;
                var dy = points[first].Y - previous.Y;
                seam = Math.Sqrt((double)dx * dx + (double)dy * dy);
            }

            var headBlanks = first < 0 ? points.Length : first;
            var tailBlanks = first < 0 ? points.Length : points.Length - 1 - last;

            var near = 0;
            var nearRun = 0;
            if (LaserTrace.TryGetTarget(out var targetX, out var targetY, out var radiusSquared))
            {
                var run = 0;
                var previousX = int.MinValue;
                var previousY = int.MinValue;
                for (var i = 0; i < points.Length; i++)
                {
                    if (points[i].I == 0)
                        continue;

                    var dx = points[i].X - targetX;
                    var dy = points[i].Y - targetY;
                    if (dx * dx + dy * dy > radiusSquared)
                        continue;

                    near++;
                    run = points[i].X == previousX && points[i].Y == previousY ? run + 1 : 1;
                    if (run > nearRun)
                        nearRun = run;
                    previousX = points[i].X;
                    previousY = points[i].Y;
                }
            }

            Log.Info($"EtherDream trace: pts={points.Length} lit={lit} head={headBlanks} tail={tailBlanks} "
                     + $"first={(first >= 0 ? $"{points[first].X},{points[first].Y}" : "-")} "
                     + $"last={(last >= 0 ? $"{points[last].X},{points[last].Y}" : "-")} "
                     + $"near={near} nearRun={nearRun} "
                     + $"seam={seam:0} room={room} buf={_bufferFullness} playing={_isPlaying}");

            if (last >= 0)
                _tracePrevLast = points[last];
        }
    }
    #endregion
}
