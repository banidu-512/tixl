#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using T3.Core.DataTypes;
using T3.Core.Logging;

namespace T3.Core.Output;

/// <summary>
/// Wicked Lasers LaserCube (LaserOS) wire protocol over UDP, per the reference client
/// (https://github.com/berkut0/LaserCubeSharp): discovery broadcasts on 45456, commands and
/// replies on 45457, sample data and buffer feedback on 45458. Samples are 12-bit unsigned
/// (0..4095) for all five channels, packed 10 bytes per point, up to 140 points per data packet;
/// the device holds them in a ring buffer it plays at the configured DAC rate, and reports the
/// free space back when buffer replies are enabled.
/// </summary>
public static class LaserCubeProtocol
{
    public const int AlivePort = 45456;
    public const int CommandPort = 45457;
    public const int DataPort = 45458;

    // Command bytes.
    internal const byte GetAlive = 0x27;
    internal const byte GetFullInfo = 0x77;
    internal const byte EnableBufferReplies = 0x78;
    internal const byte SetOutput = 0x80;
    internal const byte SetRate = 0x82;
    internal const byte GetBufferFree = 0x8a;
    internal const byte ClearRingBuffer = 0x8d;
    internal const byte SampleData = 0xa9;

    /** Data packet: 4-byte header + up to 140 ten-byte samples. */
    internal const int PointSize = 10;
    internal const int DataHeaderSize = 4;
    internal const int MaxPointsPerPacket = 140;
    internal const int MaxPacketsPerBurst = 20;

    /** The status payload the firmware answers GetFullInfo with. */
    internal const int FullInfoResponseLength = 64;
    internal const int BufferFreeResponseLength = 4;

    /** The session's flow-control headroom: frames are only accepted when the device's free
        space passes this much after them (the reference client's default). */
    internal const int MinimumBufferFree = 1000;

    /** Bursts pause this long when no buffer reply arrived, so the device can drain. */
    internal const int BurstRecoveryDelayMs = 10;

    public static byte[] BuildBoolean(byte command, bool enabled) => [command, enabled ? (byte)1 : (byte)0];

    public static byte[] BuildSingle(byte command) => [command];

    public static byte[] BuildSetRate(uint rate)
    {
        var command = new byte[5];
        command[0] = SetRate;
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(1), rate);
        return command;
    }

    /// <summary>
    /// One sample-data packet: [0xa9, 0, messageSequence, frameSequence] followed by up to 140
    /// ten-byte samples (X, Y, R, G, B as little-endian uint16, 12-bit range).
    /// </summary>
    public static byte[] BuildDataPacket(ReadOnlySpan<(ushort X, ushort Y, ushort R, ushort G, ushort B)> samples,
                                         int offset, int count, byte messageSequence, byte frameSequence)
    {
        if (count is 0 or > MaxPointsPerPacket || offset + count > samples.Length)
            throw new ArgumentOutOfRangeException(nameof(count), count, $"A data packet takes 1..{MaxPointsPerPacket} samples inside the buffer.");

        var packet = new byte[DataHeaderSize + count * PointSize];
        packet[0] = SampleData;
        packet[1] = 0;
        packet[2] = messageSequence;
        packet[3] = frameSequence;

        for (var i = 0; i < count; i++)
        {
            var s = samples[offset + i];
            var pos = DataHeaderSize + i * PointSize;
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(pos, 2), s.X);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(pos + 2, 2), s.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(pos + 4, 2), s.R);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(pos + 6, 2), s.G);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(pos + 8, 2), s.B);
        }

        return packet;
    }

    public static bool IsAliveResponse(ReadOnlySpan<byte> response) =>
        response.Length == 2 && response[0] == GetAlive && response[1] == 0;

    public static bool TryParseBufferFree(ReadOnlySpan<byte> response, out ushort bufferFree)
    {
        bufferFree = 0;
        if (response.Length != BufferFreeResponseLength || response[0] != GetBufferFree || response[1] != 0)
            return false;

        bufferFree = BinaryPrimitives.ReadUInt16LittleEndian(response[2..4]);
        return true;
    }

    /// <summary>A parsed GetFullInfo payload - the device facts the plug card and picker show.</summary>
    public sealed record LaserCubeStatus(
        byte FirmwareMajor,
        byte FirmwareMinor,
        bool OutputEnabled,
        bool InterlockEnabled,
        bool TemperatureWarning,
        bool OverTemperature,
        uint DacRate,
        uint MaximumDacRate,
        ushort ReceiveBufferFree,
        ushort ReceiveBufferSize,
        byte BatteryPercent,
        sbyte TemperatureCelsius,
        byte ConnectionType,
        string SerialNumber,
        string ModelName);

    /// <summary>
    /// Parses the 64-byte GetFullInfo payload; layout and flag semantics follow the reference
    /// client (firmware &lt; 1.13 reports the old interlock/temperature flag bits). False for
    /// anything else - truncated, foreign, or a different command's echo.
    /// </summary>
    public static bool TryParseStatus(ReadOnlySpan<byte> response, out LaserCubeStatus? status)
    {
        status = null;
        if (response.Length != FullInfoResponseLength || response[0] != GetFullInfo || response[1] != 0 || response[2] != 0)
            return false;

        var firmwareMajor = response[3];
        var firmwareMinor = response[4];
        var flags = response[5];
        var currentFlags = firmwareMajor > 0 || firmwareMinor >= 13;

        var modelNameBytes = response[38..64];
        var terminator = modelNameBytes.IndexOf((byte)0);
        if (terminator >= 0)
            modelNameBytes = modelNameBytes[..terminator];

        status = new LaserCubeStatus(
            FirmwareMajor: firmwareMajor,
            FirmwareMinor: firmwareMinor,
            OutputEnabled: (flags & 0x01) != 0,
            InterlockEnabled: (flags & (currentFlags ? 0x02 : 0x08)) != 0,
            TemperatureWarning: (flags & (currentFlags ? 0x04 : 0x10)) != 0,
            OverTemperature: (flags & (currentFlags ? 0x08 : 0x20)) != 0,
            DacRate: BinaryPrimitives.ReadUInt32LittleEndian(response[10..14]),
            MaximumDacRate: BinaryPrimitives.ReadUInt32LittleEndian(response[14..18]),
            ReceiveBufferFree: BinaryPrimitives.ReadUInt16LittleEndian(response[19..21]),
            ReceiveBufferSize: BinaryPrimitives.ReadUInt16LittleEndian(response[21..23]),
            BatteryPercent: response[23],
            TemperatureCelsius: unchecked((sbyte)response[24]),
            ConnectionType: response[25],
            SerialNumber: Convert.ToHexString(response[26..32]),
            ModelName: Encoding.UTF8.GetString(modelNameBytes));
        return true;
    }

    /// <summary>A scanned LaserCube: what the plug picker shows and where to stream.</summary>
    public sealed record LaserCubeDevice(string ModelName, string SerialNumber, string Ip, uint DacRate, uint MaximumDacRate);

    #region Discovery

    /// <summary>
    /// One scan pass: alive + full-info broadcast requests through the limited broadcast and every
    /// IPv4 interface's directed broadcast, alive responders queried for their status directly.
    /// Blocking up to ~<paramref name="timeoutMs"/> - run it on a background thread (the plug
    /// picker polls a cached result).
    /// </summary>
    public static List<LaserCubeDevice> ScanForDevices(int timeoutMs = 900)
    {
        var devices = new List<LaserCubeDevice>();
        var statuses = new Dictionary<IPAddress, LaserCubeStatus>();

        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                                  {
                                      EnableBroadcast = true,
                                  })
        {
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            socket.ReceiveTimeout = 100;

            var endpoints = CollectBroadcastEndpoints();
            var alive = new[] { GetAlive };
            var fullInfo = new[] { GetFullInfo };

            // Two repetitions: an earlier one is lost to ARP/roaming too often to trust.
            for (var repetition = 0; repetition < 2; repetition++)
            {
                foreach (var endpoint in endpoints)
                {
                    try
                    {
                        socket.SendTo(alive, new IPEndPoint(endpoint.Address, AlivePort));
                        socket.SendTo(fullInfo, new IPEndPoint(endpoint.Address, CommandPort));
                    }
                    catch (SocketException)
                    {
                        // Network unreachable mid-scan - the next pass retries.
                    }
                }
            }

            var buffer = new byte[128];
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

                var source = ((IPEndPoint)remote).Address;
                if (IsAliveResponse(buffer.AsSpan(0, length)))
                {
                    // The cube answered the alive broadcast - ask it directly for its status.
                    try { socket.SendTo(fullInfo, new IPEndPoint(source, CommandPort)); }
                    catch (SocketException) { }
                }
                else if (TryParseStatus(buffer.AsSpan(0, length), out var status) && status != null)
                {
                    statuses[source] = status;
                }
            }
        }

        foreach (var pair in statuses)
        {
            devices.Add(new LaserCubeDevice(pair.Value.ModelName, pair.Value.SerialNumber,
                                            pair.Key.ToString(), pair.Value.DacRate, pair.Value.MaximumDacRate));
        }

        return devices;
    }

    /// <summary>The limited broadcast plus every interface's directed broadcast (cross-subnet cubes).</summary>
    internal static List<IPAddress> CollectBroadcastEndpoints()
    {
        var endpoints = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.IPv4Mask == null)
                        continue;

                    var ip = address.Address.GetAddressBytes();
                    var mask = address.IPv4Mask.GetAddressBytes();
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                        broadcast[i] = (byte)(ip[i] | ~mask[i]);

                    var endpoint = new IPAddress(broadcast);
                    if (!endpoints.Contains(endpoint))
                        endpoints.Add(endpoint);
                }
            }
        }
        catch
        {
            // Interface enumeration can fail (NIC vanishing mid-call); the limited broadcast stays.
        }

        return endpoints;
    }

    #endregion
}
