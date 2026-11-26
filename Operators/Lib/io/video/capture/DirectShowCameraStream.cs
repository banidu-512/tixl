#nullable enable
using DirectShowLib;
using System.Threading;
using T3.SystemUi;

namespace Lib.io.video;

/// <summary>
/// Captures a camera through a DirectShow graph (source → sample grabber → null renderer). Used only for
/// devices SDL cannot see because they exist only as DirectShow filters: OBS Virtual Camera, Blackmagic
/// DeckLink, NDI Webcam Input and many older capture cards.
/// <para>
/// The grabber first asks for RGB32, so Windows inserts whatever decoder the device needs (MJPEG, YUY2,
/// NV12...). Virtual camera filters agree to that connection but starve it — their frames only flow in
/// their native format. When no RGB32 frame arrives within a short grace window, the graph is rebuilt
/// in native mode and the callback converts NV12, YUY2, I420 or RGB24 into RGBA itself, so a virtual
/// camera costs one grace delay per open instead of a permanently silent stream.
/// </para>
/// <para>
/// Both graphs run without a reference clock: virtual cameras stamp their samples with timestamps a
/// clocked renderer would schedule seconds apart, and a capture graph with a null renderer has nothing
/// to present in sync anyway.
/// </para>
/// <para>Create and dispose on one thread; frames arrive on DirectShow's streaming thread.</para>
/// </summary>
internal sealed class DirectShowCameraStream : ICameraStream, ISampleGrabberCB
{
    private enum PixelFormat
    {
        Rgb32,
        Rgb24,
        Nv12,
        Yuy2,
        I420,
    }

    // The biCompression FourCCs a media type can carry. 'NV12' 0x3231564E, 'YUY2' 0x32595559, 'I420' 0x30323449.
    private const int FourCcNv12 = 0x3231564E;
    private const int FourCcYuy2 = 0x32595559;
    private const int FourCcI420 = 0x30323449;

    public static DirectShowCameraStream? TryOpen(DsDevice device, CameraMode requestedMode, out string? error)
    {
        error = null;

        // TiXL's RGB32 graph first: hardware cameras deliver on it with zero conversion cost.
        var stream = new DirectShowCameraStream();
        var rgb32Connected = stream.TryBuildAndRun(device, requestedMode, demandRgb32: true, out var rgb32Error);
        if (rgb32Connected && WaitForFirstFrame(stream))
            return stream;

        // No frame within the grace window: a starving RGB32 connection (OBS Virtual Camera and other
        // virtual cameras) or a failed connect. Rebuild in native mode — the callback converts.
        stream.Dispose();

        stream = new DirectShowCameraStream();
        string? nativeError = null;
        if (!stream.TryBuildAndRun(device, requestedMode, demandRgb32: false, out nativeError))
        {
            // The native rebuild failed — devices that only negotiate MJPG have no decoder here, and
            // virtual devices can refuse a second graph outright. Give the RGB32 connection one last
            // chance: a camera that starts delivering late beats one that never opens.
            stream.Dispose();

            stream = new DirectShowCameraStream();
            if (stream.TryBuildAndRun(device, requestedMode, demandRgb32: true, out _))
            {
                Log.Debug($"DirectShow capture: '{device.Name}' kept on its slow RGB32 connection after the native fallback failed ({nativeError}).");
                WaitForFirstFrame(stream);
                return stream;
            }

            stream.Dispose();
            error = rgb32Connected
                ? $"the device accepted an RGB32 connection but never delivered a frame, and the native fallback failed ({nativeError})"
                : nativeError ?? rgb32Error;
            return null;
        }

        return stream;
    }

    /** Polled during the grace window; reads the flag the streaming thread sets under the lock. */
    private static bool WaitForFirstFrame(DirectShowCameraStream stream)
    {
        var startMs = Environment.TickCount64;
        while (Environment.TickCount64 - startMs < FirstFrameGraceMs)
        {
            lock (stream._frameLock)
            {
                if (stream._hasNewFrame)
                    return true;
            }

            Thread.Sleep(10);
        }

        return false;
    }

    private bool TryBuildAndRun(DsDevice device, CameraMode requestedMode, bool demandRgb32, out string? error)
    {
        error = null;
        try
        {
            return Build(device, requestedMode, demandRgb32, out error);
        }
        catch (Exception e)
        {
            error = $"DirectShow could not open '{device.Name}': {e.Message}";
            return false;
        }
    }

    public CameraStreamState State
    {
        get
        {
            PollGraphEvents();
            return _state;
        }
    }

    public bool TryReadFrame(ref byte[] rgbaPixels, out int width, out int height)
    {
        lock (_frameLock)
        {
            width = _width;
            height = _height;
            if (!_hasNewFrame)
                return false;

            var byteCount = _width * _height * 4;
            if (rgbaPixels.Length < byteCount)
                rgbaPixels = new byte[byteCount];

            System.Buffer.BlockCopy(_latestFrame, 0, rgbaPixels, 0, byteCount);
            _hasNewFrame = false;
            return true;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        try
        {
            _mediaControl?.Stop();
            _grabber?.SetCallback(null, 1);
        }
        catch (Exception e)
        {
            Log.Debug($"DirectShow capture: stopping the graph failed: {e.Message}");
        }

        // Draining the frame lock waits for a BufferCB that is already running. The grabber's buffer is
        // owned by the filter, so releasing the filters while that copy is in flight frees memory the
        // streaming thread is still reading — one of the ways an unplugged camera used to crash the editor.
        lock (_frameLock)
        {
            _hasNewFrame = false;
        }

        Release(ref _mediaControl);
        Release(ref _mediaEvent);
        Release(ref _nullRenderer);
        Release(ref _grabber);
        Release(ref _source);
        Release(ref _builder);
        Release(ref _graph);
        _state = CameraStreamState.Disconnected;
    }

    /// <summary>Native capture modes of a DirectShow device (binds it briefly; call off the main thread).</summary>
    public static List<CameraMode> ReadModes(DsDevice device)
    {
        var modes = new List<CameraMode>();
        object? sourceObject = null;
        try
        {
            var filterId = typeof(IBaseFilter).GUID;
            device.Mon.BindToObject(null!, null, ref filterId, out sourceObject);
            if (sourceObject is not IBaseFilter source)
                return modes;

            var pin = DsFindPin.ByCategory(source, PinCategory.Capture, 0);
            if (pin is IAMStreamConfig config)
                ForEachCapability(config, (_, width, height, fps) => modes.Add(new CameraMode(width, height, fps)));

            if (pin != null && OperatingSystem.IsWindows())
                Marshal.ReleaseComObject(pin);
        }
        catch (Exception e)
        {
            Log.Debug($"DirectShow capture: reading the modes of '{device.Name}' failed: {e.Message}");
        }
        finally
        {
            if (sourceObject != null && OperatingSystem.IsWindows())
                Marshal.ReleaseComObject(sourceObject);
        }

        return modes;
    }

    private bool Build(DsDevice device, CameraMode requestedMode, bool demandRgb32, out string? error)
    {
        error = null;
        _graph = (IFilterGraph2)new FilterGraph();
        _builder = (ICaptureGraphBuilder2)new CaptureGraphBuilder2();
        Check(_builder.SetFiltergraph(_graph), "attach the graph builder");

        Check(_graph.AddSourceFilterForMoniker(device.Mon, null, device.Name, out var source), "add the camera");
        _source = source;

        if (requestedMode.Width > 0 || requestedMode.Fps > 0)
            TrySelectFormat(requestedMode);

        _grabber = (ISampleGrabber)new SampleGrabber();
        if (demandRgb32)
        {
            var wantedType = new AMMediaType
                                 {
                                     majorType = MediaType.Video,
                                     subType = MediaSubType.RGB32,
                                     formatType = FormatType.VideoInfo,
                                 };
            Check(_grabber.SetMediaType(wantedType), "request RGB32 frames");
            DsUtils.FreeAMMediaType(wantedType);
        }
        Check(_graph.AddFilter((IBaseFilter)_grabber, "Sample Grabber"), "add the sample grabber");

        _nullRenderer = (IBaseFilter)new NullRenderer();
        Check(_graph.AddFilter(_nullRenderer, "Null Renderer"), "add the null renderer");

        // Some sources only have a preview pin or an uncategorized output.
        var hr = _builder.RenderStream(PinCategory.Capture, MediaType.Video, _source, (IBaseFilter)_grabber, _nullRenderer);
        if (hr < 0)
            hr = _builder.RenderStream(PinCategory.Preview, MediaType.Video, _source, (IBaseFilter)_grabber, _nullRenderer);
        if (hr < 0)
            hr = _builder.RenderStream(null, MediaType.Video, _source, (IBaseFilter)_grabber, _nullRenderer);
        Check(hr, "connect the camera output");

        var connectedType = new AMMediaType();
        Check(_grabber.GetConnectedMediaType(connectedType), "read the negotiated format");
        try
        {
            if (!TryReadBmiHeader(connectedType, out var width, out var height, out var bottomUp, out var compression))
            {
                error = $"'{device.Name}' connected with a format TiXL cannot read.";
                return false;
            }

            _width = width;
            _height = height;
            _isBottomUp = bottomUp;
            if (!TryMapPixelFormat(connectedType, out _pixelFormat))
            {
                error = $"'{device.Name}' delivers 0x{compression:X8} video, which TiXL cannot decode.";
                return false;
            }
        }
        finally
        {
            DsUtils.FreeAMMediaType(connectedType);
        }

        if (_width <= 0 || _height <= 0)
        {
            error = $"'{device.Name}' negotiated an empty frame size.";
            return false;
        }

        _latestFrame = new byte[_width * _height * 4];
        Check(_grabber.SetBufferSamples(false), "configure the sample grabber");
        Check(_grabber.SetOneShot(false), "configure the sample grabber");
        Check(_grabber.SetCallback(this, 1), "register the frame callback");

        _mediaEvent = (IMediaEventEx)_graph;
        _mediaControl = (IMediaControl)_graph;

        // Virtual cameras stamp their samples with timestamps the reference clock cannot honor, so a
        // clocked graph schedules deliveries seconds apart (the OBS camera measured 2 frames in 3 s).
        // A grabber + null-renderer capture graph presents nothing, so run it without a clock: samples
        // are handed over the moment they arrive (measured 91 frames in 3 s, the camera's full 30 fps).
        Check(((IMediaFilter)_graph).SetSyncSource(null), "run the graph without a clock");
        Check(_mediaControl.Run(), "start the capture");
        _state = CameraStreamState.Open;
        return true;
    }

    /** Maps the connected media type onto a pixel layout the callback can convert. */
    private static bool TryMapPixelFormat(AMMediaType mediaType, out PixelFormat format)
    {
        format = PixelFormat.Rgb32;
        if (mediaType.subType == MediaSubType.RGB32)
        {
            format = PixelFormat.Rgb32;
            return true;
        }

        if (mediaType.subType == MediaSubType.RGB24)
        {
            format = PixelFormat.Rgb24;
            return true;
        }

        // Software sources deliver planar/packed YUV; biCompression carries the FourCC.
        if (TryReadBmiHeader(mediaType, out _, out _, out _, out var compression))
        {
            switch (compression)
            {
                case FourCcNv12:
                    format = PixelFormat.Nv12;
                    return true;
                case FourCcYuy2:
                    format = PixelFormat.Yuy2;
                    return true;
                case FourCcI420:
                    format = PixelFormat.I420;
                    return true;
            }
        }

        return false;
    }

    /** The BITMAPINFOHEADER of the negotiated format. VideoInfo2 pads the format block with five extra
        DWORDs (interlace, copy protection, aspect) before the bitmap header, so reading those connections
        as the plain header yields garbage dimensions and compression. */
    private static bool TryReadBmiHeader(AMMediaType mediaType, out int width, out int height, out bool bottomUp, out int compression)
    {
        width = height = compression = 0;
        bottomUp = false;
        if (mediaType.formatPtr == IntPtr.Zero)
            return false;

        if (mediaType.formatType == FormatType.VideoInfo2)
        {
            var header2 = Marshal.PtrToStructure<VideoInfoHeader2>(mediaType.formatPtr);
            if (header2 == null)
                return false;

            width = header2.BmiHeader.Width;
            height = Math.Abs(header2.BmiHeader.Height);
            bottomUp = header2.BmiHeader.Height > 0;
            compression = header2.BmiHeader.Compression;
            return true;
        }

        var header = Marshal.PtrToStructure<VideoInfoHeader>(mediaType.formatPtr);
        if (header == null)
            return false;

        width = header.BmiHeader.Width;
        height = Math.Abs(header.BmiHeader.Height);
        bottomUp = header.BmiHeader.Height > 0;
        compression = header.BmiHeader.Compression;
        return true;
    }

    /** Picks the native mode closest to the request; the device default stays if nothing fits. */
    private void TrySelectFormat(CameraMode requested)
    {
        var hr = _builder!.FindInterface(PinCategory.Capture, MediaType.Video, _source, typeof(IAMStreamConfig).GUID, out var configObject);
        if (hr < 0 || configObject is not IAMStreamConfig config)
            return;

        var bestIndex = -1;
        var bestScore = long.MaxValue;
        ForEachCapability(config, (index, width, height, fps) =>
                                  {
                                      long score = 0;
                                      if (requested.Width > 0)
                                          score += Math.Abs(width - requested.Width) + Math.Abs(height - requested.Height);
                                      if (requested.Fps > 0)
                                          score = score * 1000 + Math.Abs(fps - requested.Fps);
                                      if (score < bestScore)
                                      {
                                          bestScore = score;
                                          bestIndex = index;
                                      }
                                  });

        if (bestIndex < 0)
            return;

        config.GetNumberOfCapabilities(out _, out var capsSize);
        var caps = Marshal.AllocCoTaskMem(capsSize);
        try
        {
            if (config.GetStreamCaps(bestIndex, out var mediaType, caps) < 0)
                return;

            try
            {
                if (requested.Fps > 0 && mediaType.formatType == FormatType.VideoInfo && mediaType.formatPtr != IntPtr.Zero)
                {
                    var header = Marshal.PtrToStructure<VideoInfoHeader>(mediaType.formatPtr)!;
                    header.AvgTimePerFrame = 10_000_000L / requested.Fps;
                    Marshal.StructureToPtr(header, mediaType.formatPtr, false);
                }

                hr = config.SetFormat(mediaType);
                if (hr < 0)
                    Log.Debug($"DirectShow capture: the device refused the requested format (0x{hr:X8}).");
            }
            finally
            {
                DsUtils.FreeAMMediaType(mediaType);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(caps);
        }
    }

    private static void ForEachCapability(IAMStreamConfig config, Action<int, int, int, int> visit)
    {
        if (config.GetNumberOfCapabilities(out var count, out var capsSize) < 0)
            return;

        var caps = Marshal.AllocCoTaskMem(capsSize);
        try
        {
            for (var index = 0; index < count; index++)
            {
                if (config.GetStreamCaps(index, out var mediaType, caps) < 0)
                    continue;

                try
                {
                    if (mediaType.formatPtr == IntPtr.Zero)
                        continue;

                    int width, height;
                    long frameTime;
                    if (mediaType.formatType == FormatType.VideoInfo)
                    {
                        var header = Marshal.PtrToStructure<VideoInfoHeader>(mediaType.formatPtr)!;
                        (width, height, frameTime) = (header.BmiHeader.Width, Math.Abs(header.BmiHeader.Height), header.AvgTimePerFrame);
                    }
                    else if (mediaType.formatType == FormatType.VideoInfo2)
                    {
                        var header = Marshal.PtrToStructure<VideoInfoHeader2>(mediaType.formatPtr)!;
                        (width, height, frameTime) = (header.BmiHeader.Width, Math.Abs(header.BmiHeader.Height), header.AvgTimePerFrame);
                    }
                    else
                    {
                        continue;
                    }

                    var fps = frameTime > 0 ? (int)Math.Round(10_000_000.0 / frameTime) : 0;
                    if (width > 0 && height > 0)
                        visit(index, width, height, fps);
                }
                finally
                {
                    DsUtils.FreeAMMediaType(mediaType);
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(caps);
        }
    }

    /** DirectShow's streaming thread: converts the connected format into top-down RGBA with opaque alpha. */
    int ISampleGrabberCB.BufferCB(double sampleTime, IntPtr buffer, int bufferLength)
    {
        if (buffer == IntPtr.Zero)
            return 0;

        lock (_frameLock)
        {
            // Dispose() clears the callback, but one invocation may already have been dispatched.
            if (_isDisposed)
                return 0;

            var converted = false;
            unsafe
            {
                var source = (byte*)buffer;
                fixed (byte* target = _latestFrame)
                {
                    switch (_pixelFormat)
                    {
                        case PixelFormat.Rgb32:
                            converted = ConvertRgb32(source, bufferLength, target);
                            break;
                        case PixelFormat.Rgb24:
                            converted = ConvertRgb24(source, bufferLength, target);
                            break;
                        case PixelFormat.Nv12:
                            converted = ConvertNv12(source, bufferLength, target);
                            break;
                        case PixelFormat.Yuy2:
                            converted = ConvertYuy2(source, bufferLength, target);
                            break;
                        case PixelFormat.I420:
                            converted = ConvertI420(source, bufferLength, target);
                            break;
                    }
                }
            }

            if (converted)
                _hasNewFrame = true;
        }

        return 0;
    }

    private unsafe bool ConvertRgb32(byte* source, int bufferLength, byte* target)
    {
        var rowBytes = _width * 4;
        if (bufferLength < rowBytes * _height)
            return false;

        for (var row = 0; row < _height; row++)
        {
            var sourceRow = source + (long)(_isBottomUp ? _height - 1 - row : row) * rowBytes;
            var targetRow = target + (long)row * rowBytes;
            for (var x = 0; x < rowBytes; x += 4)
            {
                targetRow[x] = sourceRow[x + 2];
                targetRow[x + 1] = sourceRow[x + 1];
                targetRow[x + 2] = sourceRow[x];
                targetRow[x + 3] = 255;
            }
        }

        return true;
    }

    private unsafe bool ConvertRgb24(byte* source, int bufferLength, byte* target)
    {
        // DIB scanlines pad to 4-byte boundaries; a width not divisible by 4 shears every row that
        // ignores the padding.
        var sourceStride = (_width * 3 + 3) & ~3;
        var targetRowBytes = _width * 4;
        if (bufferLength < sourceStride * _height)
            return false;

        for (var row = 0; row < _height; row++)
        {
            var sourceRow = source + (long)(_isBottomUp ? _height - 1 - row : row) * sourceStride;
            var targetRow = target + (long)row * targetRowBytes;
            var sourceIndex = 0;
            for (var x = 0; x < _width; x++, sourceIndex += 3)
            {
                targetRow[x * 4] = sourceRow[sourceIndex + 2];
                targetRow[x * 4 + 1] = sourceRow[sourceIndex + 1];
                targetRow[x * 4 + 2] = sourceRow[sourceIndex];
                targetRow[x * 4 + 3] = 255;
            }
        }

        return true;
    }

    // BT.601 studio-swing YUV→RGB, the conversion DirectShow's own color converters use:
    // R = 1.164(Y-16) + 1.596(V-128), G = 1.164(Y-16) − 0.391(U-128) − 0.813(V-128), B = 1.164(Y-16) + 2.018(U-128).
    private unsafe bool ConvertNv12(byte* source, int bufferLength, byte* target)
    {
        var width = _width;
        var height = _height;
        var lumaBytes = width * height;
        if (bufferLength < lumaBytes * 3 / 2)
            return false;

        var uvPlane = source + (long)lumaBytes;
        for (var row = 0; row < height; row++)
        {
            var yRow = source + (long)row * width;
            var uvRow = uvPlane + (long)(row >> 1) * width;
            var targetRow = target + (long)row * width * 4;
            for (var x = 0; x < width; x++)
            {
                var uvIndex = x & ~1;
                WriteYuv(targetRow, x, yRow[x], uvRow[uvIndex], uvRow[uvIndex + 1]);
            }
        }

        return true;
    }

    private unsafe bool ConvertI420(byte* source, int bufferLength, byte* target)
    {
        var width = _width;
        var height = _height;
        var lumaBytes = width * height;
        var chromaWidth = width / 2;
        var chromaHeight = height / 2;
        if (bufferLength < lumaBytes + 2 * chromaWidth * chromaHeight)
            return false;

        var uPlane = source + (long)lumaBytes;
        var vPlane = uPlane + (long)chromaWidth * chromaHeight;
        for (var row = 0; row < height; row++)
        {
            var yRow = source + (long)row * width;
            var uRow = uPlane + (long)(row >> 1) * chromaWidth;
            var vRow = vPlane + (long)(row >> 1) * chromaWidth;
            var targetRow = target + (long)row * width * 4;
            for (var x = 0; x < width; x++)
            {
                WriteYuv(targetRow, x, yRow[x], uRow[x >> 1], vRow[x >> 1]);
            }
        }

        return true;
    }

    private unsafe bool ConvertYuy2(byte* source, int bufferLength, byte* target)
    {
        var width = _width;
        var height = _height;
        if (bufferLength < width * height * 2)
            return false;

        for (var row = 0; row < height; row++)
        {
            var sourceRow = source + (long)row * width * 2;
            var targetRow = target + (long)row * width * 4;
            for (var x = 0; x < width; x += 2)
            {
                var y0 = sourceRow[x * 2];
                var u = sourceRow[x * 2 + 1];
                var y1 = sourceRow[x * 2 + 2];
                var v = sourceRow[x * 2 + 3];
                WriteYuv(targetRow, x, y0, u, v);
                WriteYuv(targetRow, x + 1, y1, u, v);
            }
        }

        return true;
    }

    private static unsafe void WriteYuv(byte* row, int x, int y, int u, int v)
    {
        var luma = y - 16;
        var chromaU = u - 128;
        var chromaV = v - 128;
        var r = (298 * luma + 409 * chromaV + 128) >> 8;
        var g = (298 * luma - 100 * chromaU - 208 * chromaV + 128) >> 8;
        var b = (298 * luma + 516 * chromaU + 128) >> 8;
        row[x * 4] = ClampToByte(r);
        row[x * 4 + 1] = ClampToByte(g);
        row[x * 4 + 2] = ClampToByte(b);
        row[x * 4 + 3] = 255;
    }

    private static byte ClampToByte(int value)
    {
        return value < 0 ? (byte)0 : (value > 255 ? (byte)255 : (byte)value);
    }

    int ISampleGrabberCB.SampleCB(double sampleTime, IMediaSample sample) => 0;

    /** Turns a lost device or an aborted graph into <see cref="CameraStreamState.Disconnected"/>. */
    private void PollGraphEvents()
    {
        var mediaEvent = _mediaEvent;
        if (mediaEvent == null || _state != CameraStreamState.Open)
            return;

        try
        {
            while (mediaEvent.GetEvent(out var code, out var param1, out var param2, 0) == 0)
            {
                mediaEvent.FreeEventParams(code, param1, param2);
                if (code is EventCode.DeviceLost or EventCode.ErrorAbort or EventCode.ErrorAbortEx)
                    _state = CameraStreamState.Disconnected;
            }
        }
        catch (Exception)
        {
            _state = CameraStreamState.Disconnected;
        }
    }

    private static void Check(int hr, string step)
    {
        if (hr < 0)
            throw new InvalidOperationException($"could not {step} (0x{hr:X8})");
    }

    private static void Release<T>(ref T? comObject) where T : class
    {
        if (comObject != null && Marshal.IsComObject(comObject) && OperatingSystem.IsWindows())
        {
            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch (Exception)
            {
                // Already released by the graph.
            }
        }

        comObject = null;
    }

    private DirectShowCameraStream()
    {
    }

    private readonly object _frameLock = new();

    /** How long the RGB32 graph may run before its first frame must arrive; past it the stream is
        rebuilt in native mode (virtual cameras starve RGB32 connections). */
    private const int FirstFrameGraceMs = 600;
    private byte[] _latestFrame = [];
    private bool _hasNewFrame;
    private int _width;
    private int _height;
    private bool _isBottomUp;
    private PixelFormat _pixelFormat;
    private volatile CameraStreamState _state = CameraStreamState.Disconnected;
    private volatile bool _isDisposed;

    private IFilterGraph2? _graph;
    private ICaptureGraphBuilder2? _builder;
    private IBaseFilter? _source;
    private ISampleGrabber? _grabber;
    private IBaseFilter? _nullRenderer;
    private IMediaControl? _mediaControl;
    private IMediaEventEx? _mediaEvent;
}
