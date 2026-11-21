#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LibUsbDotNet;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;
using T3.Core.DataTypes;
using T3.Core.Logging;

namespace T3.Core.Output;

/// <summary>
/// A Helios Laser DAC over USB (VID 0x1209 / PID 0xE500) speaking the DAC's native protocol:
/// control packets on the interrupt endpoints (status, stop, shutter, name) and 12-bit packed
/// sample frames on the bulk endpoint. Port of the SDK's MIT-licensed C# device class
/// (https://github.com/Grix/helios_dac) onto LibUsbDotNet 3, which supplies the libusb-1.0
/// natives for Windows/Linux/macOS through its package.
/// </summary>
public sealed class HeliosUsbDac : IDisposable
{
    public const int VendorId = 0x1209;
    public const int ProductId = 0xE500;

    /// <summary>The frame a Helios DAC accepts is at most 4096 points (one bulk transfer).</summary>
    public const int MaxPoints = 0x1000;

    /// <summary>The frame rate the DAC accepts, in points per second (u16 field in the frame trailer).</summary>
    public const int MinPointRate = 7;
    public const int MaxPointRate = 0xFFFF;

    /// <summary>Endpoint transfer timeouts (ms). The DAC answers control reads within a few ms
    /// while healthy; a timeout surfaces as a failure the stream treats as a lost device.</summary>
    private const int StatusTimeoutMs = 50;
    private const int ControlTimeoutMs = 64;

    // Interrupt endpoint control opcodes; the DAC answers request R with R|0x80.
    private const byte OpStop = 0x01;
    private const byte OpSetShutter = 0x02;
    private const byte OpGetStatus = 0x03;
    private const byte OpGetName = 0x05;

    // Endpoints of the standard Helios configuration (claim interface 0, alternate setting 1).
    private const ReadEndpointID InterruptReadEndpoint = ReadEndpointID.Ep03;
    private const WriteEndpointID InterruptWriteEndpoint = WriteEndpointID.Ep06;
    private const WriteEndpointID BulkWriteEndpoint = WriteEndpointID.Ep02;
    private const int ControlPacketSize = 32;

    /// <summary>A frame's wire size must avoid the DAC's transfer-size bug (sizes congruent to
    /// 45 mod 64 are missed by the MCU); the SDK's workaround drops one point and rescales the
    /// rate so the frame duration is unchanged.</summary>
    private const int BugFramePoints = 45;

    private readonly object _sync = new();
    private readonly IUsbDevice _device;
    private readonly UsbEndpointWriter _interruptWriter;
    private readonly UsbEndpointReader _interruptReader;
    private readonly UsbEndpointWriter _bulkWriter;

    private bool _disposed;

    private HeliosUsbDac(IUsbDevice device)
    {
        _device = device;
        device.Open();

        if (!device.ClaimInterface(0))
            throw new InvalidOperationException("Could not claim the Helios DAC's USB interface - is another application using it?");

        try
        {
            device.SetAltInterface(1);
        }
        catch
        {
            // Firmware variants without the alternate setting still work on interface 0.
        }

        _interruptWriter = device.OpenEndpointWriter(InterruptWriteEndpoint, EndpointType.Interrupt);
        _interruptReader = device.OpenEndpointReader(InterruptReadEndpoint, ControlPacketSize, EndpointType.Interrupt);
        _bulkWriter = device.OpenEndpointWriter(BulkWriteEndpoint, EndpointType.Bulk);
    }

    /// <summary>
    /// Opens the connected Helios DAC matching <paramref name="name"/> (the DAC's reported USB
    /// name; empty picks the first device). Returns null when no matching DAC is reachable - the
    /// stream reports that as its connection status instead of throwing past the driver.
    /// </summary>
    public static HeliosUsbDac? TryOpen(string name)
    {
        if (!EnsureLibUsbAvailable())
            return null;

        try
        {
            HeliosUsbDac? match = null;
            foreach (var dac in EnumerateDacs())
            {
                if (match == null && (string.IsNullOrWhiteSpace(name) || string.Equals(dac.Name, name, StringComparison.OrdinalIgnoreCase)))
                    match = dac.Dac;
                else if (dac.Dac != null)
                    dac.Dac.Dispose();
            }

            return match;
        }
        catch (Exception e)
        {
            Log.Debug($"Helios stream: USB enumeration failed - {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// True when libusb-1.0 is loadable on this machine. Every libusb entry point goes through
    /// this probe: creating a <c>UsbContext</c> with the native missing throws from its
    /// constructor, and the library's own finalizer then takes the whole process down with it -
    /// the probe keeps a missing optional native a soft condition instead of a fatal one.
    /// </summary>
    private static bool EnsureLibUsbAvailable()
    {
        if (Volatile.Read(ref _libUsbAvailable) != 0)
            return true;

        lock (_libUsbLock)
        {
            if (Volatile.Read(ref _libUsbAvailable) != 0)
                return true;

            try
            {
                // The Windows build ships libusb-1.0.dll in Dependencies; on Linux the distro
                // package or the vendored .so provides it. The handle stays loaded - LibUsbDotNet
                // resolves the same module by name afterwards.
                if (!NativeLibrary.TryLoad("libusb-1.0", out var handle)
                    && !NativeLibrary.TryLoad("libusb-1.0.so.1", out handle)
                    && !NativeLibrary.TryLoad("libusb-1.0.0.dylib", out handle))
                {
                    if (Interlocked.Exchange(ref _libUsbMissingLogged, 1) == 0)
                        Log.Warning("Helios stream: libusb-1.0 is not available on this machine - Helios USB support is inactive.");
                    return false;
                }

                Volatile.Write(ref _libUsbAvailable, 1);
                return true;
            }
            catch (Exception e)
            {
                if (Interlocked.Exchange(ref _libUsbMissingLogged, 1) == 0)
                    Log.Warning($"Helios stream: libusb-1.0 could not be loaded ({e.Message}) - Helios USB support is inactive.");
                return false;
            }
        }
    }

    private static readonly object _libUsbLock = new();
    private static int _libUsbAvailable;
    private static int _libUsbMissingLogged;

    /// <summary>The DAC's reported name, or the indexed fallback the enumeration gave it.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>
    /// Polls the status endpoint until the DAC reports ready - it can and sometimes will answer
    /// not-ready on the first poll (the SDK requires polling before every frame), bounded by
    /// <paramref name="timeoutMs"/>. False when the DAC never became ready in time.
    /// </summary>
    public bool WaitReady(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (IsReady())
                return true;

            Thread.Sleep(2);
        }

        return false;
    }

    /// <summary>One status poll: the DAC answers request 0x03 with 0x83 and a ready flag.</summary>
    public bool IsReady()
    {
        lock (_sync)
        {
            return RequestStatus(OpGetStatus, out var response) && response.Length > 1 && response[1] != 0;
        }
    }

    /// <summary>
    /// Writes one frame (up to 4096 points) to play at <paramref name="pointRate"/> points per
    /// second, repeating until the next frame arrives. The bulk transfer blocks for up to tens
    /// of ms - call from a send thread. Throws when the transfer fails (lost device); the
    /// stream's reconnect handles it.
    /// </summary>
    public void WriteFrame(ReadOnlySpan<LaserPoint> points, int pointRate)
    {
        var count = points.Length;
        if (count > MaxPoints)
            throw new ArgumentException($"Helios DAC frames take at most {MaxPoints} points, got {count}.");

        if (count == 0)
            return;

        var rate = Math.Clamp(pointRate, MinPointRate, MaxPointRate);

        lock (_sync)
        {
            // The SDK's workaround for the MCU's transfer-size bug.
            var wirePoints = count;
            var wireRate = rate;
            if ((count - BugFramePoints) % 64 == 0)
            {
                wirePoints = count - 1;
                wireRate = (int)Math.Round(rate * (double)wirePoints / count);
            }

            var buffer = _frameBuffer;
            var pos = 0;
            for (var i = 0; i < wirePoints; i++)
            {
                var p = points[i];
                // ILDA-style 16-bit signed field (TiXL's LaserPoint) onto the DAC's 12-bit
                // unsigned one: offset by half range, take the high 12 bits.
                var x = (p.X + 32768) >> 4;
                var y = (p.Y + 32768) >> 4;
                buffer[pos++] = (byte)(x >> 4);
                buffer[pos++] = (byte)(((x & 0x0F) << 4) | (y >> 8));
                buffer[pos++] = (byte)(y & 0xFF);
                buffer[pos++] = (byte)(Math.Clamp(p.R, 0, 65535) >> 8);
                buffer[pos++] = (byte)(Math.Clamp(p.G, 0, 65535) >> 8);
                buffer[pos++] = (byte)(Math.Clamp(p.B, 0, 65535) >> 8);
                buffer[pos++] = (byte)(Math.Clamp(p.I, 0, 65535) >> 8);
            }

            buffer[pos++] = (byte)(wireRate & 0xFF);
            buffer[pos++] = (byte)((wireRate >> 8) & 0xFF);
            buffer[pos++] = (byte)(wirePoints & 0xFF);
            buffer[pos++] = (byte)((wirePoints >> 8) & 0xFF);
            buffer[pos++] = 0; // flags: repeat the frame until the next one arrives

            // The SDK's transfer timeout: 8 ms base + 1 ms per 32 bytes.
            var errorCode = _bulkWriter.Write(buffer, 0, pos, 8 + (pos >> 5), out var transferLength);
            if (errorCode != Error.Success || transferLength != pos)
                throw new InvalidOperationException($"Helios DAC frame transfer failed ({errorCode}, {transferLength}/{pos} bytes).");
        }
    }

    /// <summary>Stops output, blanks the beam and centers the scanners (the DAC's own stop).</summary>
    public void Stop()
    {
        lock (_sync)
        {
            SendControl(OpStop);
        }
    }

    /// <summary>Opens (1) or closes (0) the DAC's shutter output pin.</summary>
    public void SetShutter(bool open)
    {
        lock (_sync)
        {
            SendControl(OpSetShutter, (byte)(open ? 1 : 0));
        }
    }

    /// <summary>Releases the USB interface. Reconnects go through <see cref="TryOpen"/> again.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
        }

        try
        {
            _device.Close();
        }
        catch
        {
            // The device may already be gone (unplugged).
        }
    }

    /// <summary>Fire-and-forget control write (stop, shutter): the DAC does not answer these.</summary>
    private void SendControl(byte request, byte payload = 0)
    {
        _controlPacket[0] = request;
        _controlPacket[1] = payload;
        _interruptWriter.Write(_controlPacket, 0, 2, ControlTimeoutMs, out _);
    }

    /// <summary>One interrupt-endpoint request/response exchange (status, name): the DAC answers
    /// request R with R|0x80 followed by the payload; anything else is treated as no answer.</summary>
    private bool RequestStatus(byte request, out byte[] response)
    {
        response = Array.Empty<byte>();
        _controlPacket[0] = request;
        _controlPacket[1] = 0;

        var errorCode = _interruptWriter.Write(_controlPacket, 0, 2, StatusTimeoutMs, out var written);
        if (errorCode != Error.Success || written != 2)
            return false;

        errorCode = _interruptReader.Read(_readBuffer, StatusTimeoutMs, out var read);
        if (errorCode != Error.Success || read < 2 || _readBuffer[0] != (request | 0x80))
            return false;

        response = new byte[read];
        Array.Copy(_readBuffer, response, read);
        return true;
    }

    private readonly byte[] _controlPacket = new byte[2];
    private readonly byte[] _readBuffer = new byte[ControlPacketSize];
    private readonly byte[] _frameBuffer = new byte[MaxPoints * 7 + 5];

    #region Enumeration

    /// <summary>
    /// One found DAC: its name (read from the hardware while it was briefly opened) and the open
    /// device when the caller wants to keep it. Enumeration opens every DAC for its name read -
    /// a DAC a running stream already holds fails to open and keeps its indexed fallback name.
    /// </summary>
    public readonly record struct FoundDac(string Name, HeliosUsbDac? Dac);

    /// <summary>
    /// Lists every connected Helios DAC, each briefly opened for its name. The caller owns the
    /// returned handles: keep the one to stream to and dispose the rest (see <see cref="TryOpen"/>),
    /// or dispose all when only the names were needed. One shared USB context per call: libusb
    /// init enumerates the bus, which costs a few ms - the plug picker caches the result, so this
    /// runs at most every couple of seconds.
    /// </summary>
    public static IReadOnlyList<FoundDac> EnumerateDacs()
    {
        var found = new List<FoundDac>();
        if (!EnsureLibUsbAvailable())
            return found;

        using var context = new UsbContext();
        context.SetDebugLevel(LogLevel.None);

        using var devices = context.List();
        foreach (var entry in devices)
        {
            // The collection yields the IUsbDevice interface; the open/endpoint API lives on UsbDevice.
            if (entry is not UsbDevice device)
                continue;

            if (device.ProductId != ProductId || device.VendorId != VendorId)
                continue;

            var index = found.Count;
            HeliosUsbDac? dac = null;
            try
            {
                dac = new HeliosUsbDac(device);
                var name = ReadName(dac);
                dac.Name = string.IsNullOrWhiteSpace(name) ? $"Helios DAC ({index + 1})" : name.Trim();
                found.Add(new FoundDac(dac.Name, dac));
            }
            catch
            {
                // Unopenable (a running stream holds it, driver trouble): list it by position so
                // the picker still shows it, without a live handle.
                dac?.Dispose();
                found.Add(new FoundDac($"Helios DAC ({index + 1})", null));
            }
        }

        return found;
    }

    /// <summary>The DAC's reported name (request 0x05), ASCII up to 30 bytes.</summary>
    private static string ReadName(HeliosUsbDac dac)
    {
        try
        {
            if (dac.RequestStatus(OpGetName, out var response) && response.Length > 2)
            {
                var length = 0;
                while (length < response.Length - 1 && response[1 + length] != 0)
                    length++;

                return Encoding.ASCII.GetString(response, 1, length);
            }
        }
        catch
        {
            // A name read that fails just leaves the indexed fallback name.
        }

        return string.Empty;
    }

    #endregion
}
