#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using T3.Core.DataTypes;
using T3.Core.Logging;

namespace T3.Core.Output;

/// <summary>
/// ILDA IDN (Integrated Digital Network) wire encoding and IDN-Hello discovery, per the standard
/// as implemented by the MIT-licensed reference client (https://github.com/Grix/helios_dac,
/// sdk/cpp/idn): laser frames as LPGRF waveform chunks over UDP 7255 - X/Y as 16-bit signed
/// big-endian samples with 8-bit RGB + intensity, the channel configuration (which channels the
/// samples carry) leading the first packet of every 250 ms window, device discovery via
/// broadcast scan requests.
/// </summary>
public static class IdnProtocol
{
    /** The IDN-Hello and realtime port; discovery and streaming share it. */
    public const int Port = 7255;

    // Packet commands (IDN-Hello).
    internal const byte ScanRequest = 0x10;
    internal const byte ScanResponse = 0x11;
    internal const byte ServiceMapRequest = 0x12;
    internal const byte ServiceMapResponse = 0x13;

    // Channel message content-ID layout: flags | channel | chunk type.
    internal const ushort ContentIdChannelMsg = 0x8000;
    internal const ushort ContentIdConfigLastFrag = 0x4000;
    internal const ushort ContentIdChannelMask = 0x3F00;
    internal const ushort ContentIdChunkTypeMask = 0x00FF;

    // Data chunk types.
    internal const byte ChunkTypeWave = 0x01;
    internal const byte ChunkTypeVoid = 0x00;

    // Channel configuration flags/modes.
    internal const byte ChannelConfigRouting = 0x01;
    internal const byte ChannelConfigClose = 0x02;
    internal const byte ServiceModeLpgrfContinuous = 0x01;

    /** The maximum datagram size the reference uses (MTU limit to avoid fragmentation). */
    internal const int MaxMessageLength = 1454;

    /** The reference rejects frames under 20 samples; the stream pads short frames up to it. */
    internal const int MinFrameSamples = 20;

    /** The channel configuration is re-announced at least this often (the reference: 250 ms). */
    internal const int ConfigRepeatIntervalMs = 250;

    /** Sample layout TiXL streams: int16 X, int16 Y, uint8 R, G, B, intensity. */
    internal const int BytesPerSample = 8;

    // Channel descriptors of the XYRGBI configuration, big-endian u16 on the wire (idn.cpp).
    internal const ushort DescriptorX = 0x4200;
    internal const ushort DescriptorY = 0x4210;
    internal const ushort DescriptorRed638 = 0x527E;
    internal const ushort DescriptorGreen532 = 0x5214;
    internal const ushort DescriptorBlue460 = 0x51CC;
    internal const ushort DescriptorIntensity = 0x5C10;
    internal const ushort DescriptorPrecision16Bit = 0x4010;

    /// <summary>
    /// Encodes one frame as LPGRF waveform chunk datagrams: the first carries the channel
    /// configuration when <paramref name="includeConfig"/> is set, then the samples split into
    /// MTU-sized packets with durations that sum to the frame's play time at
    /// <paramref name="scanRate"/>. Layout per packet: [packet 4][message 8][config][chunk 4][samples].
    /// </summary>
    public static List<byte[]> EncodeFrame(ReadOnlySpan<LaserPoint> points, int scanRate, int serviceId,
                                           bool includeConfig, ref ushort sequence, ref uint timestampUs)
    {
        var datagrams = new List<byte[]>();
        var sampleCount = points.Length;
        if (sampleCount == 0)
            return datagrams;

        var rate = Math.Max(scanRate, 1);
        var offset = 0;
        var remaining = sampleCount;

        // The equal-split the reference's push loop lands on: packets needed for what remains,
        // the remainder divided evenly. The last packet then carries whatever is left over.
        while (remaining > 0)
        {
            var headerSize = PacketSize + MessageSize + ChunkHeaderSize + (includeConfig ? ConfigSize : 0);
            var maxSamples = (MaxMessageLength - headerSize) / BytesPerSample;
            var packetsNeeded = remaining / maxSamples + 1;
            var samplesInPacket = remaining / packetsNeeded;
            if (samplesInPacket == 0)
                samplesInPacket = remaining; // a remainder the equal split would strand

            var durationUs = (uint)((ulong)samplesInPacket * 1_000_000 / (ulong)rate);
            var packet = new byte[headerSize + samplesInPacket * BytesPerSample];
            var totalSize = packet.Length - PacketSize;

            // IDN-Hello packet header.
            packet[0] = RealtimeCommand;
            packet[1] = 0; // client group 0
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);

            // Channel message header: totalSize counts everything after the packet header.
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)totalSize);
            var contentId = (ushort)(ContentIdChannelMsg
                                     | ((serviceId - 1) & 0x3F) << 8
                                     | (includeConfig ? ContentIdConfigLastFrag : 0)
                                     | ChunkTypeWave);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), contentId);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), timestampUs);

            var pos = MessageSize + PacketSize;
            if (includeConfig)
            {
                WriteChannelConfig(packet.AsSpan(pos), serviceId);
                pos += ConfigSize;
            }

            // Sample chunk header: match flags in the top byte, duration in µs below.
            var chunkFlags = (uint)(((ServiceDataMatchFlag | 2) << 4) & 0xFF) << 24;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(pos), chunkFlags | durationUs);
            pos += ChunkHeaderSize;

            for (var i = 0; i < samplesInPacket; i++)
            {
                var p = points[offset + i];
                BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(pos), (short)Math.Clamp(p.X, short.MinValue, short.MaxValue));
                BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(pos + 2), (short)Math.Clamp(p.Y, short.MinValue, short.MaxValue));
                packet[pos + 4] = (byte)(Math.Clamp(p.R, 0, 65535) >> 8);
                packet[pos + 5] = (byte)(Math.Clamp(p.G, 0, 65535) >> 8);
                packet[pos + 6] = (byte)(Math.Clamp(p.B, 0, 65535) >> 8);
                packet[pos + 7] = (byte)(Math.Clamp(p.I, 0, 65535) >> 8);
                pos += BytesPerSample;
            }

            datagrams.Add(packet);
            offset += samplesInPacket;
            remaining -= samplesInPacket;
            includeConfig = false; // the config leads the first packet only
            sequence++;
            timestampUs += durationUs; // the next chunk plays where this one ends
        }

        return datagrams;
    }

    // Header sizes and the data-match flag the reference computes as ((serviceDataMatch & 1) | 2).
    internal const int PacketSize = 4;
    internal const int MessageSize = 8;
    internal const int ChunkHeaderSize = 4;
    /** 4-byte config header + the XYRGBI descriptors (8 x u16). */
    internal const int ConfigSize = 4 + 16;
    /** ((serviceDataMatch & 1) | 2) << 4 with serviceDataMatch = 0: the config-match marker. */
    internal const uint ServiceDataMatchFlag = 0x20;

    /// <summary>The XYRGBI channel configuration: header (word count 4, routing, service, LPGRF
    /// continuous mode) followed by the 8 channel descriptors, big-endian.</summary>
    internal static void WriteChannelConfig(Span<byte> destination, int serviceId)
    {
        destination[0] = 4; // word count: the descriptors below are 4 x 32-bit words
        destination[1] = ChannelConfigRouting | 0x20; // routing on, data-match 2
        destination[2] = (byte)serviceId;
        destination[3] = ServiceModeLpgrfContinuous;

        // X and Y carry a 16-bit-precision descriptor each; the color channels follow bare.
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(4, 2), DescriptorX);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(6, 2), DescriptorPrecision16Bit);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(8, 2), DescriptorY);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(10, 2), DescriptorPrecision16Bit);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(12, 2), DescriptorRed638);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(14, 2), DescriptorGreen532);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(16, 2), DescriptorBlue460);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(18, 2), DescriptorIntensity);
    }

    /// <summary>
    /// The channel close message and the session close packet the reference sends when a stream
    /// ends: a channel config with the close flag (config-last-fragment), then a bare
    /// RT_CNLMSG_CLOSE packet header.
    /// </summary>
    public static byte[] BuildClose(int serviceId, ushort sequence)
    {
        var packet = new byte[PacketSize + MessageSize + ConfigSize];
        packet[0] = RealtimeCommand;
        packet[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);

        var totalSize = packet.Length - PacketSize;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)totalSize);
        var contentId = (ushort)(ContentIdChannelMsg
                                 | ContentIdConfigLastFrag
                                 | ((serviceId - 1) & 0x3F) << 8
                                 | ChunkTypeVoid);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), contentId);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), 0);

        var pos = PacketSize + MessageSize;
        WriteChannelConfig(packet.AsSpan(pos), serviceId);
        packet[pos] = 0; // word count 0
        packet[pos + 1] = ChannelConfigClose; // close the channel after this message
        packet[pos + 2] = (byte)serviceId;
        packet[pos + 3] = 0;

        return packet;
    }

    /** The realtime channel-message command byte. */
    internal const byte RealtimeCommand = 0x40;

    /// <summary>A discovered IDN device: the host name from the scan response, the service the
    /// laser streams use, and the address to stream to.</summary>
    public sealed record IdnDevice(string HostName, string ServiceName, byte ServiceId, string Ip);

    #region Discovery (IDN-Hello scan + service map)

    /// <summary>
    /// One scan pass: broadcasts the 4-byte scan request on every IPv4 interface's broadcast
    /// address, collects scan responses, queries each responder's service map and returns the
    /// laser projector services found. Blocking for up to ~<paramref name="timeoutMs"/> - run it
    /// on a background thread (the plug picker polls a cached result).
    /// </summary>
    public static List<IdnDevice> ScanForDevices(int timeoutMs = 700)
    {
        var devices = new List<IdnDevice>();
        var responders = new List<(IPAddress Address, string HostName, byte[] UnitId)>();

        var sequence = (ushort)Random.Shared.Next(1, short.MaxValue);

        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                                  {
                                      EnableBroadcast = true,
                                  })
        {
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            socket.ReceiveTimeout = 100;

            // Broadcast per interface (directed broadcast reaches cross-subnet devices, which a
            // limited 255.255.255.255 may not - the reference builds per-interface broadcasts).
            var endpoints = new List<IPEndPoint>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    System.Net.NetworkInformation.UnicastIPAddressInformation? v4 = null;
                    foreach (var info in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (info.Address.AddressFamily == AddressFamily.InterNetwork
                            && info.IPv4Mask != null && info.IPv4Mask.AddressFamily == AddressFamily.InterNetwork)
                        {
                            v4 = info;
                            break;
                        }
                    }

                    if (v4 == null)
                        continue;

                    var ip = v4.Address.GetAddressBytes();
                    var mask = v4.IPv4Mask.GetAddressBytes();
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                        broadcast[i] = (byte)(ip[i] | ~mask[i]);

                    endpoints.Add(new IPEndPoint(new IPAddress(broadcast), Port));
                }
            }
            catch
            {
                // Interface enumeration can fail (NIC vanishing mid-call); fall back to the
                // limited broadcast below.
            }

            if (endpoints.Count == 0)
                endpoints.Add(new IPEndPoint(IPAddress.Broadcast, Port));

            var request = new byte[PacketSize];
            request[0] = ScanRequest;
            request[1] = 0; // client group 0
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), sequence);

            foreach (var endpoint in endpoints)
            {
                try
                {
                    socket.SendTo(request, endpoint);
                }
                catch (SocketException)
                {
                    // Network unreachable mid-scan - the next pass retries.
                }
            }

            // Drain the replies window.
            var buffer = new byte[64];
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                int length;
                try
                {
                    length = socket.ReceiveFrom(buffer, ref remote);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
                {
                    continue;
                }

                if (length < PacketSize + 40 || buffer[0] != ScanResponse)
                    continue;

                var address = ((IPEndPoint)remote).Address;
                var hostName = DecodeName(buffer, PacketSize + 20, 20);
                var unitId = new byte[16];
                Array.Copy(buffer, PacketSize + 4, unitId, 0, 16);

                // Duplicate replies (one per interface broadcast) collapse by address: the last
                // one wins, which is fine - identity and name do not change between replies.
                responders.RemoveAll(r => r.Address.Equals(address));
                responders.Add((address, hostName, unitId));
            }
        }

        // One service-map query per responder; a responder without a map still lists with the
        // channel-1 fallback so the picker is never emptier than the scan proved.
        foreach (var responder in responders)
        {
            try
            {
                var serviceId = QueryServiceMap(responder.Address, sequence, out var serviceName);
                devices.Add(new IdnDevice(responder.HostName, serviceName, serviceId, responder.Address.ToString()));
            }
            catch (Exception e)
            {
                Log.Debug($"IDN discovery: service map query to {responder.Address} failed - {e.Message}");
                devices.Add(new IdnDevice(responder.HostName, "laser", 1, responder.Address.ToString()));
            }
        }

        return devices;
    }

    /** Reads a null-padded fixed-size ASCII name field. */
    private static string DecodeName(byte[] buffer, int offset, int size)
    {
        var length = 0;
        while (length < size && offset + length < buffer.Length && buffer[offset + length] != 0)
            length++;

        return Encoding.ASCII.GetString(buffer, offset, length).Trim();
    }

    /// <summary>
    /// Queries the responder's service map and returns the first laser projector service
    /// (service type 0x80, IDNVAL_STYPE_LAPRO).
    /// </summary>
    private static byte QueryServiceMap(IPAddress address, ushort sequence, out string serviceName)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        socket.ReceiveTimeout = 300;

        var request = new byte[PacketSize];
        request[0] = ServiceMapRequest;
        request[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), sequence);
        socket.SendTo(request, new IPEndPoint(address, Port));

        var buffer = new byte[64];
        var deadline = Environment.TickCount64 + 400;
        while (Environment.TickCount64 < deadline)
        {
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            int length;
            try
            {
                length = socket.ReceiveFrom(buffer, ref remote);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
            {
                break;
            }

            if (length < PacketSize + 4 || buffer[0] != ServiceMapResponse)
                continue;

            // structSize, entrySize, relayCount, serviceCount, then 24-byte entries.
            var relayCount = buffer[PacketSize + 2];
            var serviceCount = buffer[PacketSize + 3];
            var pos = PacketSize + 4 + relayCount * 24;
            for (var i = 0; i < serviceCount && pos + 24 <= length; i++, pos += 24)
            {
                var serviceId = buffer[pos];
                var serviceType = buffer[pos + 1];
                if (serviceType == 0x80) // IDNVAL_STYPE_LAPRO - laser projector service
                {
                    serviceName = DecodeName(buffer, pos + 4, 20);
                    return serviceId;
                }
            }
        }

        serviceName = "laser";
        return 1; // the reference's own fallback when no map was read: channel 1
    }

    #endregion
}
