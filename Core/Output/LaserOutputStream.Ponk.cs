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
    #region PONK transport
    /// <summary>
    /// Streams laser frames as PONK-over-UDP (MadMapper's laser protocol), lifted from the former
    /// [PONKOutput] operator: 52-byte chunk headers, up to 1420 bytes of frame data per datagram,
    /// one virtual sender per stream. UDP is best-effort — frames are dropped, never queued up.
    /// </summary>
    private sealed class PonkStream : IStream
    {
        #region PONK Protocol Constants (from Common/Cpp/PonkDefs.h in the MadMapper/Ponk repo)
        private const string HeaderString = "PONK-UDP";
        private static readonly byte[] HeaderMagicBytes = Encoding.ASCII.GetBytes(HeaderString);
        private const byte ProtocolVersion = 0;
        /** 8 magic + 1 version + 4 sender id + 32 name + 1 frame + 1 chunk count + 1 chunk number + 4 crc. */
        private const int HeaderSize = 52;
        private const byte DataFormatXyF32RgbU8 = 1; // Mandatory minimum receivers must support
        private const int MaxChunkPayload = 1472 - HeaderSize;
        private const int MaxDatagramSize = 1472;
        private const int MaxPointsPerFrame = 32000;
        internal static readonly IPAddress DefaultMulticastAddress = IPAddress.Parse("239.255.10.24");
        private const int DefaultPort = 5583;
        private const int MaxSenderNameBytes = 32; // Null-terminated, so 31 usable chars

        /// <summary>An empty sender name resolves to the plug's name ("Laser 3"), so several TiXL
        /// PONK senders are distinguishable on receivers instead of a pile of identical "TiXL"s.</summary>
        private static string ResolveSenderName(LaserPlug plug, string? senderName)
        {
            if (!string.IsNullOrWhiteSpace(senderName))
                return senderName;

            return string.IsNullOrWhiteSpace(plug.Name) ? "TiXL" : plug.Name.Trim();
        }
        private const int SendRetryDelayMs = 50;
        private const int MaxConsecutiveSendErrors = 20;
        private const int MaxQueuedFrames = 5;
        private const int ConnectRetryDelayMs = 2000;

        /** Between fresh frames the last (or blanked) frame is re-sent at the driver's pump rate so receivers stay current - not at line rate. */
        private const int RepeatIntervalMs = 33;
        #endregion

        public PonkStream(LaserPlug plug)
        {
            _plug = plug;
            var device = plug.PonkSettings;
            _useMulticast = device.UseMulticast;
            _senderName = ResolveSenderName(plug, device.SenderName);
            var senderNameBytes = Encoding.ASCII.GetBytes(_senderName);
            Array.Copy(senderNameBytes, _senderNameBytes, Math.Min(senderNameBytes.Length, _senderNameBytes.Length));
            _maxScanSpeed = MathF.Max(0.01f, device.MaxScanSpeed);
            _maxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _swapColorChannels = device.SwapColorChannels;
            _keepalive = device.Keepalive;
            if (device.SenderId == 0)
            {
                // First run of a plug that predates persisted ids: generate once, write back so
                // every later session reuses it.
                device.SenderId = Random.Shared.Next(int.MinValue, int.MaxValue);
            }

            _senderId = device.SenderId;
            _localAddress = ResolveLocalBind(ProtocolInterfaces.Keys.Ponk);
            _targetAddress = string.IsNullOrWhiteSpace(plug.Address) ? DefaultMulticastAddress.ToString() : plug.Address;
            _port = plug.Port > 0 ? plug.Port : DefaultPort;

            StartConnection();
        }

        private readonly LaserPlug _plug;
        private readonly bool _keepalive;
        private readonly bool _useMulticast;
        private readonly string _senderName;
        private readonly float _maxScanSpeed;
        private readonly float _maxBrightness;
        private readonly bool _swapColorChannels;
        private readonly string _localAddress;
        private readonly string _targetAddress;
        private readonly int _port;

        /** Sender identity persisted on the plug: receivers (MadMapper keys its Ponk inputs on
         *  this int) must recognize the plug across editor restarts instead of seeing a new
         *  sender per session. A plug that reports 0 gets an id generated once and written back. */
        private readonly int _senderId;

        private readonly LaserPointQueue _pointQueue = new(MaxQueuedFrames);
        private CancellationTokenSource? _connectionCts;
        private Socket? _socket;
        private volatile LaserPoint[]? _lastFrame = DarkFrame; // replaced wholesale (never mutated)
        private byte _frameNumber;

        private int _disposed;
        private volatile bool _isSending;
        private volatile StatusInfo _status = new("Disconnected", IStatusProvider.StatusLevel.Notice);

        /** Fixed 32-byte header field, encoded once instead of once per chunk. */
        private readonly byte[] _senderNameBytes = new byte[MaxSenderNameBytes];

        public bool IsConnected => _isSending;
        public IStatusProvider.StatusLevel StatusLevel => _status.Level;
        public string StatusMessage => _status.Message;

        public string? DescribeMismatch(LaserPlug plug)
        {
            var device = plug.PonkSettings;
            var senderName = ResolveSenderName(plug, device.SenderName);
            var target = string.IsNullOrWhiteSpace(plug.Address) ? DefaultMulticastAddress.ToString() : plug.Address;
            var port = plug.Port > 0 ? plug.Port : DefaultPort;

            if (device.UseMulticast != _useMulticast)
                return "multicast mode changed";
            if (senderName != _senderName)
                return $"sender name '{_senderName}' -> '{senderName}'";
            if (MathF.Max(0.01f, device.MaxScanSpeed) != _maxScanSpeed)
                return $"scan speed {_maxScanSpeed} -> {device.MaxScanSpeed}";
            if (Math.Clamp(device.MaxBrightness, 0f, 1f) != _maxBrightness)
                return $"brightness {_maxBrightness} -> {device.MaxBrightness}";
            if (device.SwapColorChannels != _swapColorChannels)
                return "swap channels changed";
            if (device.Keepalive != _keepalive)
                return "keepalive changed";
            if (target != _targetAddress)
                return $"target '{_targetAddress}' -> '{target}'";
            if (port != _port)
                return $"port {_port} -> {port}";
            var localBind = ResolveLocalBind(ProtocolInterfaces.Keys.Ponk);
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

            if (!IPAddress.TryParse(_targetAddress, out var targetIp))
            {
                SetStatus($"Invalid target IP '{_targetAddress}'", IStatusProvider.StatusLevel.Error);
                return;
            }

            IPAddress? localIp = null;
            if (!string.IsNullOrWhiteSpace(_localAddress) && IPAddress.TryParse(_localAddress, out var parsed))
                localIp = parsed;

            var cts = new CancellationTokenSource();
            _connectionCts = cts;
            var token = cts.Token;
            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await ConnectionLoopAsync(_useMulticast, localIp, targetIp, _port, token);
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
            if (socket != null)
            {
                // Replace the receiver's last callback frame with one dark frame before the
                // socket closes; otherwise PONK receivers keep the previous lit frame until
                // their own timeout.
                Thread.Sleep(20);
                try
                {
                    if (IPAddress.TryParse(_targetAddress, out var targetIp))
                        TrySendFinalDarkFrame(socket, new IPEndPoint(targetIp, _port));
                }
                catch
                {
                    // Best effort: teardown must still release the socket.
                }

                // Closing the socket off-thread protects against SO_LINGER / multicast leave hangs
                _ = Task.Run(() =>
                                 {
                                     try { socket.Close(); }
                                     catch { }
                                 });
            }

            _isSending = false;
            _pointQueue.Clear();
            // Teardown races the send loop; drop the retained frame rather than pooling it.
            _lastFrame = null;
        }

        private void SetLastFrame(LaserPoint[]? frame)
        {
            var previous = _lastFrame;
            _lastFrame = frame;
            if (!ReferenceEquals(previous, frame))
                _pointQueue.Release(previous);
        }

        private void TrySendFinalDarkFrame(Socket socket, IPEndPoint target)
        {
            var headerBuffer = new byte[MaxDatagramSize];
            var encodeBuffer = new byte[MaxDatagramSize];
            var frameLength = EncodeFrame(DarkFrame, ref encodeBuffer);
            var crc = ComputeChecksum(encodeBuffer, frameLength);
            var chunkCount = ComputeChunkCount(frameLength);
            SendFrame(socket, target, headerBuffer, encodeBuffer, frameLength, crc, chunkCount, CancellationToken.None);
        }

        /// <summary>
        /// Owns socket bring-up. UDP socket setup is cheap and non-blocking, but creating a
        /// socket on a chosen interface requires a bind - if the bind fails (port in use, bad
        /// interface) we retry with backoff. Once the socket is up, the send loop runs until
        /// cancelled.
        /// </summary>
        private async Task ConnectionLoopAsync(bool useMulticast, IPAddress? localIp, IPAddress targetIp,
                                               int port, CancellationToken token)
        {
            var attempt = 0;
            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                attempt++;
                Socket? socket = null;
                try
                {
                    SetStatus(attempt == 1
                                  ? $"Opening UDP socket to {targetIp}:{port}..."
                                  : $"Reopening UDP socket to {targetIp}:{port} (attempt {attempt})...",
                              IStatusProvider.StatusLevel.Notice);

                    socket = CreateSendSocket(localIp, useMulticast, targetIp);
                    if (token.IsCancellationRequested)
                    {
                        CloseQuietly(socket);
                        return;
                    }

                    _socket = socket;
                    var sendEndPoint = new IPEndPoint(targetIp, port);
                    _isSending = true;
                    _consecutiveErrors = 0;
                    SetStatus($"Sending to {targetIp}:{port}", IStatusProvider.StatusLevel.Success);

                    await SendLoopAsync(socket, sendEndPoint, token);
                    return;
                }
                catch (OperationCanceledException)
                {
                    CloseQuietly(socket);
                    return;
                }
                catch (Exception e)
                {
                    CloseQuietly(socket);
                    _isSending = false;

                    if (token.IsCancellationRequested)
                        return;

                    SetStatus($"Socket error: {e.Message} - retrying...", IStatusProvider.StatusLevel.Warning);
                    if (attempt == 1)
                        Log.Warning($"PONK stream: socket setup failed - {e.Message}");
                }

                try { await Task.Delay(ConnectRetryDelayMs, token); }
                catch (OperationCanceledException) { return; }
            }
        }

        private static Socket CreateSendSocket(IPAddress? localIp, bool useMulticast, IPAddress targetIp)
        {
            // Using a per-sender ephemeral port keeps multiple TiXL instances (or the stream
            // running alongside MadMapper) from colliding.
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                             {
                                 Blocking = false,
                                 EnableBroadcast = true,
                             };

            // Allow address reuse so receivers running on the same machine aren't blocked
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

            // Bump send buffer - laser frames can be large bursts
            try { socket.SendBufferSize = 256 * 1024; }
            catch { }

            // Bind to the chosen local interface (or Any) on an ephemeral port. Bind is required
            // so multicast packets leave on the right interface. A pinned interface that can't
            // bind (NIC unplugged, IP changed under us) falls back to OS routing instead of
            // killing the stream - the retry loop keeps the pinned address for when it returns.
            var bindAddr = localIp ?? IPAddress.Any;
            try
            {
                socket.Bind(new IPEndPoint(bindAddr, 0));
            }
            catch (SocketException)
            {
                if (bindAddr.Equals(IPAddress.Any))
                    throw;

                bindAddr = IPAddress.Any;
                socket.Bind(new IPEndPoint(bindAddr, 0));
            }

            if (useMulticast)
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                                           bindAddr.GetAddressBytes());
                }
                catch { /* IPAny may reject; multicast group routing is OS-defined */ }

                // Default multicast TTL is 1; bump so it crosses subnets like MadMapper does
                try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 32); }
                catch { }

                // Some NICs complain if we don't join the group we send to, so opt-in (best effort)
                try
                {
                    var mreq = new MulticastOption(targetIp, bindAddr);
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, mreq);
                }
                catch { /* not all platforms support AddMembership on a send socket */ }
            }

            return socket;
        }

        private static void CloseQuietly(Socket? s)
        {
            if (s == null)
                return;
            try { s.Close(); }
            catch { }
        }

        private async Task SendLoopAsync(Socket socket, IPEndPoint target, CancellationToken token)
        {
            // Buffers are owned by this connection attempt. TearDown does not join the old send
            // loop before a new connection starts, so a shared instance field would let two
            // overlapping loops interleave their encodes into one datagram.
            var headerBuffer = new byte[MaxDatagramSize];
            var encodeBuffer = new byte[MaxDatagramSize];
            var lastSendTicks = 0L;

            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                // Master off: keep sending a blanked copy of the last frame. Receivers render
                // whatever arrived last, so silence would leave the previous lit frame up until
                // their timeout. PONK can drive real scanners, so the global master is never
                // bypassed; Keepalive only keeps the dark stream flowing.
                var masterOff = !LaserMasterEnable.Enabled;
                var lastFrame = _lastFrame;
                if (masterOff)
                {
                    _pointQueue.Clear();
                    if (lastFrame is { Length: > 0 } && !_masterBlankApplied)
                    {
                        lastFrame = BlankFrameCopy(lastFrame);
                        SetLastFrame(lastFrame);
                        _lastFrameBlanked = true;
                        _masterBlankApplied = true;
                    }
                }
                else
                {
                    _masterBlankApplied = false;
                }

                LaserPoint[]? frame = null;
                var frameIsBlanked = false;
                if (!masterOff && _pointQueue.TryDequeue(out var points) && points.Length > 0)
                {
                    frame = points;
                }
                else if (lastFrame is { Length: > 0 } && Environment.TickCount64 - lastSendTicks >= RepeatIntervalMs)
                {
                    if (masterOff)
                    {
                        frame = lastFrame;
                    }
                    else
                    {
                        // Frame watchdog: a stalled driver must not leave the last lit frame frozen
                        // on the receiver. Once the grace period expires, keep looping the geometry
                        // but with the beam blanked.
                        var watchdogBlank = WatchdogElapsed(ref _lastEnqueueTimestamp);
                        if (watchdogBlank && !_watchdogBlanked)
                        {
                            _watchdogBlanked = true;
                            Log.Warning("PONK stream: frame watchdog - no new frames, blanking output");
                            SetStatus("Frame watchdog - no new frames, output blanked", IStatusProvider.StatusLevel.Warning);
                        }

                        frame = watchdogBlank && !_lastFrameBlanked ? BlankFrameCopy(lastFrame) : lastFrame;
                        frameIsBlanked = watchdogBlank || _lastFrameBlanked;
                    }
                }

                if (frame == null)
                {
                    try { await Task.Delay(1, token); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                // PONK's ushort point count caps a frame at 32k. Sending a truncated frame would
                // leave unknown content on the receiver; send one dark frame instead and blank
                // the retained frame so nothing lit survives.
                var overBudget = frame.Length > MaxPointsPerFrame;
                var encodeSource = overBudget ? DarkFrame : frame;
                var frameLength = EncodeFrame(encodeSource, ref encodeBuffer);
                var crc = ComputeChecksum(encodeBuffer, frameLength);
                var chunkCount = ComputeChunkCount(frameLength);

                try
                {
                    SendFrame(socket, target, headerBuffer, encodeBuffer, frameLength, crc, chunkCount, token);
                    lastSendTicks = Environment.TickCount64;
                    _consecutiveErrors = 0;

                    if (overBudget)
                    {
                        SetLastFrame(null);
                        _pointQueue.Release(frame);
                        _lastFrameBlanked = true;
                        if (!_watchdogBlanked)
                        {
                            _watchdogBlanked = true;
                            Log.Warning($"PONK stream: frame with {frame.Length} points exceeds the {MaxPointsPerFrame}-point limit - output blanked");
                            SetStatus("Frame too large for PONK - output blanked, reduce point count", IStatusProvider.StatusLevel.Warning);
                        }

                        continue;
                    }

                    SetLastFrame(frame);
                    _lastFrameBlanked = frameIsBlanked;

                    // A good frame after a warning means the show is back - clear it, but never
                    // while the watchdog is still blanking (its Warning persists until fresh
                    // frames arrive).
                    if (!_watchdogBlanked && _status.Level != IStatusProvider.StatusLevel.Success)
                        SetStatus("Streaming", IStatusProvider.StatusLevel.Success);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    if (token.IsCancellationRequested)
                        return;

                    if (!ReferenceEquals(frame, _lastFrame))
                        _pointQueue.Release(frame);

                    _consecutiveErrors++;
                    if (_consecutiveErrors >= MaxConsecutiveSendErrors)
                    {
                        // Surface the failure to the outer loop so it can rebuild the socket
                        SetStatus($"Send error: {e.Message} - reconnecting...", IStatusProvider.StatusLevel.Warning);
                        throw;
                    }

                    SetStatus($"Send error: {e.Message}", IStatusProvider.StatusLevel.Warning);
                    try { await Task.Delay(SendRetryDelayMs, token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        private void SendFrame(Socket socket, IPEndPoint target, byte[] headerBuffer, byte[] frameData, int frameLength, uint crc,
                               int chunkCount, CancellationToken token)
        {
            // PONK chunks are header-prefixed; each chunk's payload is a slice of the frame data.
            // All chunks of a frame carry the same CRC so receivers can drop incomplete frames.
            // The frame number (mod 256) advances even for a frame dropped half-way, so its
            // leftover chunks can never be merged with the next frame's.
            try
            {
                SendFrameChunks(socket, target, headerBuffer, frameData, frameLength, crc, chunkCount, token);
            }
            finally
            {
                unchecked { _frameNumber++; }
            }
        }

        private void SendFrameChunks(Socket socket, IPEndPoint target, byte[] headerBuffer, byte[] frameData, int frameLength, uint crc,
                                     int chunkCount, CancellationToken token)
        {
            var written = 0;
            for (var chunkNumber = 0; chunkNumber < chunkCount; chunkNumber++)
            {
                token.ThrowIfCancellationRequested();

                var payloadSize = Math.Min(MaxChunkPayload, frameLength - written);
                var totalSize = HeaderSize + payloadSize;

                WriteHeader(headerBuffer, _senderNameBytes, _senderId, _frameNumber, (byte)chunkCount, (byte)chunkNumber, crc);
                Array.Copy(frameData, written, headerBuffer, HeaderSize, payloadSize);

                var sent = 0;
                var deadline = Environment.TickCount64 + 10;
                while (sent < totalSize)
                {
                    try
                    {
                        sent += socket.SendTo(headerBuffer, sent, totalSize - sent, SocketFlags.None, target);
                    }
                    catch (SocketException se) when (se.SocketErrorCode == SocketError.WouldBlock
                                                     || se.SocketErrorCode == SocketError.TryAgain
                                                     || se.SocketErrorCode == SocketError.IOPending
                                                     || se.SocketErrorCode == SocketError.NoBufferSpaceAvailable)
                    {
                        if (token.IsCancellationRequested)
                            throw new OperationCanceledException(token);

                        // UDP is best-effort: a saturated send buffer means this frame is
                        // dropped, not that the send loop should stall (and stop applying the
                        // master-off/watchdog transitions). The receiver's CRC drops a partial
                        // frame too.
                        if (Environment.TickCount64 >= deadline)
                            return;

                        Thread.Sleep(1); // brief yield; the next SendTo resumes
                    }
                }

                written += payloadSize;
            }
        }

        /// <summary>Encodes the frame into <paramref name="buffer"/>, growing it if needed, and returns the encoded length.</summary>
        private int EncodeFrame(LaserPoint[] points, ref byte[] buffer)
        {
            // pointCount is a ushort and chunkCount a byte, so cap the frame at a point count
            // whose chunking stays inside both limits.
            var count = Math.Min(points.Length, MaxPointsPerFrame);
            var length = PayloadHeaderSize + count * BytesPerPoint;
            if (buffer.Length < length)
                buffer = new byte[length];

            var data = buffer;

            // One path per frame: PATHNUMB identifies the shape across frames so receivers can
            // dispatch; MAXSPEED tells the receiver the requested scan-speed multiplier.
            data[0] = DataFormatXyF32RgbU8;
            data[1] = 2;
            WriteMetaEntry(data.AsSpan(2, MetaEntrySize), "PATHNUMB", 1);
            WriteMetaEntry(data.AsSpan(2 + MetaEntrySize, MetaEntrySize), "MAXSPEED", _maxScanSpeed);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2 + 2 * MetaEntrySize, 2), (ushort)count);

            var offset = PayloadHeaderSize;
            for (var i = 0; i < count; i++)
            {
                var p = points[i];
                if (p.I <= 0)
                    p = LaserPoint.CreateBlanked(p.X, p.Y); // PONK has no intensity channel: I = 0 must mean no colour

                // LaserPoint.X/Y are ILDA-style 16-bit signed (-32768..32767); normalize to
                // PONK's mandatory float32 [-1, 1] XY + uint8 RGB format. Colors are scaled by
                // the brightness ceiling right before encoding - the final output audit.
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset, 4), Math.Clamp(p.X / 32767f, -1f, 1f));
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset + 4, 4), Math.Clamp(p.Y / 32767f, -1f, 1f));
                data[offset + 8] = (byte)Math.Clamp((int)MathF.Round(Math.Max(_swapColorChannels ? p.B : p.R, 0) * _maxBrightness) >> 8, 0, 255);
                data[offset + 9] = (byte)Math.Clamp((int)MathF.Round(Math.Max(p.G, 0) * _maxBrightness) >> 8, 0, 255);
                data[offset + 10] = (byte)Math.Clamp((int)MathF.Round(Math.Max(_swapColorChannels ? p.R : p.B, 0) * _maxBrightness) >> 8, 0, 255);
                offset += BytesPerPoint;
            }

            return length;
        }

        /** Data format, path-metadata count, two metadata entries and the point count. */
        private const int PayloadHeaderSize = 2 + 2 * MetaEntrySize + 2;

        /** float32 X, float32 Y, uint8 R, G, B. */
        private const int BytesPerPoint = 11;

        private static void WriteHeader(byte[] buffer, byte[] senderNameBytes, int senderId, byte frameNumber, byte chunkCount,
                                        byte chunkNumber, uint crc)
        {
            // All multi-byte fields are little-endian per the PONK reference implementation:
            //  0-7 "PONK-UDP", 8 version, 9-12 sender id LE, 13-44 name (32B null-padded ASCII),
            //  45 frameNumber, 46 chunkCount, 47 chunkNumber, 48-51 dataCrc LE.
            for (var i = 0; i < 8; i++)
                buffer[i] = i < HeaderMagicBytes.Length ? HeaderMagicBytes[i] : (byte)' ';

            buffer[8] = ProtocolVersion;

            buffer[9] = (byte)(senderId & 0xFF);
            buffer[10] = (byte)((senderId >> 8) & 0xFF);
            buffer[11] = (byte)((senderId >> 16) & 0xFF);
            buffer[12] = (byte)((senderId >> 24) & 0xFF);

            for (var i = 0; i < MaxSenderNameBytes; i++)
                buffer[13 + i] = senderNameBytes[i];

            buffer[45] = frameNumber;
            buffer[46] = chunkCount;
            buffer[47] = chunkNumber;

            buffer[48] = (byte)(crc & 0xFF);
            buffer[49] = (byte)((crc >> 8) & 0xFF);
            buffer[50] = (byte)((crc >> 16) & 0xFF);
            buffer[51] = (byte)((crc >> 24) & 0xFF);
        }

        private static int ComputeChunkCount(int frameDataLength)
        {
            if (frameDataLength <= 0)
                return 0;
            // ceil(frameData / MaxChunkPayload) - matches the C++ sample sender
            return (frameDataLength + MaxChunkPayload - 1) / MaxChunkPayload;
        }

        /// <summary>
        /// PONK's "CRC" is a sum of all frame-data bytes (mod 2^32). It's not a polynomial CRC;
        /// the field name is kept for protocol compatibility. Same value in every chunk of a frame.
        /// </summary>
        private static uint ComputeChecksum(byte[] data, int length)
        {
            uint sum = 0;
            for (var i = 0; i < length; i++)
                sum += data[i];
            return sum;
        }

        /// <summary>Returns a fresh blanked copy (positions kept, colors zeroed) — the watchdog
        /// loop aliases the last frame, so a shared scratch buffer would tear it.</summary>
        private static LaserPoint[] BlankFrameCopy(LaserPoint[] source)
        {
            var copy = new LaserPoint[source.Length];
            LaserSafetyTransforms.BlankCopyInto(source, copy);
            return copy;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            TearDown();
        }

        private void SetStatus(string message, IStatusProvider.StatusLevel level)
        {
            _status = new StatusInfo(message, level);
        }

        private int _consecutiveErrors;
        private long _lastEnqueueTimestamp;
        private volatile bool _watchdogBlanked;
        private bool _masterBlankApplied;

        /** The remembered frame already has its colors zeroed, so repeats need no new blanked copy. */
        private bool _lastFrameBlanked;
    }
    #endregion
}
