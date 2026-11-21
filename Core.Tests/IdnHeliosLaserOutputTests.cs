using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The IDN wire encoder and the Helios/IDN laser plug settings: header layout, config cadence,
/// MTU chunking with chained timestamps, the channel-close packet and the device settings' JSON
/// round-trip. The transports' live behavior (USB polling, UDP pacing) needs hardware; the
/// protocol-level checks here pin the shapes they encode.
/// </summary>
public class IdnHeliosLaserOutputTests
{
    private static LaserPoint P(int x, int y, int r, int g, int b, int i)
    {
        return new LaserPoint { X = x, Y = y, R = r, G = g, B = b, I = i };
    }

    // ------------------------------------------------------------------
    // IDN wire encoding
    // ------------------------------------------------------------------

    [Fact]
    public void IdnEncodeFrame_SinglePacketWithConfig_WritesProtocolAccurateHeader()
    {
        var points = new LaserPoint[24];
        for (var i = 0; i < points.Length; i++)
            points[i] = P(1000 + i, -2000 - i, 65535, 32768, 0, 40000);

        var sequence = (ushort)100;
        var timestamp = 5000u;
        var datagrams = IdnProtocol.EncodeFrame(points, 30000, serviceId: 1, includeConfig: true,
                                                ref sequence, ref timestamp);

        var packet = Assert.Single(datagrams);
        Assert.Equal(4 + 8 + 20 + 4 + 24 * 8, packet.Length);

        Assert.Equal(0x40, packet[0]); // realtime channel message
        Assert.Equal(0, packet[1]);    // client group 0
        Assert.Equal(100, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));

        // totalSize counts everything after the packet header.
        Assert.Equal(packet.Length - 4, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4)));
        Assert.Equal(0xC001, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6))); // channelmsg|config|ch 0|wave

        Assert.Equal(5000u, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8)));

        // Channel config: word count 4, routing|match, service 1, LPGRF continuous, XYRGBI descriptors.
        Assert.Equal(4, packet[12]);
        Assert.Equal(0x21, packet[13]);
        Assert.Equal(1, packet[14]);
        Assert.Equal(0x01, packet[15]);
        Assert.Equal(0x4200, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(16))); // X
        Assert.Equal(0x4010, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(18))); // 16-bit precision
        Assert.Equal(0x4210, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(20))); // Y
        Assert.Equal(0x4010, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(22))); // 16-bit precision
        Assert.Equal(0x527E, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(24))); // red 638 nm
        Assert.Equal(0x5214, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(26))); // green 532 nm
        Assert.Equal(0x51CC, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(28))); // blue 460 nm
        Assert.Equal(0x5C10, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(30))); // intensity

        // Sample chunk header: match flags in the top byte, 24 samples at 30 kpps = 800 us.
        Assert.Equal((0x20u << 24) | 800, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(32)));

        // Samples: X/Y big-endian signed, colors/intensity as high bytes.
        Assert.Equal(1000, BinaryPrimitives.ReadInt16BigEndian(packet.AsSpan(36)));
        Assert.Equal(-2000, BinaryPrimitives.ReadInt16BigEndian(packet.AsSpan(38)));
        Assert.Equal(0xFF, packet[40]);
        Assert.Equal(0x80, packet[41]);
        Assert.Equal(0, packet[42]);
        Assert.Equal(0x9C, packet[43]); // 40000 >> 8

        // The encoder advanced the session state across its packets.
        Assert.Equal((ushort)101, sequence);
        Assert.Equal(5800u, timestamp);
    }

    [Fact]
    public void IdnEncodeFrame_WithoutConfig_LeavesConfigFlagAndBlockOut()
    {
        var points = new LaserPoint[30];
        for (var i = 0; i < points.Length; i++)
            points[i] = P(i, i, 65535, 65535, 65535, 65535);

        var sequence = (ushort)7;
        var timestamp = 0u;
        var datagrams = IdnProtocol.EncodeFrame(points, 30000, serviceId: 2, includeConfig: false,
                                                ref sequence, ref timestamp);

        var packet = Assert.Single(datagrams);
        Assert.Equal(4 + 8 + 4 + 30 * 8, packet.Length);
        Assert.Equal(0x8101, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6))); // channel 1, no config flag
        // totalSize counts everything after the packet header: message + chunk + samples.
        Assert.Equal(8 + 4, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4)) - 30 * 8);
    }

    [Fact]
    public void IdnEncodeFrame_LargeFrame_SplitsAtMtuWithChainedTimestamps()
    {
        var points = new LaserPoint[5000];
        for (var i = 0; i < points.Length; i++)
            points[i] = P(100, 200, 65535, 0, 0, 65535);

        var sequence = (ushort)50;
        var timestamp = 100000u;
        var datagrams = IdnProtocol.EncodeFrame(points, 30000, serviceId: 3, includeConfig: true,
                                                ref sequence, ref timestamp);

        Assert.True(datagrams.Count > 1, "a 5000-sample frame must split across packets");
        var totalSamples = 0;
        var expectedTimestamp = 100000u;
        var expectedSequence = 50;
        var configSeen = false;
        var configCounted = false;
        foreach (var packet in datagrams)
        {
            Assert.True(packet.Length <= IdnProtocol.MaxMessageLength, "datagram must stay inside the MTU budget");

            var totalSize = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4));
            Assert.Equal(packet.Length - 4, totalSize);
            Assert.Equal(expectedSequence, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
            Assert.Equal(expectedTimestamp, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8)));

            var contentId = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6));
            Assert.Equal(0x8201, contentId & 0xBFFF); // channel 2 + wave, modulo the config flag
            if ((contentId & 0x4000) != 0)
                configSeen = true;

            var samples = (packet.Length - 4 - 8 - (configSeen && !configCounted ? 20 : 0) - 4) / 8;
            configCounted = true;
            totalSamples += samples;
            expectedTimestamp += (uint)((ulong)samples * 1_000_000 / 30000);
            expectedSequence++;
        }

        Assert.True(configSeen, "the config leads the first packet only");
        Assert.Equal(5000, totalSamples);
        // The reference floors each chunk's duration independently, so the chained end
        // timestamp sits a few us below the idealized total-frame duration.
        Assert.Equal(expectedTimestamp, timestamp);
    }

    [Fact]
    public void IdnBuildClose_SendsChannelCloseWithVoidChunk()
    {
        var packet = IdnProtocol.BuildClose(serviceId: 5, sequence: 9);

        Assert.Equal(4 + 8 + 20, packet.Length);
        Assert.Equal(0x40, packet[0]);
        Assert.Equal(9, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
        var contentId = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6));
        Assert.Equal(0x8000 | 0x4000 | (4 << 8) | 0x00, contentId);
        Assert.Equal(0, packet[PacketPos_WordCount]);
        Assert.Equal(IdnProtocol.ChannelConfigClose, packet[PacketPos_WordCount + 1]);
        Assert.Equal(5, packet[PacketPos_WordCount + 2]);
    }

    private const int PacketPos_WordCount = 12;

    // ------------------------------------------------------------------
    // Laser plug settings JSON
    // ------------------------------------------------------------------

    [Fact]
    public void LaserPlugSettings_HeliosAndIdnRoundTripThroughJson()
    {
        var plug = new LaserPlug
                       {
                           Kind = LaserPlug.Kinds.Idn,
                           Name = "FB4 front",
                           Address = "192.168.4.30",
                           Port = IdnProtocol.Port,
                       };
        plug.HeliosSettings.ScanRate = 40000;
        plug.HeliosSettings.MaxBrightness = 0.5f;
        plug.HeliosSettings.SwapColorChannels = true;
        plug.IdnSettings.ScanRate = 60000;
        plug.IdnSettings.MaxBrightness = 0.25f;
        plug.IdnSettings.SwapColorChannels = true;
        plug.IdnSettings.Channel = 3;
        plug.IdnSettings.Keepalive = true;

        string json;
        var stringWriter = new StringWriter();
        using (var writer = new Newtonsoft.Json.JsonTextWriter(stringWriter))
        {
            plug.WriteToJson(writer);
        }

        json = stringWriter.ToString();
        var restored = LaserPlug.ReadFromJson(JObject.Parse(json));

        Assert.Equal(LaserPlug.Kinds.Idn, restored.Kind);
        Assert.Equal("192.168.4.30", restored.Address);
        Assert.Equal(IdnProtocol.Port, restored.Port);
        Assert.Equal(40000, restored.Helios!.ScanRate);
        Assert.Equal(0.5f, restored.Helios.MaxBrightness);
        Assert.True(restored.Helios.SwapColorChannels);
        Assert.Equal(60000, restored.Idn!.ScanRate);
        Assert.Equal(0.25f, restored.Idn.MaxBrightness);
        Assert.True(restored.Idn.SwapColorChannels);
        Assert.Equal(3, restored.Idn.Channel);
        Assert.True(restored.Idn.Keepalive);
    }

    [Fact]
    public void LaserPlugSettings_DefaultsSurviveMinimalJson()
    {
        var restored = LaserPlug.ReadFromJson(JObject.Parse("{\"Kind\":\"Helios\",\"Name\":\"Helios\"}"));

        Assert.Equal(LaserPlug.Kinds.Helios, restored.Kind);
        // Blocks absent from the JSON stay null until the lazy accessors materialize them.
        Assert.Null(restored.Helios);
        Assert.Equal(1f, restored.HeliosSettings.MaxBrightness);
        Assert.Equal(1f, restored.IdnSettings.MaxBrightness);
        Assert.False(restored.IdnSettings.Keepalive);
    }

    // ------------------------------------------------------------------
    // Stream creation wiring
    // ------------------------------------------------------------------

    [Fact]
    public void LaserOutputStream_CreateBuildsStreamsForNewKinds()
    {
        var heliosPlug = new LaserPlug { Kind = LaserPlug.Kinds.Helios, Name = "Helios" };
        using (var helios = LaserOutputStream.Create(heliosPlug))
        {
            Assert.NotNull(helios);
            Assert.False(helios!.IsConnected); // no DAC hardware in the test run
        }

        var idnPlug = new LaserPlug { Kind = LaserPlug.Kinds.Idn, Name = "IDN" };
        using (var idn = LaserOutputStream.Create(idnPlug))
        {
            Assert.NotNull(idn);
            Assert.False(idn!.IsConnected);
        }
    }
}
