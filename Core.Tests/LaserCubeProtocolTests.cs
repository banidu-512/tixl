using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The LaserCube (LaserOS) wire shapes per the reference client
/// (https://github.com/berkut0/LaserCubeSharp): sample-data packets, command encodings, response
/// parsing (buffer free, alive, 64-byte status with both firmware flag layouts) and the plug
/// settings' JSON round-trip. Live cube behavior (ring buffer, flow control) needs hardware.
/// </summary>
public class LaserCubeProtocolTests
{
    private static LaserPoint P(int x, int y, int r, int g, int b, int i)
    {
        return new LaserPoint { X = x, Y = y, R = r, G = g, B = b, I = i };
    }

    [Fact]
    public void DataPacket_EncodesHeaderAndLittleEndianSamples()
    {
        var samples = new (ushort, ushort, ushort, ushort, ushort)[]
                          {
                              (1000, 2000, 4095, 2048, 0),
                              (4095, 0, 0, 0, 4095),
                          };
        var packet = LaserCubeProtocol.BuildDataPacket(samples, offset: 0, count: 2,
                                                       messageSequence: 7, frameSequence: 9);

        Assert.Equal(LaserCubeProtocol.DataHeaderSize + 2 * LaserCubeProtocol.PointSize, packet.Length);
        Assert.Equal(0xa9, packet[0]);
        Assert.Equal(0, packet[1]);
        Assert.Equal(7, packet[2]);
        Assert.Equal(9, packet[3]);

        Assert.Equal(1000, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(4)));
        Assert.Equal(2000, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(6)));
        Assert.Equal(4095, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(8)));
        Assert.Equal(2048, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(10)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(12)));
        Assert.Equal(4095, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(14)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(16)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(18)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(20)));
        Assert.Equal(4095, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(22)));
    }

    [Fact]
    public void DataPacket_RejectsZeroAndOversizedCounts()
    {
        var samples = new (ushort, ushort, ushort, ushort, ushort)[200];
        Assert.Throws<ArgumentOutOfRangeException>(
            () => LaserCubeProtocol.BuildDataPacket(samples, 0, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => LaserCubeProtocol.BuildDataPacket(samples, 0, LaserCubeProtocol.MaxPointsPerPacket + 1, 0, 0));
    }

    [Fact]
    public void Commands_EncodeAsProtocolBytes()
    {
        Assert.Equal(new byte[] { 0x80, 1 }, LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.SetOutput, true));
        Assert.Equal(new byte[] { 0x80, 0 }, LaserCubeProtocol.BuildBoolean(LaserCubeProtocol.SetOutput, false));
        Assert.Equal(new byte[] { 0x8d }, LaserCubeProtocol.BuildSingle(LaserCubeProtocol.ClearRingBuffer));

        var setRate = LaserCubeProtocol.BuildSetRate(30000);
        Assert.Equal(new byte[] { 0x82 }, setRate[..1]);
        Assert.Equal(30000u, BinaryPrimitives.ReadUInt32LittleEndian(setRate.AsSpan(1)));
    }

    [Fact]
    public void Responses_Parse()
    {
        Assert.True(LaserCubeProtocol.IsAliveResponse(new byte[] { 0x27, 0 }));
        Assert.False(LaserCubeProtocol.IsAliveResponse(new byte[] { 0x27, 1 }));
        Assert.False(LaserCubeProtocol.IsAliveResponse([0x27]));

        Assert.True(LaserCubeProtocol.TryParseBufferFree(new byte[] { 0x8a, 0, 0xd2, 0x04 }, out var free));
        Assert.Equal(1234, free);
        Assert.False(LaserCubeProtocol.TryParseBufferFree(new byte[] { 0x8a, 1, 0, 0 }, out _));
        Assert.False(LaserCubeProtocol.TryParseBufferFree([0x8a], out _));
    }

    private static byte[] StatusFixture(byte firmwareMajor, byte firmwareMinor, byte flags)
    {
        var response = new byte[LaserCubeProtocol.FullInfoResponseLength];
        response[0] = 0x77;
        response[1] = 0;
        response[2] = 0; // payload version
        response[3] = firmwareMajor;
        response[4] = firmwareMinor;
        response[5] = flags;

        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(10), 30000);   // dac rate
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(14), 60000);   // max rate
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(19), 4321);    // buffer free
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(21), 5000);    // buffer size
        response[23] = 88;   // battery %
        response[24] = 0xEA; // -22 C (sbyte)
        response[25] = 3;    // WiFi server connection
        new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }.CopyTo(response, 26); // serial
        response[37] = 2;    // model number
        "Cube 4"u8.ToArray().CopyTo(response, 38);

        return response;
    }

    [Fact]
    public void Status_CurrentFlags_ParseAllFields()
    {
        var fixture = StatusFixture(firmwareMajor: 1, firmwareMinor: 13, flags: 0x01 | 0x02 | (2 << 4));
        Assert.True(LaserCubeProtocol.TryParseStatus(fixture, out var status));
        Assert.NotNull(status);

        Assert.Equal(1, status.FirmwareMajor);
        Assert.Equal(13, status.FirmwareMinor);
        Assert.True(status.OutputEnabled);
        Assert.True(status.InterlockEnabled);
        Assert.False(status.TemperatureWarning);
        Assert.False(status.OverTemperature);
        Assert.Equal(30000u, status.DacRate);
        Assert.Equal(60000u, status.MaximumDacRate);
        Assert.Equal(4321, status.ReceiveBufferFree);
        Assert.Equal(5000, status.ReceiveBufferSize);
        Assert.Equal(88, status.BatteryPercent);
        Assert.Equal(-22, status.TemperatureCelsius);
        Assert.Equal(3, status.ConnectionType);
        Assert.Equal("AABBCCDDEEFF", status.SerialNumber);
        Assert.Equal("Cube 4", status.ModelName);
    }

    [Fact]
    public void Status_OldFirmware_UsesLegacyFlagBits()
    {
        // Firmware below 1.13 reports interlock/temperature in the old flag bits.
        var fixture = StatusFixture(firmwareMajor: 0, firmwareMinor: 12, flags: 0x01 | 0x08 | 0x20);
        Assert.True(LaserCubeProtocol.TryParseStatus(fixture, out var status));
        Assert.NotNull(status);

        Assert.True(status.OutputEnabled);
        Assert.True(status.InterlockEnabled);
        Assert.True(status.OverTemperature);
        Assert.False(status.TemperatureWarning);
    }

    [Fact]
    public void Status_RejectsForeignAndTruncatedPayloads()
    {
        Assert.False(LaserCubeProtocol.TryParseStatus(new byte[32], out _));

        var wrongCommand = StatusFixture(1, 13, 0);
        wrongCommand[0] = 0x8a;
        Assert.False(LaserCubeProtocol.TryParseStatus(wrongCommand, out _));
    }

    // ------------------------------------------------------------------
    // Laser plug settings JSON
    // ------------------------------------------------------------------

    [Fact]
    public void LaserPlugSettings_LaserCubeRoundTripsThroughJson()
    {
        var plug = new LaserPlug
                       {
                           Kind = LaserPlug.Kinds.LaserCube,
                           Name = "Cube stage left",
                           Address = "192.168.1.42",
                       };
        plug.LaserCubeSettings.ScanRate = 40000;
        plug.LaserCubeSettings.MaxBrightness = 0.5f;
        plug.LaserCubeSettings.SwapColorChannels = true;
        plug.LaserCubeSettings.Keepalive = true;

        string json;
        var stringWriter = new StringWriter();
        using (var writer = new Newtonsoft.Json.JsonTextWriter(stringWriter))
        {
            plug.WriteToJson(writer);
        }

        json = stringWriter.ToString();
        var restored = LaserPlug.ReadFromJson(JObject.Parse(json));

        Assert.Equal(LaserPlug.Kinds.LaserCube, restored.Kind);
        Assert.Equal("192.168.1.42", restored.Address);
        Assert.Equal(40000, restored.LaserCube!.ScanRate);
        Assert.Equal(0.5f, restored.LaserCube.MaxBrightness);
        Assert.True(restored.LaserCube.SwapColorChannels);
        Assert.True(restored.LaserCube.Keepalive);
    }

    [Fact]
    public void LaserPlugSettings_LaserCubeDefaultsSurviveMinimalJson()
    {
        var restored = LaserPlug.ReadFromJson(JObject.Parse("{\"Kind\":\"LaserCube\",\"Name\":\"Cube\"}"));

        Assert.Equal(LaserPlug.Kinds.LaserCube, restored.Kind);
        Assert.Equal(1f, restored.LaserCubeSettings.MaxBrightness);
        Assert.False(restored.LaserCubeSettings.Keepalive);
        Assert.False(restored.LaserCubeSettings.SwapColorChannels);
    }

    // ------------------------------------------------------------------
    // Stream creation wiring
    // ------------------------------------------------------------------

    [Fact]
    public void LaserOutputStream_CreateBuildsLaserCubeStream()
    {
        var plug = new LaserPlug { Kind = LaserPlug.Kinds.LaserCube, Name = "Cube" };
        using (var stream = LaserOutputStream.Create(plug))
        {
            Assert.NotNull(stream);
            Assert.False(stream!.IsConnected); // no cube hardware in the test run
        }
    }

    [Fact]
    public void PointConversion_DocumentRangeMapping()
    {
        // The 12-bit conversion lives in the stream's private ConvertSamples; this pins the
        // expected mapping the tests above rely on: 16-bit signed field -> 12-bit unsigned.
        var x16 = -32768;
        Assert.Equal(0, (x16 + 32768) >> 4);
        Assert.Equal(4095, (32767 + 32768) >> 4);
        Assert.Equal(2048, (0 + 32768) >> 4);
        Assert.Equal(4095, 65535 >> 4); // colors: high 12 bits of the 16-bit value
    }

// ------------------------------------------------------------------
// Model presets: the spec-driven part of the projector-setup thinking
// ------------------------------------------------------------------

[Fact]
public void LaserPlug_ModelNameRoundTripsThroughJson()
{
    var plug = new LaserPlug { Kind = LaserPlug.Kinds.EtherDream, Name = "Stage left", ModelName = "Kvant ATOM XR 30 2.0" };

    var stringWriter = new StringWriter();
    using (var writer = new Newtonsoft.Json.JsonTextWriter(stringWriter))
    {
        plug.WriteToJson(writer);
    }

    var json = stringWriter.ToString();
    var restored = LaserPlug.ReadFromJson(JObject.Parse(json));
    Assert.Equal("Kvant ATOM XR 30 2.0", restored.ModelName);

    // A plug without a model writes no Model key and reads back empty.
    var anonymous = new LaserPlug { Kind = LaserPlug.Kinds.EtherDream, Name = "X" };
    var stringWriter2 = new StringWriter();

    using (var writer = new Newtonsoft.Json.JsonTextWriter(stringWriter2))
    {
        anonymous.WriteToJson(writer);
    }

    Assert.DoesNotContain("\"Model\"", stringWriter2.ToString());
    Assert.Equal(string.Empty, LaserPlug.ReadFromJson(JObject.Parse(stringWriter2.ToString())).ModelName);
}

[Fact]
public void OutputDefinition_LaserModelNameRoundTripsThroughJson()
{
    var output = new OutputDefinition { Name = "L1", Kind = OutputDefinition.Kinds.Laser, LaserModelName = "Kvant ATOM XR 30 2.0" };
    var stringWriter = new StringWriter();
    using (var writer = new Newtonsoft.Json.JsonTextWriter(stringWriter))
    {
        output.WriteToJson(writer);
    }

    Assert.Contains("LaserModel", stringWriter.ToString());
    var restored = OutputDefinition.ReadFromJson(JObject.Parse(stringWriter.ToString()));
    Assert.Equal("Kvant ATOM XR 30 2.0", restored.LaserModelName);

    // An output without a model writes no key and reads back empty.
    var anonymous = new OutputDefinition { Name = "L2", Kind = OutputDefinition.Kinds.Laser };
    var stringWriter2 = new StringWriter();
    using (var writer = new Newtonsoft.Json.JsonTextWriter(stringWriter2))
    {
        anonymous.WriteToJson(writer);
    }

    var restored2 = OutputDefinition.ReadFromJson(JObject.Parse(stringWriter2.ToString()));
    Assert.Equal(string.Empty, restored2.LaserModelName);
}

[Fact]
public void SafeZoneFit_SuggestedOverMaxScalesTheZoneAroundItsCenter()
{
    var settings = new LaserProcessingSettings();
    settings.Safety.SafeZoneCenterX = 5000f;
    settings.Safety.SafeZoneCenterY = -2000f;

    // 30° suggested on a 40° projector = the middle 75% of the field.
    var scale = settings.Safety.FitSafeZoneToScanAngle(30f, 40f);

    Assert.Equal(0.75f, scale, 3f);
    Assert.Equal(65534f * 0.75f, settings.Safety.SafeZoneWidth, 1f);
    Assert.Equal(65534f * 0.75f, settings.Safety.SafeZoneHeight, 1f);
    Assert.Equal(5000f, settings.Safety.SafeZoneCenterX); // the centre stays the show's decision
    Assert.Equal(-2000f, settings.Safety.SafeZoneCenterY);
}

[Fact]
public void SafeZoneFit_WithoutASpecLeavesTheZoneAlone()
{
    var settings = new LaserProcessingSettings();
    settings.Safety.SafeZoneWidth = 12345f;

    Assert.Equal(0f, settings.Safety.FitSafeZoneToScanAngle(0f, 40f));      // no suggested angle
    Assert.Equal(0f, settings.Safety.FitSafeZoneToScanAngle(30f, 0f));      // no max angle
    Assert.Equal(0f, settings.Safety.FitSafeZoneToScanAngle(float.NaN, 40f)); // garbage
    Assert.Equal(12345f, settings.Safety.SafeZoneWidth);
}

[Fact]
public void SafeZoneFit_ClampsToTheField()
{
    var settings = new LaserProcessingSettings();
    // A suggested angle above max cannot exceed the scanner field.
    settings.Safety.FitSafeZoneToScanAngle(80f, 40f);
    Assert.Equal(65534f, settings.Safety.SafeZoneWidth);
}

}
