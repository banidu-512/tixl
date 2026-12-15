#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json.Linq;
using Rug.Osc;
using T3.Core.Logging;
using T3.Core.Settings.ControlSurfaces;

namespace T3.Editor.ControlSurfaces;

public sealed class ControlSurfaceWebServerOptions
{
    /// <summary>Loopback is safe by default; use an explicit interface address for remote clients.</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Loopback;
    public int Port { get; init; } = 44100;

    /// <summary>
    /// Optional bearer token. A token of at least 6 characters is mandatory for non-loopback binds;
    /// the editor generates a 6-digit numeric code (pairing-code style) for convenience.
    /// HTTP is intended for trusted local networks only; use a TLS-terminating proxy on untrusted ones.
    /// </summary>
    public string? AccessToken { get; init; }

    /// <summary>
    /// Optional OSC destination for outgoing feedback, so external software can follow values changed
    /// in the browser or inside TiXL. Null disables OSC output. The destination is machine-local and
    /// never stored with the project; per-binding addresses live in the layout.
    /// </summary>
    public IPEndPoint? OscOutputTarget { get; init; }

    /// <summary>
    /// Optional realtime transport (a WebRTC data channel) that receives control values and pushes
    /// state without HTTP round trips. Null keeps the dashboard on HTTP polling only.
    /// </summary>
    public IDashboardRealtimeTransport? RealtimeTransport { get; init; }

    /// <summary>
    /// Invoked on the HTTP thread when the dashboard itself modifies the layout (e.g. WebMIDI
    /// learn adds an input mapping) so the host can mark the composition modified and persist
    /// the change.
    /// </summary>
    public Action? LayoutModified { get; init; }
}

/// <summary>
/// Value change raised by a browser client. Handlers run on a Kestrel request thread and should
/// enqueue the change for the editor/update thread rather than touching the composition directly.
/// </summary>
public sealed record ControlSurfaceValueChange(Guid ControlId,
                                                Guid CompositionChildId,
                                                Guid InputId,
                                                ControlSurfaceBindingMode Mode,
                                                float Value,
                                                ControlSurfaceAxis Axis = ControlSurfaceAxis.Value,
                                                int Channel = -1,
                                                string? Text = null);

public enum ControlSurfaceAxis
{
    Value,
    X,
    Y,
}

/// <summary>
/// Hosts a project-owned control-surface layout and a small responsive browser client. The server
/// only transports values; the editor supplies a thread-safe callback to apply them to TiXL.
/// </summary>
public sealed class ControlSurfaceWebServer : IAsyncDisposable
{
    private readonly ControlSurfaceLayout _layout;
    private readonly ControlSurfaceWebServerOptions _options;
    private readonly Action<ControlSurfaceValueChange> _onValueChanged;
    private Dictionary<Guid, ControlSurfaceControl> _controls;
    private readonly ConcurrentDictionary<string, float> _values = new(StringComparer.Ordinal);

    /// <summary>Last gradient JSON per gradient control: seeds the layout annotation and feeds
    /// the realtime push. Cleared when the server stops.</summary>
    private readonly ConcurrentDictionary<Guid, string> _gradientValues = new();
    private readonly Dictionary<string, float> _lastOscFeedback = new(StringComparer.Ordinal);
    private readonly object _oscSendLock = new();
    private readonly ConcurrentDictionary<Guid, byte[]> _textureFrames = new();
    private readonly ConcurrentDictionary<Guid, int> _textureFrameVersions = new();
    private readonly ConcurrentDictionary<Guid, int> _textureWatchers = new();
    private UdpClient? _oscOutput;
    private WebApplication? _application;

    public ControlSurfaceWebServer(ControlSurfaceLayout layout,
                                   ControlSurfaceWebServerOptions options,
                                   Action<ControlSurfaceValueChange> onValueChanged)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _onValueChanged = onValueChanged ?? throw new ArgumentNullException(nameof(onValueChanged));

        var issues = ControlSurfaceLayoutValidator.Validate(layout);
        if (issues.Count > 0)
            throw new ArgumentException("Invalid control surface layout: " + string.Join("; ", issues.Select(i => $"{i.Path}: {i.Message}")),
                                        nameof(layout));

        if (_options.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "Port must be between 0 and 65535.");

        // A null token is an explicit "no token" mode (open dashboard); only a too-short
        // password/code is rejected on non-loopback binds.
        if (!IPAddress.IsLoopback(_options.BindAddress)
            && _options.AccessToken is { } token && token.Length < 6)
        {
            throw new ArgumentException("A non-loopback bind requires an access token of at least 6 characters.",
                                        nameof(options));
        }

        _controls = layout.Pages
                          .SelectMany(page => page.Controls)
                          .ToDictionary(control => control.Id);

        foreach (var control in _controls.Values)
        {
            if (control.Binding != null)
                _values.TryAdd(StateKey(control.Id, ControlSurfaceAxis.Value), control.Binding.Minimum);
            if (control.XBinding != null)
                _values.TryAdd(StateKey(control.Id, ControlSurfaceAxis.X), control.XBinding.Minimum);
            if (control.YBinding != null)
                _values.TryAdd(StateKey(control.Id, ControlSurfaceAxis.Y), control.YBinding.Minimum);
            for (var channelIndex = 0; channelIndex < control.Channels.Count; channelIndex++)
                _values.TryAdd(ChannelKey(control.Id, channelIndex), control.Channels[channelIndex].Binding.Minimum);
        }
    }

    public bool IsRunning => _application != null;

    /// <summary>The in-flight start, so <see cref="StopAsync"/> can wait out a start that is still binding.</summary>
    private Task _startTask;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_application != null)
            throw new InvalidOperationException("The control-surface server is already running.");

        // Capture this attempt so a concurrent StopAsync cannot return early while the app is
        // still starting; otherwise the late finish would orphan a listening Kestrel instance.
        var startCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _startTask = startCompletion.Task;

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ControlSurfaceWebServer).Assembly.FullName,
            EnvironmentName = Environments.Production,
        });

        builder.WebHost.ConfigureKestrel(options => options.Listen(_options.BindAddress, _options.Port));
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            // The bundled browser client uses the CLR model property names directly. Keep the
            // response contract explicit rather than silently changing the dashboard's wire format.
            options.SerializerOptions.PropertyNamingPolicy = null;
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var app = builder.Build();
        app.MapPost("/api/rtc/signal", HandleRtcSignal);

        var realtime = _options.RealtimeTransport;
        if (realtime != null)
            realtime.JsonLineReceived += HandleRealtimeLine;

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api") && !IsAuthorized(context))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }

            await next();
        });

        app.MapGet("/", () => Results.Content(DashboardHtml, "text/html; charset=utf-8"));
        app.MapGet("/api/layout", () => Results.Text(BuildLayoutPayload().ToString(Newtonsoft.Json.Formatting.None), "application/json"));
        app.MapGet("/api/state", () => Results.Text(BuildStatePayload().ToString(Newtonsoft.Json.Formatting.None), "application/json"));
        app.MapPost("/api/values", HandleValueChange);
        app.MapPost("/api/midi-bind", HandleMidiBind);
        app.MapPost("/api/collapse", HandleCollapse);
        app.MapGet("/api/texture/{controlId}.mjpg", HandleTextureStream);

        try
        {
            await app.StartAsync(cancellationToken);

            if (_options.OscOutputTarget is { } oscTarget)
            {
                // Rug's OscSender binds its local socket to the destination port. Two local sockets then
                // race for the same port and Linux rejects the second bind with EADDRINUSE, which also
                // breaks a local OSC listener on that port. A connected UdpClient sends from an ephemeral
                // local port and behaves the same on every platform.
                var localAny = oscTarget.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
                var output = new UdpClient(new IPEndPoint(localAny, 0));
                try
                {
                    output.Connect(oscTarget);
                }
                catch
                {
                    output.Dispose();
                    throw;
                }

                _oscOutput = output;
            }

            _application = app;
        }
        catch
        {
            _oscOutput?.Dispose();
            _oscOutput = null;
            await app.DisposeAsync();
            startCompletion.TrySetResult();
            throw;
        }

        startCompletion.TrySetResult();
    }

    /// <summary>Update feedback state from the editor thread; the browser polls this cache.</summary>
    public bool SetValue(Guid controlId, float value)
    {
        return SetValue(controlId, ControlSurfaceAxis.Value, value);
    }

    public bool SetValue(Guid controlId, ControlSurfaceAxis axis, float value)
    {
        if (!float.IsFinite(value) || !_controls.ContainsKey(controlId))
            return false;

        var control = _controls[controlId];
        var binding = axis switch
        {
            ControlSurfaceAxis.X => control.XBinding,
            ControlSurfaceAxis.Y => control.YBinding,
            _ => control.Binding,
        };

        if (binding == null)
            return false;

        var key = StateKey(controlId, axis);
        // Widget-space mirror for the browser: undo the invert mirror AND the response curve,
        // matching the editor's ToWidgetValue (Invert -> Unmap). Without the curve, the browser
        // thumb disagrees with the editor for any non-Linear binding and edits ratchet toward
        // the minimum.
        var stateValue = ControlSurfaceValueMapper.Unmap(binding.Invert ? ControlSurfaceValueMapper.Invert(binding, value) : value, binding);
        var changed = !_values.TryGetValue(key, out var previous) || MathF.Abs(previous - stateValue) > 0.0001f;
        _values[key] = stateValue;
        SendOscFeedback(key, binding, stateValue);
        if (changed)
            PushRealtimeState();
        return true;
    }

    /// <summary>Update feedback for one channel of a composite control (pads or multi-slider).</summary>
    public bool SetValue(Guid controlId, int channel, float value)
    {
        if (!float.IsFinite(value)
            || !_controls.TryGetValue(controlId, out var control)
            || control.Channels == null
            || channel < 0
            || channel >= control.Channels.Count)
        {
            return false;
        }

        var binding = control.Channels[channel].Binding;
        var key = ChannelKey(controlId, channel);
        // Widget-space mirror: Invert -> Unmap, matching ToWidgetValue (see the axis overload).
        var stateValue = ControlSurfaceValueMapper.Unmap(binding.Invert ? ControlSurfaceValueMapper.Invert(binding, value) : value, binding);
        var changed = !_values.TryGetValue(key, out var previous) || MathF.Abs(previous - stateValue) > 0.0001f;
        _values[key] = stateValue;
        SendOscFeedback(key, binding, stateValue);
        if (changed)
            PushRealtimeState();
        return true;
    }

    /// <summary>
    /// Mirrors changed values to the optional OSC destination. The editor calls this once per frame, so
    /// the epsilon filter keeps an idle parameter from streaming datagrams at frame rate. Browsers get
    /// their feedback from the value cache; this path is only for external OSC consumers.
    /// </summary>
    private void SendOscFeedback(string key, ControlSurfaceBinding binding, float value)
    {
        var output = _oscOutput;
        if (output == null || string.IsNullOrWhiteSpace(binding.OscOutputAddress))
            return;

        lock (_oscSendLock)
        {
            if (_lastOscFeedback.TryGetValue(key, out var lastValue)
                && MathF.Abs(lastValue - value) < 0.0001f)
            {
                return;
            }

            _lastOscFeedback[key] = value;
            try
            {
                var payload = new OscMessage(binding.OscOutputAddress, value).ToByteArray();
                output.Send(payload, payload.Length);
            }
            catch (Exception exception)
            {
                Log.Warning($"Failed to send control-surface OSC feedback to {_options.OscOutputTarget}: {exception.Message}");
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var output = Interlocked.Exchange(ref _oscOutput, null);
        if (output != null)
        {
            lock (_oscSendLock)
            {
                _lastOscFeedback.Clear();
            }

            try
            {
                output.Dispose();
            }
            catch (Exception exception)
            {
                Log.Debug($"Control-surface OSC output did not close cleanly: {exception.Message}");
            }
        }

        var app = Interlocked.Exchange(ref _application, null);
        if (app == null)
        {
            // A start may still be in flight (its _application assignment happens only once the
            // Kestrel start completes) - wait it out, then stop whatever it produced.
            var pendingStart = Interlocked.Exchange(ref _startTask, null);
            if (pendingStart != null)
            {
                try
                {
                    await pendingStart;
                }
                catch
                {
                    // A failed start cleans up after itself; nothing to stop.
                    return;
                }

                app = Interlocked.Exchange(ref _application, null);
                if (app == null)
                    return;
            }
            else
            {
                return;
            }
        }

        _textureFrames.Clear();
        _textureFrameVersions.Clear();
        _textureWatchers.Clear();
        _gradientValues.Clear();

        Timer? pushTimer;
        lock (_realtimePushSync)
        {
            pushTimer = _realtimePushTimer;
            _realtimePushTimer = null;
            _realtimePushPending = false;
        }

        pushTimer?.Dispose();

        await app.StopAsync(cancellationToken);
        await app.DisposeAsync();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private IResult HandleValueChange(ControlSurfaceValueRequest? request)
    {
        if (request == null)
            return Results.BadRequest(new { error = "A control value is required." });

        if (!_controls.TryGetValue(request.ControlId, out var control))
        {
            // The widget may have been added after the dashboard started; refresh once and retry.
            RefreshControls();
            if (!_controls.TryGetValue(request.ControlId, out control))
                return Results.NotFound(new { error = "Control was not found." });
        }

        // Locked widgets are display-only in Operate mode and the browser dashboard, so value
        // writes from a stale client are rejected here too (the UI also blocks its own pointers).
        if (control.Locked)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (control.Type == ControlSurfaceControlType.Gradient && request.Gradient != null)
        {
            var gradientBinding = control.Binding;
            if (gradientBinding == null)
                return Results.BadRequest(new { error = "This gradient is not bound to a gradient parameter." });

            if (gradientBinding.Mode == ControlSurfaceBindingMode.ReadOnly)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            _gradientValues[control.Id] = request.Gradient;
            _onValueChanged(new ControlSurfaceValueChange(control.Id,
                                                          gradientBinding.CompositionChildId,
                                                          gradientBinding.InputId,
                                                          gradientBinding.Mode,
                                                          0,
                                                          ControlSurfaceAxis.Value,
                                                          -1,
                                                          request.Gradient));
            PushRealtimeState();
            return Results.Ok(new { gradient = true });
        }

        if (control.Channels is { Count: > 0 })
        {
            if (request.Channel is not { } channel || channel < 0 || channel >= control.Channels.Count)
                return Results.BadRequest(new { error = "A channel index inside the control's channel range is required." });

            var channelBinding = control.Channels[channel].Binding;
            if (channelBinding.Mode == ControlSurfaceBindingMode.ReadOnly)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (request.Value is not { } channelValue || !float.IsFinite(channelValue))
                return Results.BadRequest(new { error = "A finite scalar value is required for a channel." });

            var channelMapped = MapValue(channelValue, channelBinding);
            var channelTarget = channelBinding.Invert ? ControlSurfaceValueMapper.Invert(channelBinding, channelMapped) : channelMapped;
            _onValueChanged(CreateChange(control, channelBinding, ControlSurfaceAxis.Value, channelTarget, channel));
            _values[ChannelKey(control.Id, channel)] = channelMapped;
            PushRealtimeState();
            return Results.Ok(new { channel, value = channelMapped });
        }

        if (control.Binding == null)
        {
            if (control.Type is not (ControlSurfaceControlType.XYPad or ControlSurfaceControlType.PolarPad)
                || control.XBinding == null
                || control.YBinding == null)
                return Results.NotFound(new { error = "Control or composition binding was not found." });

            if (request.X is not { } x || request.Y is not { } y || !float.IsFinite(x) || !float.IsFinite(y))
                return Results.BadRequest(new { error = "Finite X and Y axis values are required for an XY pad." });
            if (control.XBinding.Mode == ControlSurfaceBindingMode.ReadOnly
                || control.YBinding.Mode == ControlSurfaceBindingMode.ReadOnly)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var xMapped = MapValue(x, control.XBinding);
            var yMapped = MapValue(y, control.YBinding);
            var xTarget = control.XBinding.Invert ? ControlSurfaceValueMapper.Invert(control.XBinding, xMapped) : xMapped;
            var yTarget = control.YBinding.Invert ? ControlSurfaceValueMapper.Invert(control.YBinding, yMapped) : yMapped;
            _onValueChanged(CreateChange(control, control.XBinding, ControlSurfaceAxis.X, xTarget));
            _onValueChanged(CreateChange(control, control.YBinding, ControlSurfaceAxis.Y, yTarget));
            _values[StateKey(control.Id, ControlSurfaceAxis.X)] = xMapped;
            _values[StateKey(control.Id, ControlSurfaceAxis.Y)] = yMapped;
            PushRealtimeState();
            return Results.Ok(new { x = xMapped, y = yMapped });
        }

        if (control.Type == ControlSurfaceControlType.XYPad)
            return Results.BadRequest(new { error = "XY pads must use axis bindings rather than a scalar binding." });

        if (control.Type == ControlSurfaceControlType.FilePicker)
        {
            if (string.IsNullOrEmpty(request.Text))
                return Results.BadRequest(new { error = "A text value is required for a file picker." });

            if (control.Binding is not { } fileBinding)
                return Results.NotFound(new { error = "Control or composition binding was not found." });

            if (fileBinding.Mode == ControlSurfaceBindingMode.ReadOnly)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            _onValueChanged(new ControlSurfaceValueChange(control.Id,
                                                          fileBinding.CompositionChildId,
                                                          fileBinding.InputId,
                                                          fileBinding.Mode,
                                                          0,
                                                          ControlSurfaceAxis.Value,
                                                          -1,
                                                          request.Text));
            return Results.Ok(new { text = request.Text });
        }

        var binding = control.Binding;
        if (binding.Mode == ControlSurfaceBindingMode.ReadOnly)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (request.Value is not { } scalarValue || !float.IsFinite(scalarValue))
            return Results.BadRequest(new { error = "A finite scalar control value is required." });

        var value = MapValue(scalarValue, binding);
        var usesOptions = ControlSurfaceWidgetInfo.TryGet(control.Type, out var widgetInfo) && widgetInfo.UsesOptions;
        if (usesOptions && control.Options is { Count: > 0 })
            value = control.Options.MinBy(option => MathF.Abs(option.Value - value))!.Value;

        var targetValue = binding.Invert ? ControlSurfaceValueMapper.Invert(binding, value) : value;
        _onValueChanged(CreateChange(control, binding, ControlSurfaceAxis.Value, targetValue));
        _values[StateKey(control.Id, ControlSurfaceAxis.Value)] = value;
        PushRealtimeState();
        return Results.Ok(new { value });
    }

    private static ControlSurfaceValueChange CreateChange(ControlSurfaceControl control,
                                                          ControlSurfaceBinding binding,
                                                          ControlSurfaceAxis axis,
                                                          float value,
                                                          int channel = -1)
    {
        return new ControlSurfaceValueChange(control.Id,
                                             binding.CompositionChildId,
                                             binding.InputId,
                                             binding.Mode,
                                             value,
                                             axis,
                                             channel);
    }

    private static float MapValue(float value, ControlSurfaceBinding binding)
    {
        return ControlSurfaceValueMapper.Map(value, binding);
    }

    /// <summary>
    /// Projects the layout with the widget facts the C# descriptor table owns - display name,
    /// tooltip, read-only and inverted flags - so the browser renders server-computed truth
    /// instead of deriving semantics in JavaScript.
    /// </summary>
    private JToken BuildLayoutPayload()
    {
        lock (_layoutSync)
        {
            return BuildLayoutPayloadLocked();
        }
    }

    private JToken BuildLayoutPayloadLocked()
    {
        RefreshControls();
        var token = JToken.FromObject(_layout);
        var pages = token["Pages"];
        if (pages == null)
            return token;

        foreach (var page in pages)
        {
            var controls = page["Controls"];
            if (controls == null)
                continue;

            foreach (var control in controls.OfType<JObject>())
            {
                try
                {
                    AnnotateControlPayload(control);
                    // JToken.FromObject wraps Guid properties as JValues holding the Guid struct:
                    // serializing renders it fine, but Value<string>() would throw IConvertible.
                    if (control.Value<string>("Type") == nameof(ControlSurfaceControlType.Gradient)
                        && Guid.TryParse(control["Id"]?.ToString(), out var gradientControlId)
                        && _gradientValues.TryGetValue(gradientControlId, out var gradientJson))
                    {
                        control["Gradient"] = gradientJson;
                    }
                }
                catch (Exception exception)
                {
                    // One broken widget must not blank the whole layout payload for every client.
                    var controlLabel = control.Value<string>("Label") ?? "?";
                    T3.Core.Logging.Log.Warning(
                        $"Failed to annotate control payload for \"{controlLabel}\" at {control.Path}: {exception.Message}");
                }
            }
        }

        return token;
    }

    private static void AnnotateControlPayload(JObject control)
    {
        ControlSurfaceWidgetInfo? widgetInfo = null;
        if (Enum.TryParse(control.Value<string>("Type"), ignoreCase: true, out ControlSurfaceControlType type)
            && ControlSurfaceWidgetInfo.TryGet(type, out var found))
        {
            widgetInfo = found;
        }

        var readOnly = widgetInfo?.IsReadOnly == true;
        var inverted = false;

        foreach (var binding in BindingsOf(control))
        {
            if (binding.Value<string>("Mode") == nameof(ControlSurfaceBindingMode.ReadOnly))
                readOnly = true;
            if (binding.Value<bool?>("Invert") == true)
                inverted = true;
        }

        control["WidgetName"] = widgetInfo?.DisplayName ?? control.Value<string>("Type");
        control["Tooltip"] = widgetInfo?.Tooltip ?? string.Empty;
        control["IsReadOnly"] = readOnly;
        control["IsInverted"] = inverted;
    }

    private static IEnumerable<JToken> BindingsOf(JObject control)
    {
        foreach (var name in new[] { "Binding", "XBinding", "YBinding" })
        {
            if (control[name] is JObject binding)
                yield return binding;
        }

        if (control["Channels"] is { } channels)
        {
            foreach (var channel in channels.OfType<JObject>())
            {
                if (channel["Binding"] is JObject binding)
                    yield return binding;
            }
        }
    }

    private static string StateKey(Guid controlId, ControlSurfaceAxis axis)
    {
        return axis == ControlSurfaceAxis.Value ? controlId.ToString() : $"{controlId}:{axis.ToString().ToLowerInvariant()}";
    }

    private static string ChannelKey(Guid controlId, int channel)
    {
        return $"{controlId}:c{channel}";
    }

    private bool IsAuthorized(HttpContext context)
    {
        if (_options.AccessToken == null)
            return true;

        var supplied = GetSuppliedToken(context);
        if (supplied == null)
            return false;

        var expected = Encoding.UTF8.GetBytes(_options.AccessToken);
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private static byte[]? GetSuppliedToken(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Encoding.UTF8.GetBytes(authorization["Bearer ".Length..]);

        // Image tags cannot send headers: the video feed accepts the token as a query
        // parameter instead (still compared in constant time).
        var queryToken = context.Request.Query["token"].ToString();
        return queryToken.Length > 0 ? Encoding.UTF8.GetBytes(queryToken) : null;
    }

    private sealed class ControlSurfaceValueRequest
    {
        public Guid ControlId { get; set; }
        public float? Value { get; set; }
        public float? X { get; set; }
        public float? Y { get; set; }
        public int? Channel { get; set; }
        public string? Text { get; set; }

        /// <summary>Serialized gradient edit from the browser (see <see cref="ControlSurfaceGradients"/>).</summary>
        public string? Gradient { get; set; }
    }

    /// <summary>WebMIDI learn request: bind a MIDI message to a widget's primary binding.</summary>
    private sealed class ControlSurfaceMidiBindRequest
    {
        public Guid ControlId { get; set; }
        public ControlSurfaceMidiMessageType MessageType { get; set; }
        public int Channel { get; set; }
        public int Number { get; set; }
    }

    /// <summary>
    /// WebMIDI learn: adds an input mapping from a MIDI message to the widget's primary
    /// writable binding, mirroring the editor-side learn flow.
    /// </summary>
    private IResult HandleMidiBind(ControlSurfaceMidiBindRequest? request)
    {
        if (request == null || request.ControlId == Guid.Empty)
            return Results.BadRequest(new { error = "A control id is required." });

        var messageType = request.MessageType;
        if (messageType is not (ControlSurfaceMidiMessageType.ControlChange
            or ControlSurfaceMidiMessageType.NoteVelocity
            or ControlSurfaceMidiMessageType.PitchBend))
            return Results.BadRequest(new { error = "A supported MIDI message type is required." });

        var channel = request.Channel;
        if (channel < 1 || channel > 16)
            return Results.BadRequest(new { error = "A MIDI channel between 1 and 16 is required." });

        var number = Math.Max(0, request.Number);
        if (messageType == ControlSurfaceMidiMessageType.PitchBend)
            number = 0;

        if (!_controls.TryGetValue(request.ControlId, out var control))
        {
            // The widget may have been added after the dashboard started; refresh once and retry.
            RefreshControls();
            if (!_controls.TryGetValue(request.ControlId, out control))
                return Results.NotFound(new { error = "Control was not found." });
        }

        var target = control.Binding ?? control.XBinding ?? control.Channels.FirstOrDefault()?.Binding;
        if (target == null || target.Mode == ControlSurfaceBindingMode.ReadOnly)
            return Results.NotFound(new { error = "The control has no writable binding to map." });

        var typeLabel = messageType switch
                            {
                                ControlSurfaceMidiMessageType.ControlChange => "CC",
                                ControlSurfaceMidiMessageType.NoteVelocity => "Note",
                                ControlSurfaceMidiMessageType.PitchBend => "PitchBend",
                                _ => "MIDI",
                            };
        var mapping = new ControlSurfaceInputMapping
        {
            Name = $"{typeLabel} ch{channel} #{number} {control.Label}",
            Protocol = ControlSurfaceInputProtocol.Midi,
            MidiMessageType = messageType,
            MidiChannel = channel,
            MidiNumber = number,
            InputMinimum = 0,
            InputMaximum = messageType == ControlSurfaceMidiMessageType.PitchBend ? 16383 : 127,
            TargetBinding = Newtonsoft.Json.Linq.JObject.FromObject(target).ToObject<ControlSurfaceBinding>()!,
        };
        lock (_layoutSync)
        {
            _layout.InputMappings.Add(mapping);
            _options.LayoutModified?.Invoke();
            RefreshControls();
        }
        return Results.Ok(new { name = mapping.Name });
    }

    /// <summary>Collapse/unfold request for collapsible card types (Header, Timeline).</summary>
    private sealed class ControlSurfaceCollapseRequest
    {
        public Guid ControlId { get; set; }
        public bool Collapsed { get; set; }
    }

    /// <summary>
    /// Folds or unfolds a Header/Timeline card from the browser dashboard, mirroring the
    /// editor-side chevron. The layout change is persisted through the host's modify callback.
    /// </summary>
    private IResult HandleCollapse(ControlSurfaceCollapseRequest? request)
    {
        if (request == null || request.ControlId == Guid.Empty)
            return Results.BadRequest(new { error = "A control id is required." });

        if (!_controls.TryGetValue(request.ControlId, out var control))
        {
            // The widget may have been added after the dashboard started; refresh once and retry.
            RefreshControls();
            if (!_controls.TryGetValue(request.ControlId, out control))
                return Results.NotFound(new { error = "Control was not found." });
        }

        if (control.Type is not (ControlSurfaceControlType.Header or ControlSurfaceControlType.Timeline))
            return Results.BadRequest(new { error = "Only header and timeline cards can collapse." });

        lock (_layoutSync)
        {
            control.Collapsed = request.Collapsed;
            _options.LayoutModified?.Invoke();
            RefreshControls();
        }
        return Results.Ok(new { collapsed = control.Collapsed });
    }

    private sealed record ControlSurfaceRtcSignalRequest(string? Payload);

    private static readonly JsonSerializerOptions RealtimeJsonOptions = new()
    {
        PropertyNamingPolicy = null,
        Converters = { new JsonStringEnumConverter() },
    };

    private IResult HandleRtcSignal(ControlSurfaceRtcSignalRequest? request)
    {
        var transport = _options.RealtimeTransport;
        if (transport == null || string.IsNullOrEmpty(request?.Payload))
            return Results.NotFound(new { error = "Realtime transport is not available." });

        var reply = transport.HandleSignal(request.Payload);
        if (reply == null)
            return Results.NotFound(new { error = "Realtime transport is not available." });

        return Results.Text(reply, "application/json");
    }

    private void HandleRealtimeLine(string line)
    {
        JObject json;
        try
        {
            json = JObject.Parse(line);
        }
        catch (Exception)
        {
            return;
        }

        // The browser sends camelCase; keep the PascalCase fallback so manual clients work too.
        Guid.TryParse(json.Value<string>("controlId") ?? json.Value<string>("ControlId"), out var controlId);
        var request = new ControlSurfaceValueRequest
        {
            ControlId = controlId,
            Value = json.Value<float?>("value") ?? json.Value<float?>("Value"),
            X = json.Value<float?>("x") ?? json.Value<float?>("X"),
            Y = json.Value<float?>("y") ?? json.Value<float?>("Y"),
            Channel = json.Value<int?>("channel") ?? json.Value<int?>("Channel"),
            Text = json.Value<string>("text") ?? json.Value<string>("Text"),
            Gradient = json.Value<string>("gradient") ?? json.Value<string>("Gradient"),
        };

        HandleValueChange(request);
    }

    /// <summary>
    /// Publishes the transport playhead position for a step sequencer (editor thread). The value
    /// only changes on step boundaries, so the push rate follows the tempo, not the frame rate.
    /// </summary>
    public void SetPlayheadStep(Guid controlId, int step)
    {
        var key = $"{controlId}:ph";
        if (_values.TryGetValue(key, out var lastValue) && (int)lastValue == step)
            return;

        _values[key] = step;
        PushRealtimeState();
    }

    /// <summary>
    /// Mirrors the bound gradient of a gradient widget from the editor to browser clients (editor
    /// thread). The cache also seeds the layout payload annotation, so a fresh browser page shows
    /// the current gradient before the first realtime push arrives.
    /// </summary>
    public void SetGradient(Guid controlId, string gradientJson)
    {
        if (string.IsNullOrEmpty(gradientJson))
            return;

        if (!_controls.TryGetValue(controlId, out var control))
        {
            // The widget may have been added after the last registry rebuild; refresh once.
            RefreshControls();
            if (!_controls.TryGetValue(controlId, out control)
                || control.Type != ControlSurfaceControlType.Gradient)
            {
                return;
            }
        }
        else if (control.Type != ControlSurfaceControlType.Gradient)
        {
            return;
        }

        if (_gradientValues.TryGetValue(controlId, out var previous) && previous == gradientJson)
            return;

        _gradientValues[controlId] = gradientJson;
        PushRealtimeState();
    }

    /// <summary>Stores the latest JPEG frame of a video-texture control (editor thread).</summary>
    public void SetTextureFrame(Guid controlId, byte[] jpeg)
    {
        _textureFrames[controlId] = jpeg;
        _textureFrameVersions.AddOrUpdate(controlId, 1, (_, version) => version + 1);
    }

    /// <summary>True while at least one browser client streams the control's video feed.</summary>
    public bool HasTextureWatchers(Guid controlId)
    {
        return _textureWatchers.TryGetValue(controlId, out var watchers) && watchers > 0;
    }

    /// <summary>
    /// Streams the control's video feed as multipart/x-mixed-replace JPEG frames. Image tags
    /// cannot send headers, so the auth token may arrive as a query parameter (see IsAuthorized).
    /// </summary>
    /// <summary>
    /// Rebuilds the control registry from the live layout: widgets added while the dashboard is
    /// running (quick-add, learn, drag-drop) become addressable without a server restart.
    /// </summary>
    private void RefreshControls()
    {
        lock (_layoutSync)
        {
            _controls = _layout.Pages
                               .SelectMany(page => page.Controls)
                               .ToDictionary(control => control.Id);

            foreach (var control in _controls.Values)
            {
                if (control.Binding != null)
                    _values.TryAdd(StateKey(control.Id, ControlSurfaceAxis.Value), control.Binding.Minimum);
                if (control.XBinding != null)
                    _values.TryAdd(StateKey(control.Id, ControlSurfaceAxis.X), control.XBinding.Minimum);
                if (control.YBinding != null)
                    _values.TryAdd(StateKey(control.Id, ControlSurfaceAxis.Y), control.YBinding.Minimum);
                for (var channelIndex = 0; channelIndex < control.Channels.Count; channelIndex++)
                    _values.TryAdd(ChannelKey(control.Id, channelIndex), control.Channels[channelIndex].Binding.Minimum);
            }
        }
    }

    /// <summary>
    /// Serializes the layout registry rebuilds, payload serialization and the browser-driven
    /// mapping/collapse mutations against each other. The editor thread mutates the same layout
    /// through undoable commands without taking this lock - cross-thread consistency between the
    /// editor UI and live HTTP traffic is an accepted trade-off of the live-read design, see the
    /// host window's notes.
    /// </summary>
    private readonly object _layoutSync = new();

    private bool RefreshAndTryGetTextureControl(Guid controlId, out ControlSurfaceControl control)
    {
        RefreshControls();
        control = _controls.TryGetValue(controlId, out var found)
                      && (found.Type == ControlSurfaceControlType.VideoTexture || found.Type == ControlSurfaceControlType.Viewer)
                      && found.Binding != null
                      ? found
                      : null!;
        return control != null;
    }

    private IResult HandleTextureStream(Guid controlId, HttpContext context)
    {
        if ((!_controls.TryGetValue(controlId, out var control)
             || (control.Type != ControlSurfaceControlType.VideoTexture && control.Type != ControlSurfaceControlType.Viewer)
             || control.Binding == null)
            && (!RefreshAndTryGetTextureControl(controlId, out control)))
            return Results.NotFound(new { error = "Video texture control was not found." });

        var writeFrames = async (Stream stream) =>
        {
            var cancellation = context.RequestAborted;
            _textureWatchers.AddOrUpdate(controlId, 1, (_, watchers) => watchers + 1);
            try
            {
                var lastVersion = -1;
                while (!cancellation.IsCancellationRequested)
                {
                    if (_textureFrameVersions.TryGetValue(controlId, out var version)
                        && version != lastVersion
                        && _textureFrames.TryGetValue(controlId, out var frame))
                    {
                        lastVersion = version;
                        var header = Encoding.UTF8.GetBytes(
                            $"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n");
                        await stream.WriteAsync(header, cancellation);
                        await stream.WriteAsync(frame, cancellation);
                        await stream.WriteAsync("\r\n"u8.ToArray(), cancellation);
                        await stream.FlushAsync(cancellation);
                    }

                    await Task.Delay(15, cancellation);
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected - the watcher count is corrected below.
            }
            finally
            {
                _textureWatchers.AddOrUpdate(controlId, 0, (_, watchers) => Math.Max(0, watchers - 1));
            }
        };

        return Results.Stream(writeFrames, "multipart/x-mixed-replace; boundary=frame");
    }

    /// <summary>
    /// Full-state pushes are rate-capped: dragging a fader changes a value every frame, and
    /// serializing plus sending the whole state map at frame rate would drown slower links. The
    /// first change sends immediately; changes inside the window coalesce into one trailing push.
    /// </summary>
    private const int RealtimePushMinimumIntervalMs = 25;

    private long _lastRealtimePushTimestamp;
    private bool _realtimePushPending;
    private readonly object _realtimePushSync = new();
    private Timer? _realtimePushTimer;

    private void PushRealtimeState()
    {
        var transport = _options.RealtimeTransport;
        if (transport == null)
            return;

        lock (_realtimePushSync)
        {
            var elapsedMs = (Stopwatch.GetTimestamp() - _lastRealtimePushTimestamp) * 1000 / Stopwatch.Frequency;
            if (elapsedMs >= RealtimePushMinimumIntervalMs)
            {
                SendRealtimeState(transport);
                return;
            }

            if (_realtimePushPending)
                return;

            _realtimePushPending = true;
            _realtimePushTimer ??= new Timer(OnRealtimePushTimer, null, Timeout.Infinite, Timeout.Infinite);
            _realtimePushTimer.Change(RealtimePushMinimumIntervalMs - (int)elapsedMs, Timeout.Infinite);
        }
    }

    private void OnRealtimePushTimer(object? state)
    {
        var transport = _options.RealtimeTransport;
        if (transport == null)
            return;

        lock (_realtimePushSync)
        {
            if (!_realtimePushPending)
                return;

            _realtimePushPending = false;
            SendRealtimeState(transport);
        }
    }

    private void SendRealtimeState(IDashboardRealtimeTransport transport)
    {
        _lastRealtimePushTimestamp = Stopwatch.GetTimestamp();
        // Newtonsoft token: System.Text.Json would serialize JObject's internal structure, not the JSON.
        transport.SendJsonLine(BuildStatePayload().ToString(Newtonsoft.Json.Formatting.None));
    }

    /// <summary>
    /// The browser-facing state: float values keyed by control id plus gradient JSON keyed as
    /// <c>gradient:&lt;controlId&gt;</c> (one flat map keeps the poll and RTC payloads identical).
    /// </summary>
    private JObject BuildStatePayload()
    {
        lock (_layoutSync)
        {
            var payload = new JObject();
            foreach (var (key, value) in _values)
                payload[key] = value;

            foreach (var (controlId, gradientJson) in _gradientValues)
                payload[$"gradient:{controlId}"] = gradientJson;

            return payload;
        }
    }

    private const string DashboardHtml = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no">
          <meta name="theme-color" content="#0a0a0c">
          <title>TiXL Control Surface</title>
          <style>
            :root {

              color-scheme: dark;
              --bg: #0a0a0c;
              --card: #131317;
              --card-top: #1a1a20;
              --line: rgba(255,255,255,.08);
              --line-strong: rgba(255,255,255,.18);
              --text: #e9edf5;
              --muted: #98a2b5;
              --dim: #6d7688;
              --accent: #009eb8;
              --accent-deep: #00677a;
              --accent-soft: rgba(0,158,184,.14);
              --good: #009eb8;
              --warn: #ffb454;
              --bad: #ff6b6b;
              --radius: 14px;
              --radius-sm: 10px;
              font: 15px/1.45 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
            }
            * { box-sizing: border-box; }
            html, body { height: 100%; }
            body {
              margin: 0;
              color: var(--text);
              background:
                radial-gradient(1100px 600px at 12% -10%, rgba(0,158,184,.10), transparent 60%),
                radial-gradient(900px 500px at 100% 0%, rgba(61,220,151,.06), transparent 55%),
                var(--bg);
              -webkit-tap-highlight-color: transparent;
              /* Touch posture: fingers never text-select or rubber-band the panel. */
              user-select: none;
              -webkit-user-select: none;
              overscroll-behavior: none;
            }
            button, select, input { font: inherit; color: inherit; }
            input { user-select: text; -webkit-user-select: text; }

            /* ---- top bar ---- */
            .topbar {
              position: sticky; top: 0; z-index: 5;
              display: flex; align-items: center; gap: 1rem;
              padding: .7rem 1rem;
              background: rgba(13,15,20,.82);
              backdrop-filter: blur(14px);
              border-bottom: 1px solid var(--line);
            }
            .brand { display: flex; align-items: center; gap: .65rem; min-width: 0; }
            .mark {
              width: 1.9rem; height: 1.9rem; flex: none; border-radius: 8px;
              background: linear-gradient(145deg, var(--accent), #00677a);
              box-shadow: 0 4px 14px rgba(0,158,184,.25);
              position: relative;
            }
            .mark::after {
              content: ""; position: absolute; inset: .45rem;
              border-radius: 3px; border: 2px solid rgba(255,255,255,.85);
              border-right-color: transparent; border-bottom-color: transparent;
            }
            .titles { display: flex; flex-direction: column; min-width: 0; }
            .titles strong { font-size: .98rem; font-weight: 650; letter-spacing: .01em; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            .sub { font-size: .74rem; color: var(--dim); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            .pages { display: flex; gap: .35rem; flex: 1; overflow-x: auto; scrollbar-width: thin; padding: .15rem; }
            .pages[hidden] { display: none; }
            .page-tab {
              flex: none; padding: .45rem .85rem; border-radius: 999px; cursor: pointer;
              background: transparent; border: 1px solid var(--line); color: var(--muted);
              font-size: .85rem; font-weight: 600; white-space: nowrap;
              transition: background .15s, color .15s, border-color .15s;
            }
            .page-tab:hover { color: var(--text); border-color: var(--line-strong); }
            .page-tab[aria-selected="true"] {
              background: var(--accent-soft); border-color: rgba(0,158,184,.55); color: #cfeaf2;
            }
            .status {
              display: flex; align-items: center; gap: .45rem; flex: none;
              padding: .35rem .7rem; border-radius: 999px;
              border: 1px solid var(--line); background: rgba(255,255,255,.03);
              font-size: .78rem; color: var(--muted); font-weight: 600;
            }
            .status .dot { width: .5rem; height: .5rem; border-radius: 50%; background: var(--dim); }
            .status.ok .dot { background: var(--good); box-shadow: 0 0 8px var(--good); }
            .status.bad .dot { background: var(--bad); box-shadow: 0 0 8px var(--bad); }
            .status.bad { color: #ffc9c9; border-color: rgba(255,107,107,.35); }
            .actions { display: flex; gap: .4rem; flex: none; }
            .icon-btn {
              width: 2.2rem; height: 2.2rem; display: grid; place-items: center;
              border-radius: 8px; cursor: pointer; font-size: 1rem; line-height: 1;
              background: rgba(255,255,255,.03); border: 1px solid var(--line); color: var(--muted);
              transition: color .15s, border-color .15s, background .15s;
            }
            .icon-btn:hover { color: var(--text); border-color: rgba(0,158,184,.55); background: var(--accent-soft); }
            .midi-btn {
              height: 2.2rem; padding: 0 .7rem; border-radius: 8px; cursor: pointer;
              font-size: .85rem; font-weight: 600; letter-spacing: .04em;
              background: rgba(255,255,255,.03); border: 1px solid var(--line); color: var(--muted);
              transition: color .15s, border-color .15s, background .15s;
            }
            .midi-btn:hover { color: var(--text); border-color: rgba(0,158,184,.55); background: var(--accent-soft); }
            .midi-btn.active {
              color: #fff; border-color: rgba(0,158,184,.9); background: rgba(0,158,184,.25);
              box-shadow: 0 0 0 3px rgba(0,158,184,.14), 0 0 16px rgba(0,158,184,.12);
            }
            .control.learn-target { outline: 2px solid var(--accent); outline-offset: 2px; }
            .sidebar {
              position: fixed; top: 0; left: 0; bottom: 0; z-index: 9;
              width: 15rem; max-width: 80vw;
              background: rgba(13,15,20,.97); border-right: 1px solid var(--line);
              padding: 1rem .9rem; display: flex; flex-direction: column; gap: .4rem;
              transform: translateX(-105%); transition: transform .2s ease;
            }
            .sidebar.open { transform: translateX(0); }
            .sidebar h3 { margin: .2rem 0 .3rem; font-size: .78rem; letter-spacing: .08em; text-transform: uppercase; color: var(--dim); }
            .sidebar-link {
              text-align: left; padding: .5rem .7rem; border-radius: 8px; cursor: pointer;
              background: transparent; border: 1px solid transparent; color: var(--muted);
              font-size: .88rem; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
            }
            .sidebar-link:hover { color: var(--text); border-color: var(--line); }
            .sidebar-link[aria-selected="true"] { color: #cfeaf2; background: var(--accent-soft); border-color: rgba(0,158,184,.55); }
            .sidebar .hint { font-size: .74rem; color: var(--dim); margin-top: auto; }

            /* ---- surface ---- */
            main { padding: 1rem; overflow-x: auto; }
            #surface { --col-min: 4rem; position: relative; display: grid; gap: .8rem; grid-auto-rows: minmax(4rem, auto); }
            .control {
              position: relative; min-width: 0; min-height: 0; overflow: hidden;
              display: flex; flex-direction: column; gap: .6rem;
              padding: .85rem;
              background: linear-gradient(180deg, var(--card-top), var(--card));
              border: 1px solid var(--line); border-radius: var(--radius);
              box-shadow: 0 10px 26px rgba(0,0,0,.32), inset 0 1px 0 rgba(255,255,255,.045);
              transition: border-color .15s;
            }
            .control:hover { border-color: var(--line-strong); }
            .control:focus-within { border-color: rgba(0,158,184,.5); }
            .control.unbound { border-style: dashed; background: rgba(255,255,255,.02); }
            .head { display: flex; align-items: baseline; justify-content: space-between; gap: .5rem; flex-wrap: wrap; }
            .head .label { flex: 1 1 10ch; }
            .head .readout { margin-left: auto; }
            .label {
              font-size: .95rem; font-weight: 600; letter-spacing: .01em;
              color: var(--muted); overflow: hidden; text-overflow: ellipsis;
              display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical;
            }
            .readout { font-size: .92rem; font-weight: 650; color: var(--text); background: rgba(0,0,0,.6); border: 1px solid rgba(255,255,255,.14); border-radius: 7px; padding: .08rem .45rem; font-variant-numeric: tabular-nums; flex: none; }
            .body { flex: 1; display: flex; flex-direction: column; justify-content: center; gap: .5rem; min-height: 0; }
            .hint { color: var(--dim); font-size: .82rem; }
            .label-card .body { justify-content: center; }
            .label-text { font-size: 1.05rem; font-weight: 600; color: var(--text); overflow-wrap: anywhere; }

            /* ---- header / separator (layout-only) ---- */
            .header-card, .separator-card { background: none; border: none; box-shadow: none; padding: 0 .15rem; }
            .header-card .body { flex-direction: row; align-items: center; justify-content: space-between; gap: .6rem; }
            .header-text { font-size: 1.1rem; font-weight: 750; letter-spacing: .08em; text-transform: uppercase; color: var(--text); }
            .separator-card .body { justify-content: center; }
            .separator-rule { width: 100%; height: 2px; border-radius: 1px; margin: .35rem 0;
              background: linear-gradient(90deg, transparent, var(--line, #26262e) 12%, var(--line, #26262e) 88%, transparent); }
            .collapse-btn { flex: none; align-self: center; width: 1.6rem; height: 1.6rem; border: 1px solid transparent; border-radius: 6px;
              background: none; color: var(--muted); font-size: .8rem; line-height: 1; cursor: pointer; }
            .collapse-btn:hover { border-color: var(--accent); color: var(--text); }

            /* ---- radio group ---- */
            .radio-group { display: flex; flex-wrap: wrap; gap: .4rem; }
            .radio-option {
              flex: 1 1 auto; padding: .45rem .7rem; border-radius: 9px; border: 1px solid var(--line, #26262e);
              background: var(--bg-raise, #101014); color: var(--dim); font: inherit; font-size: .88rem; cursor: pointer;
            }
            .radio-option.selected { background: var(--accent-soft, rgba(46, 196, 182, .16)); border-color: var(--accent); color: var(--text); }

            /* ---- number field ---- */
            .number-field {
              position: relative; flex: 1; height: 2.3rem; border: 1px solid var(--line, #26262e); border-radius: 10px;
              background: var(--bg-raise, #101014); cursor: ew-resize; outline: none; overflow: hidden; --p: 0;
            }
            .number-field::after {
              content: ""; position: absolute; inset: 0; width: calc(var(--p, 0) * 100%);
              background: var(--accent-soft, rgba(46, 196, 182, .14)); pointer-events: none;
            }
            .number-field.readonly { cursor: default; opacity: .7; }
            .number-field.readonly::after { display: none; }

            /* ---- graph ---- */
            .graph { width: 100%; height: 100%; min-height: 3rem; display: block; }
            .graph polyline { fill: none; stroke: var(--accent); stroke-width: 1.5; vector-effect: non-scaling-stroke; }

            /* ---- range slider / color picker ---- */
            .range-slider { position: relative; height: 2rem; display: flex; align-items: center; cursor: pointer; touch-action: none; }
            .range-slider::before { content: ""; position: absolute; left: 0; right: 0; height: 6px; border-radius: 3px; background: var(--line, #26262e); }
            .range-fill { position: absolute; height: 6px; border-radius: 3px; background: var(--accent-soft, rgba(46, 196, 182, 0.35)); pointer-events: none; }
            .range-thumb { position: absolute; width: 16px; height: 16px; border-radius: 50%; background: var(--accent, #009eb8); border: 2px solid var(--bg, #0a0a0c); box-shadow: 0 1px 4px rgba(0, 0, 0, 0.4); }
            .range-slider.readonly { cursor: default; }
            .range-slider.readonly .range-thumb { background: var(--dim, #8a93a6); }

            /* ---- step sequencer / gradient / crossfader ---- */
            .step-seq { display: grid; gap: .4rem; flex: 1; align-content: stretch; min-height: 5.5rem; }
            .step-seq .step-cell.beat-end { border-right: 2px solid rgba(255, 255, 255, .3); border-radius: 0 6px 6px 0; }
            .step-seq .step-cell.playhead { outline: 2px solid var(--accent); outline-offset: -2px; background: var(--accent-soft); }
            .xy-pad.polar .polar-ring { position: absolute; left: 50%; top: 50%; width: calc(100% - 12px); height: calc(100% - 12px); transform: translate(-50%, -50%); border: 1px solid rgba(255,255,255,.14); border-radius: 50%; }
            .xy-pad.polar .polar-handle { position: absolute; width: 10px; height: 10px; border-radius: 50%; background: #009eb8; border: 1px solid rgba(255,255,255,.6); transform: translate(-50%, -50%); pointer-events: none; }
            .nav-link { width: 100%; align-self: stretch; padding: .45rem .6rem; border-radius: 6px; border: 1px solid var(--line-strong); background: var(--card-top); color: var(--text); cursor: pointer; font: inherit; text-align: left; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .nav-link:hover { border-color: rgba(255,107,107,.6); }
            .group-panel { border: 1px dashed rgba(255,255,255,.14); border-radius: 6px; padding: .5rem; color: rgba(233,237,245,.55); min-height: 5rem; }

            .file-picker { display: flex; flex-direction: column; gap: .4rem; min-width: 0; }
            .file-path { font-size: .78rem; color: rgba(233,237,245,.55); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .file-row { display: flex; gap: .4rem; min-width: 0; }
            .file-row input[type="text"] { flex: 1; min-width: 0; padding: .35rem .5rem; border-radius: 6px; border: 1px solid var(--line-strong); background: var(--card-top); color: var(--text); font: inherit; font-size: .82rem; }
            .file-row input[type="text"]:focus { outline: none; border-color: var(--accent); }
            .file-set { padding: .35rem .7rem; border-radius: 6px; border: 1px solid var(--line-strong); background: var(--card-top); color: var(--text); cursor: pointer; font: inherit; font-size: .82rem; }
            .file-set:hover { border-color: var(--accent); color: var(--accent); }
            .file-set:disabled, .file-row input[type="text"]:disabled { opacity: .5; cursor: not-allowed; }
            .video-tex { width: 100%; height: 100%; min-height: 6rem; object-fit: contain; background: rgba(0,0,0,.35); border-radius: 6px; display: block; }
            .step-cell {
              position: relative; min-height: 4.5rem; cursor: pointer; overflow: hidden; touch-action: none;
              border-radius: var(--radius-sm); border: 1px solid var(--line-strong);
              background: linear-gradient(180deg, #1c1c22, #16161b);
            }
            .step-fill { position: absolute; left: 0; right: 0; bottom: 0; background: linear-gradient(180deg, var(--accent), var(--accent-deep)); }
            .step-index { position: absolute; top: .25rem; left: .35rem; font-size: .6rem; color: var(--dim); font-variant-numeric: tabular-nums; pointer-events: none; }
            .step-seq.readonly .step-cell { cursor: default; }
            .step-seq.readonly .step-fill { background: var(--dim, #8a93a6); }
            .gradient-bar {
              position: relative; height: 2rem; flex: 1; cursor: pointer; touch-action: none;
              border-radius: 6px; border: 1px solid var(--line-strong);
              background: linear-gradient(90deg, #00677a, #009eb8, #bfe8f0);
            }
            .gradient-thumb {
              top: 50%; transform: translateY(-50%); border-radius: 4px; height: 20px;
              font-size: .6rem; font-weight: 700; color: #0a0a0c;
              display: flex; align-items: center; justify-content: center;
            }
            .gradient-bar.readonly { cursor: default; }
            /* ---- editable gradient (bound to a gradient parameter) ---- */
            .gradient-editor { display: flex; flex-direction: column; gap: .45rem; flex: 1; min-height: 0; justify-content: center; }
            .gradient-track {
              position: relative; height: 2.4rem; flex: none; border-radius: 8px;
              border: 1px solid var(--line-strong); touch-action: none;
            }
            .gradient-editor:not(.readonly) .gradient-track { cursor: default; }
            .gradient-editor.readonly .gradient-track { cursor: default; opacity: .85; }
            /* Handle strip below the bar, mirroring the graph's gradient editor: color swatches
               sit under the ramp, clicking the strip inserts a step, dragging a swatch down to
               the trash zone removes it. */
            .gradient-handles { position: relative; height: 1.25rem; flex: none; margin-top: .15rem; touch-action: none; }
            .gradient-editor:not(.readonly) .gradient-handles { cursor: copy; }
            .gradient-insert-line { position: absolute; top: -.4rem; bottom: -.4rem; width: 1px; background: rgba(255,255,255,.45); pointer-events: none; }
            .gradient-stop {
              position: absolute; top: 0; bottom: 0; width: .6rem; z-index: 1;
              transform: translateX(-50%);
              border: 1px solid rgba(255,255,255,.85); border-radius: 2px;
              box-shadow: 0 1px 5px rgba(0,0,0,.55); cursor: grab; touch-action: none;
            }
            .gradient-stop.selected { outline: 2px solid var(--accent); outline-offset: 1px; }
            .gradient-stop.dragging { cursor: grabbing; }
            .gradient-stop.trashing { opacity: .45; }
            .gradient-trash {
              display: none; align-items: center; justify-content: center;
              height: 1.7rem; margin-top: .2rem; flex: none; border-radius: 6px;
              border: 1px dashed rgba(255,180,84,.55); color: var(--warn);
              font-size: .72rem; font-weight: 600; letter-spacing: .04em;
            }
            .gradient-editor.trashing .gradient-trash { display: flex; }
            .gradient-trash.hover { background: rgba(255,180,84,.18); border-style: solid; color: #ffd9a0; }
            .gradient-panel { display: flex; gap: .45rem; align-items: center; flex-wrap: wrap; font-size: .78rem; color: var(--muted); }
            .gradient-panel input[type="color"] { width: 2.3rem; height: 1.9rem; padding: 0; border: 1px solid var(--line-strong); border-radius: 6px; background: rgba(0,0,0,.4); }
            .gradient-panel input[type="number"] { width: 4.4rem; padding: .3rem .4rem; border: 1px solid var(--line-strong); border-radius: 6px; background: rgba(0,0,0,.4); font: inherit; font-size: .78rem; }
            .gradient-panel select { width: auto; flex: 1 1 7rem; min-width: 0; padding: .3rem 1.7rem .3rem .5rem; }
            .gradient-del {
              flex: none; padding: .3rem .6rem; border-radius: 6px; cursor: pointer;
              border: 1px solid var(--line-strong); background: rgba(255,255,255,.03); color: var(--muted); font: inherit; font-size: .78rem;
            }
            .gradient-del:hover { border-color: var(--bad); color: #ffc9c9; }
            .gradient-del:disabled { opacity: .4; cursor: default; }
            .crossfader { display: flex; align-items: center; gap: .55rem; flex: 1; }
            .crossfader .fader { flex: 1; }
            .crossfader-end { font-size: .7rem; font-weight: 700; color: var(--muted); }

            /* ---- endless encoder / led matrix / envelope ---- */
            .encoder-wrap { display: flex; align-items: center; gap: .8rem; flex: 1; }
            .encoder-wrap .readout { flex: 1; min-width: 0; text-align: right; }
            .encoder-dial {
              width: 3.4rem; height: 3.4rem; border-radius: 50%; position: relative; flex: none;
              background: radial-gradient(circle at 50% 45%, #1c1c22, #141419);
              border: 1px solid var(--line, #26262e); cursor: ns-resize; touch-action: none;
            }
            .encoder-dial.readonly { cursor: default; }
            .encoder-dial .pointer {
              position: absolute; left: 50%; top: 50%; width: 2px; height: 42%;
              background: var(--accent, #009eb8); border-radius: 1px;
              transform-origin: 50% 0%; transform: rotate(0deg) translate(-50%, 0);
            }
            .led-matrix { display: grid; gap: .3rem; flex: 1; }
            .led-lamp { position: relative; border-radius: 6px; background: #121217; border: 1px solid var(--line, #26262e); overflow: hidden; min-height: 1.4rem; }
            .led-lamp .lamp-fill { position: absolute; inset: 0; background: linear-gradient(180deg, #009eb8, #00677a); opacity: 0; }
            .led-lamp .lamp-index { position: absolute; left: .25rem; top: .1rem; font-size: .55rem; font-weight: 700; color: rgba(255,255,255,.55); }
            .env-editor { position: relative; height: 7rem; border-radius: 10px; border: 1px solid var(--line, #26262e); background: linear-gradient(180deg, #20273395, #101015); overflow: hidden; touch-action: none; }
            .env-editor svg { position: absolute; inset: 0; width: 100%; height: 100%; }
            .env-handle { position: absolute; width: 18px; height: 18px; margin: -9px 0 0 -9px; border-radius: 50%; background: var(--accent, #009eb8); border: 2px solid #0a0a0c; cursor: grab; touch-action: none; }
            .env-handle.readonly { cursor: default; }
            .env-label { position: absolute; font-size: .55rem; font-weight: 700; color: rgba(255,255,255,.7); pointer-events: none; }

            .color-swatch { height: 2.5rem; border-radius: 10px; border: 1px solid var(--line-strong); margin-bottom: 0.65rem;
              background-image: repeating-conic-gradient(rgba(255,255,255,.08) 0 25%, transparent 0 50%); background-size: 14px 14px; }

            /* ---- badges ---- */
            .badge { font-size: 0.62rem; font-weight: 700; letter-spacing: 0.06em; padding: 0.1rem 0.4rem; border-radius: 999px; border: 1px solid var(--line, #26262e); color: var(--dim, #8a93a6); margin-left: 0.4rem; }
            .badge.accent { color: var(--accent, #009eb8); border-color: var(--accent-soft, rgba(46, 196, 182, 0.5)); }
            .head .badge { margin-left: auto; }
            .control.locked { pointer-events: none; opacity: 0.78; outline: 1px dashed rgba(255, 200, 80, 0.5); outline-offset: -3px; }
            .head .readout + .badge, .head .badge + .badge { margin-left: 0.4rem; }

            /* ---- fader ---- */
            .fader { position: relative; flex: 1; min-height: 2rem; touch-action: none; cursor: grab; outline: none; --p: 0; }
            .fader.slim { min-height: 1.4rem; }
            .fader.active { cursor: grabbing; }
            .fader .track {
              position: absolute; left: 0; right: 0; top: 50%; height: .5rem; transform: translateY(-50%);
              background: #08080a; border: 1px solid var(--line); border-radius: 999px; overflow: hidden;
            }
            .fader .fill {
              position: absolute; left: 0; top: 0; bottom: 0; width: calc(var(--p) * 100%);
              background: linear-gradient(90deg, var(--accent-deep), var(--accent));
            }
            .fader .thumb {
              position: absolute; top: 50%; left: calc(var(--p) * 100%);
              width: 1.5rem; height: 1.5rem; transform: translate(-50%, -50%);
              border-radius: 4px; background: linear-gradient(180deg, var(--accent), var(--accent-deep));
              box-shadow: 0 2px 8px rgba(0,0,0,.55), 0 0 0 3px rgba(0,158,184,.14);
              transition: box-shadow .15s;
            }
            .fader.slim .thumb { width: 1rem; height: 1rem; }
            .fader.slim .track { height: .35rem; }
            .fader.active .thumb, .fader:focus-visible .thumb { box-shadow: 0 2px 10px rgba(0,0,0,.6), 0 0 0 5px var(--accent-soft); }
            .fader.vertical { min-height: 6rem; min-width: 2.2rem; align-self: center; width: 2.4rem; flex: 1; }
            .fader.vertical .track { left: 50%; right: auto; top: 0; bottom: 0; width: .5rem; height: auto; transform: translateX(-50%); }
            .fader.vertical .fill { left: 0; right: 0; top: auto; bottom: 0; width: auto; height: calc(var(--p) * 100%); background: linear-gradient(0deg, var(--accent-deep), var(--accent)); }
            .fader.vertical .thumb { top: calc((1 - var(--p)) * 100%); left: 50%; }
            .fader.readonly { cursor: default; opacity: .6; }
            .fader.readonly .thumb { background: linear-gradient(180deg, #9aa4b6, #6d7688); }

            /* ---- knob ---- */
            .knob-wrap { flex: 1; display: flex; align-items: center; justify-content: center; min-height: 5rem; }
            .knob { width: 100%; max-width: 8.5rem; height: auto; touch-action: none; cursor: ns-resize; outline: none; }
            .knob-track { fill: none; stroke: #08080a; stroke-width: 7; stroke-linecap: round; }
            .knob-value { fill: none; stroke: var(--accent); stroke-width: 7; stroke-linecap: round; filter: drop-shadow(0 0 4px rgba(0,158,184,.35)); }
            .knob-cap { fill: #1e1e25; stroke: rgba(255,255,255,.1); stroke-width: 1; }
            .knob-tip { fill: #fff; stroke: rgba(255,255,255,.6); stroke-width: 1; filter: drop-shadow(0 0 3px rgba(0,0,0,.6)); }
            .knob.active .knob-cap, .knob:focus-visible .knob-cap { stroke: rgba(0,158,184,.6); }
            .knob.readonly { cursor: default; opacity: .6; }

            /* ---- buttons, pads, switch ---- */
            .big-button {
              flex: 1; min-height: 3rem; padding: .6rem; cursor: pointer;
              border-radius: var(--radius-sm); border: 1px solid var(--line-strong);
              background: linear-gradient(180deg, #1c1c22, #16161b);
              font-weight: 650; letter-spacing: .02em; touch-action: manipulation;
              transition: transform .06s, background .15s, box-shadow .15s, border-color .15s;
            }
            .pad:hover, .big-button:hover, select:hover { border-color: var(--accent); }
            .big-button:active, .big-button.pressed, .big-button[aria-pressed="true"] {
              background: rgba(0,158,184,.25);
              border-color: rgba(0,158,184,.9); color: #fff;
              box-shadow: 0 0 0 3px rgba(0,158,184,.14), 0 0 18px rgba(0,158,184,.15);
            }
            .big-button:active { transform: translateY(1px); }
            .big-button[disabled] { opacity: .5; cursor: default; }
            .switch-row {
              display: flex; align-items: center; justify-content: center; gap: .75rem; flex: 1;
              min-height: 2.6rem; padding: .5rem .75rem; cursor: pointer;
              border-radius: var(--radius-sm); border: 1px solid var(--line-strong);
              background: linear-gradient(180deg, #1c1c22, #16161b);
              transition: background .15s, border-color .15s, box-shadow .15s;
            }
            .switch-row.on {
              background: rgba(0,158,184,.25);
              border-color: rgba(0,158,184,.9);
              box-shadow: 0 0 0 3px rgba(0,158,184,.14), 0 0 18px rgba(0,158,184,.15);
            }
            .switch-row.on .switch-state { color: #fff; }
            .switch-state { font-size: .95rem; font-weight: 650; color: var(--muted); }
            .pads { display: grid; gap: .45rem; flex: 1; align-content: stretch; min-height: 0; overflow-y: auto; }
            .pad {
              position: relative; min-height: 2.8rem; padding: .45rem; cursor: pointer;
              border-radius: var(--radius-sm); border: 1px solid var(--line-strong);
              background: linear-gradient(180deg, #1c1c22, #16161b);
              font-size: .7rem; font-weight: 600; touch-action: manipulation; overflow: hidden; overflow-wrap: anywhere;
              transition: transform .06s, background .15s, box-shadow .15s, border-color .15s;
            }
            .pad.active, .pad:active {
              background: rgba(0,158,184,.25); border-color: rgba(0,158,184,.9); color: #fff;
              box-shadow: 0 0 0 2px rgba(0,158,184,.14), 0 0 16px rgba(0,158,184,.12);
            }
            .pad:active { transform: translateY(1px); }
            .pad[disabled] { opacity: .45; cursor: default; }
            .pad .index { position: absolute; top: .25rem; left: .4rem; font-size: .62rem; color: var(--dim); font-variant-numeric: tabular-nums; }
            .pad.active .index { color: rgba(255,255,255,.7); }

            /* ---- multi slider ---- */
            .multi-slider { display: flex; flex-direction: column; gap: .5rem; flex: 1; justify-content: center; min-height: 0; overflow-y: auto; }
            .multi-row { display: grid; grid-template-columns: minmax(3.5rem, 28%) 1fr 3.2rem; gap: .6rem; align-items: center; }
            .multi-row .label { font-size: .7rem; letter-spacing: .04em; }
            .multi-row .readout { font-size: .76rem; text-align: right; }

            /* ---- meter ---- */
            .meter { display: flex; gap: 2px; flex: 1; align-items: stretch; min-height: 1.1rem; }
            .meter .cell { flex: 1; border-radius: 2px; background: rgba(255,255,255,.06); transition: background .08s; }
            .meter .cell.lit { background: var(--accent); box-shadow: 0 0 6px var(--accent-soft); }
            .meter .cell.warm { background: var(--warn); box-shadow: 0 0 6px rgba(255,180,84,.5); }
            .meter .cell.hot { background: var(--bad); box-shadow: 0 0 6px rgba(255,107,107,.55); }
            .meter.vertical { flex-direction: column-reverse; min-width: 1.1rem; min-height: 5rem; align-self: center; width: 1.4rem; }

            /* ---- xy pad ---- */
            .xy-pad {
              position: relative; flex: 1; min-height: 4rem; overflow: hidden; touch-action: none; outline: none;
              border: 1px solid var(--line-strong); border-radius: var(--radius-sm); cursor: crosshair;
              background:
                repeating-linear-gradient(0deg, rgba(255,255,255,.05) 0 1px, transparent 1px 25%),
                repeating-linear-gradient(90deg, rgba(255,255,255,.05) 0 1px, transparent 1px 25%),
                radial-gradient(120% 120% at 50% 0%, #181820, #0d0d10);
            }
            .xy-guide { position: absolute; background: rgba(0,158,184,.28); pointer-events: none; }
            .xy-guide.h { left: 0; right: 0; height: 1px; }
            .xy-guide.v { top: 0; bottom: 0; width: 1px; }
            .xy-crosshair {
              position: absolute; width: 1.05rem; height: 1.05rem; border-radius: 50%;
              border: 2px solid #fff; background: var(--accent);
              box-shadow: 0 0 12px rgba(0,158,184,.5);
              transform: translate(-50%, -50%); pointer-events: none;
            }
            .xy-readout { display: flex; gap: .9rem; flex: none; font-size: .76rem; color: var(--muted); font-variant-numeric: tabular-nums; }
            .xy-readout b { color: var(--accent); font-weight: 650; }

            /* ---- selector ---- */
            select {
              width: 100%; padding: .6rem 2rem .6rem .75rem; cursor: pointer;
              border-radius: var(--radius-sm); border: 1px solid var(--line-strong);
              background-color: #101014;
              background-image: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 12 8'%3E%3Cpath d='M1 1l5 5 5-5' fill='none' stroke='%2398a2b5' stroke-width='1.8' stroke-linecap='round'/%3E%3C/svg%3E");
              background-repeat: no-repeat; background-position: right .7rem center; background-size: .7rem;
              appearance: none; -webkit-appearance: none;
            }
            select:focus-visible { outline: 2px solid var(--accent-soft); outline-offset: 1px; }

            /* ---- empty state + toast ---- */
            .empty {
              display: flex; flex-direction: column; align-items: center; gap: .4rem;
              padding: 3rem 1rem; text-align: center; color: var(--dim);
              border: 1px dashed var(--line-strong); border-radius: var(--radius);
            }
            .empty strong { color: var(--muted); font-size: .95rem; }
            .empty[hidden] { display: none; }
            .toast {
              position: fixed; left: 50%; bottom: 1.1rem; transform: translateX(-50%);
              max-width: min(92vw, 34rem); padding: .6rem .9rem; z-index: 10;
              border-radius: var(--radius-sm); border: 1px solid rgba(255,107,107,.4);
              border-left: 3px solid var(--bad);
              background: rgba(24,16,20,.96); color: #ffd7d7; font-size: .84rem;
              box-shadow: 0 12px 30px rgba(0,0,0,.5);
            }
            .toast[hidden] { display: none; }
            :focus-visible { outline: 2px solid rgba(0,158,184,.7); outline-offset: 2px; }
            @media (max-width: 640px) {
              .topbar { flex-wrap: wrap; gap: .6rem; padding: .6rem .7rem; }
              .pages { order: 3; width: 100%; flex: 1 1 100%; }
              main { padding: .7rem; }
              #surface { gap: .6rem; }
              .control { padding: .7rem; }
            }
              /* ---- touch targets: interactive controls keep a 44px+ hit area ---- */
              .radio-group > * { min-height: 2.75rem; }
              select, .topbar button { min-height: 2.75rem; }

            /* ---- compact mode: narrow screens re-flow the authored grid into a 2-column list ---- */
            .compact { grid-template-columns: repeat(2, minmax(0, 1fr)) !important; grid-template-rows: none !important; min-height: 0 !important; }
            .compact .control { grid-column: auto !important; grid-row: auto !important; position: static !important; min-height: 5.5rem; }
            .compact .control[data-control-type="Header"], .compact .control[data-control-type="Separator"],
            .compact .control[data-control-type="Timeline"] { grid-column: 1 / -1 !important; }
            .compact .xy-pad { min-height: 11rem; }
            .compact .env-editor { min-height: 9rem; }
            .compact .step-seq { min-height: 7rem; }
            .compact .fader.vertical { min-height: 9rem; }
            .compact .knob-wrap { min-height: 8rem; }
          </style>
        </head>
        <body>
          <header class="topbar">
            <div class="brand">
              <span class="mark" aria-hidden="true"></span>
              <span class="titles">
                <strong id="title">TiXL Control Surface</strong>
                <span class="sub" id="subtitle">Connecting to the editor</span>
              </span>
            </div>
            <nav class="pages" id="pages" role="tablist" aria-label="Pages"></nav>
            <div class="status" id="status" role="status"><span class="dot"></span><span id="status-text">Connecting</span></div>
            <div class="actions">
              <button id="midi-learn-btn" class="midi-btn" aria-label="MIDI learn" title="MIDI learn: click a widget, then move a MIDI control">MIDI</button>
              <button id="menu-btn" class="icon-btn" aria-label="Toggle menu" title="Menu">&#9776;</button>
              <button id="fs-btn" class="icon-btn" aria-label="Toggle fullscreen" title="Fullscreen">&#9974;</button>
            </div>
          </header>
          <aside class="sidebar" id="sidebar" aria-label="Dashboard menu">
            <h3>Pages</h3>
            <div id="sidebar-pages" style="display:flex;flex-direction:column;gap:.3rem;"></div>
            <span class="hint">Switch pages, or edit the dashboard in the TiXL editor.</span>
          </aside>
          <main>
            <div id="surface"></div>
            <div class="empty" id="empty" hidden>
              <strong>This page has no widgets</strong>
              <span>Add controls in the TiXL editor, then reload this page.</span>
            </div>
          </main>
          <div class="toast" id="toast" role="status" hidden></div>
          <script>
            const titleEl = document.querySelector("#title");
            const subtitleEl = document.querySelector("#subtitle");
            const pagesEl = document.querySelector("#pages");
            const sidebarEl = document.querySelector("#sidebar");
            const sidebarPagesEl = document.querySelector("#sidebar-pages");
            const menuBtn = document.querySelector("#menu-btn");
            const fsBtn = document.querySelector("#fs-btn");
            menuBtn.addEventListener("click", (event) => {
              event.stopPropagation();
              sidebarEl.classList.toggle("open");
            });
            sidebarEl.addEventListener("click", (event) => event.stopPropagation());
            document.addEventListener("click", (event) => {
              if (sidebarEl.classList.contains("open") && !sidebarEl.contains(event.target)) {
                sidebarEl.classList.remove("open");
              }
            });
            fsBtn.addEventListener("click", () => {
              if (document.fullscreenElement) {
                document.exitFullscreen().catch(() => {});
              } else {
                document.documentElement.requestFullscreen().catch(() => {});
              }
            });
            const surface = document.querySelector("#surface");
            const emptyEl = document.querySelector("#empty");
            const statusEl = document.querySelector("#status");
            const statusText = document.querySelector("#status-text");
            const toastEl = document.querySelector("#toast");

            // Touch posture: a long-press inside the dashboard must not open the browser
            // context menu mid-gesture (right-click has no role on a control surface).
            document.addEventListener("contextmenu", event => {
              if (event.target.closest("#surface")) event.preventDefault();
            });

            // Double-tap a scalar card to type an exact value (mirrors the editor's typed-value popup).
            document.addEventListener("dblclick", event => {
              const card = event.target.closest("#surface .control");
              if (!card || !layout) return;
              const type = card.dataset.controlType;
              if (!["Fader", "Crossfader", "Knob", "Timeline"].includes(type)) return;
              const page = layout.Pages[activePage] || layout.Pages[0];
              const control = page && page.Controls.find(c => c.Id === card.dataset.controlId);
              const binding = control && control.Binding;
              if (!control || !binding || binding.Mode === "ReadOnly" || control.IsReadOnly) return;
              const current = state[control.Id] !== undefined ? state[control.Id] : binding.Minimum;
              const typed = Number(prompt(`${control.Label} (${binding.Minimum} - ${binding.Maximum})`, current));
              if (!Number.isFinite(typed)) return;
              queueValue(control, Math.max(binding.Minimum, Math.min(binding.Maximum, typed)));
              showToast(`Set ${control.Label} to ${typed}`);
            });

            let layout = null;
            let activePage = 0;
            let state = {};
            let token = sessionStorage.getItem("tixl-control-token") || "";
            const pending = new Map();
            // Gradient annotations from a late /api/layout refresh: the window pushes gradient
            // values right after the server starts, so a page fetched earlier can pick them up here.
            const pendingGradients = new Map();
            let flushTimer = 0;
            let toastTimer = 0;
            let updaters = [];
            let pageSignature = "";
            // Widgets being dragged keep their own value until the pointer is released, so the
            // 500 ms state poll cannot fight the operator's finger.
            const dragging = new Set();

            const clamp01 = value => Math.max(0, Math.min(1, value));
            const rangeOf = binding => (binding.Maximum - binding.Minimum) || 1;
            const normalize = (binding, value) => clamp01((Number(value) - binding.Minimum) / rangeOf(binding));
            const denormalize = (binding, p) => binding.Minimum + clamp01(p) * rangeOf(binding);
            const isOn = (binding, value) => Number(value) >= (binding.Minimum + binding.Maximum) / 2;

            function format(value, binding) {
              const number = Number(value);
              if (!Number.isFinite(number)) return "-";
              if (binding && binding.Step >= 1) return number.toFixed(0);
              return binding && Math.abs(rangeOf(binding)) >= 100 ? number.toFixed(1) : number.toFixed(3);
            }

            function formatTime(value) {
              const total = Math.max(0, Number(value) || 0);
              const minutes = Math.floor(total / 60);
              const seconds = total - minutes * 60;
              return `${minutes}:${seconds.toFixed(1).padStart(4, "0")}`;
            }

            function setStatus(kind, text) {
              statusEl.className = "status " + kind;
              statusText.textContent = text;
            }

            function showToast(message) {
              toastEl.textContent = message;
              toastEl.hidden = false;
              clearTimeout(toastTimer);
              toastTimer = setTimeout(() => { toastEl.hidden = true; }, 4000);
            }

            async function api(path, options = {}) {
              const headers = new Headers(options.headers || {});
              if (token) headers.set("Authorization", `Bearer ${token}`);
              if (options.body) headers.set("Content-Type", "application/json");
              let response = await fetch(path, { ...options, headers });
              if (response.status === 401) {
                token = prompt("Enter the TiXL control-surface access token") || "";
                if (!token) throw new Error("Access token required");
                sessionStorage.setItem("tixl-control-token", token);
                headers.set("Authorization", `Bearer ${token}`);
                response = await fetch(path, { ...options, headers });
              }
              if (!response.ok) throw new Error(`Request failed (${response.status})`);
              return response;
            }

            function queueValue(control, value, axis) {
              const key = axis ? `${control.Id}:${axis}` : control.Id;
              pending.set(key, axis ? { controlId: control.Id, [axis]: value } : { controlId: control.Id, value });
              if (!flushTimer) flushTimer = setTimeout(flushValues, 30);
            }

            function queueChannel(control, channel, value) {
              pending.set(`${control.Id}:c${channel}`, { controlId: control.Id, channel, value });
              if (!flushTimer) flushTimer = setTimeout(flushValues, 30);
            }

            async function flushValues() {
              flushTimer = 0;
              const batch = [...pending.values()];
              pending.clear();
              for (const change of batch) {
                if (rtcChannel) {
                  try {
                    console.log("rtc send: " + JSON.stringify(change));
                    rtcChannel.send(JSON.stringify(change));
                  } catch (error) {
                    rtcChannel = null;
                    showToast(error.message);
                  }
                  continue;
                }
                try {
                  const response = await api("/api/values", { method: "POST", body: JSON.stringify(change) });
                  const result = await response.json();
                  if ("value" in result) state[change.controlId] = result.value;
                  if ("channel" in result) state[`${change.controlId}:c${result.channel}`] = result.value;
                  if ("x" in result) state[`${change.controlId}:x`] = result.x;
                  if ("y" in result) state[`${change.controlId}:y`] = result.y;
                } catch (error) {
                  showToast(error.message);
                }
              }
            }

            function attachKeyboard(element, binding, get, set) {
              element.addEventListener("keydown", event => {
                const step = binding.Step > 0 ? binding.Step / rangeOf(binding) : 0.02;
                let next = null;
                if (event.key === "ArrowUp" || event.key === "ArrowRight") next = get() + step;
                else if (event.key === "ArrowDown" || event.key === "ArrowLeft") next = get() - step;
                else if (event.key === "PageUp") next = get() + step * 10;
                else if (event.key === "PageDown") next = get() - step * 10;
                else if (event.key === "Home") next = 0;
                else if (event.key === "End") next = 1;
                else return;
                event.preventDefault();
                set(clamp01(next));
              });
            }

            function createFader(control, binding, options) {
              const vertical = !!options.vertical;
              const readOnly = binding.Mode === "ReadOnly";
              const element = document.createElement("div");
              element.className = "fader" + (vertical ? " vertical" : "") + (options.slim ? " slim" : "") + (readOnly ? " readonly" : "");
              element.tabIndex = readOnly ? -1 : 0;
              element.setAttribute("role", "slider");
              element.setAttribute("aria-label", options.ariaLabel || control.Label);
              element.setAttribute("aria-valuemin", binding.Minimum);
              element.setAttribute("aria-valuemax", binding.Maximum);
              element.setAttribute("aria-orientation", vertical ? "vertical" : "horizontal");
              if (readOnly) element.setAttribute("aria-disabled", "true");
              element.innerHTML = '<div class="track"><div class="fill"></div></div><div class="thumb"></div>';
              let p = 0;
              const paint = () => {
                element.style.setProperty("--p", p.toFixed(4));
                element.setAttribute("aria-valuenow", denormalize(binding, p).toFixed(3));
                if (options.onPaint) options.onPaint(denormalize(binding, p));
              };
              const fromPointer = event => {
                const rect = element.getBoundingClientRect();
                const raw = vertical
                  ? 1 - (event.clientY - rect.top) / rect.height
                  : (event.clientX - rect.left) / rect.width;
                p = clamp01(raw);
                paint();
                options.send(denormalize(binding, p));
              };
              if (!readOnly) {
                let finePointer = null;
                let fineBase = 0;
                let finePos = 0;
                element.addEventListener("pointerdown", event => {
                  event.preventDefault();
                  // Multitouch: a second finger on an already-dragging widget becomes a fine adjust.
                  if (dragging.has(options.dragKey)) {
                    if (finePointer !== null) return;
                    finePointer = event.pointerId;
                    fineBase = p;
                    finePos = vertical ? event.clientY : event.clientX;
                    try { element.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                    return;
                  }
                  try { element.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                  dragging.add(options.dragKey);
                  element.classList.add("active");
                  fromPointer(event);
                });
                element.addEventListener("pointermove", event => {
                  if (event.pointerId === finePointer) {
                    const rect = element.getBoundingClientRect();
                    const axisSize = vertical ? rect.height : rect.width;
                    const axisPos = vertical ? event.clientY : event.clientX;
                    const fine = fineBase + (vertical ? -1 : 1) * (axisPos - finePos) / axisSize * 0.15;
                    p = clamp01(fine);
                    paint();
                    options.send(denormalize(binding, p));
                    return;
                  }
                  if (element.hasPointerCapture(event.pointerId)) fromPointer(event);
                });
                const release = event => {
                  if (event.pointerId === finePointer) {
                    finePointer = null;
                    return;
                  }
                  if (!element.hasPointerCapture(event.pointerId)) return;
                  element.releasePointerCapture(event.pointerId);
                  element.classList.remove("active");
                  dragging.delete(options.dragKey);
                  applyState();
                };
                element.addEventListener("pointerup", release);
                element.addEventListener("pointercancel", release);
                attachKeyboard(element, binding, () => p, next => { p = next; paint(); options.send(denormalize(binding, p)); });
              }
              paint();
              return {
                el: element,
                update(value) {
                  if (dragging.has(options.dragKey)) return;
                  p = normalize(binding, value);
                  paint();
                }
              };
            }

            function polar(radius, degrees) {
              const radians = degrees * Math.PI / 180;
              return [50 + radius * Math.cos(radians), 50 + radius * Math.sin(radians)];
            }

            function arcPath(radius, fromDegrees, toDegrees) {
              const [x0, y0] = polar(radius, fromDegrees);
              const [x1, y1] = polar(radius, toDegrees);
              const large = toDegrees - fromDegrees > 180 ? 1 : 0;
              return `M ${x0.toFixed(2)} ${y0.toFixed(2)} A ${radius} ${radius} 0 ${large} 1 ${x1.toFixed(2)} ${y1.toFixed(2)}`;
            }

            function createKnob(control, binding, options) {
              const send = options.send;
              const dragKey = options.dragKey;
              const readOnly = binding.Mode === "ReadOnly";
              const wrap = document.createElement("div");
              wrap.className = "knob-wrap";
              wrap.innerHTML =
                '<svg class="knob' + (readOnly ? " readonly" : "") + '" viewBox="0 0 100 100" role="slider" tabindex="' + (readOnly ? -1 : 0) + '">' +
                '<path class="knob-track" d="' + arcPath(38, 135, 405) + '"></path>' +
                '<path class="knob-value" d=""></path>' +
                '<circle class="knob-cap" cx="50" cy="50" r="26"></circle>' +
                '<circle class="knob-tip" cx="50" cy="12" r="4.2"></circle>' +
                '</svg>';
              const svg = wrap.querySelector(".knob");
              const valueArc = wrap.querySelector(".knob-value");
              const pointer = wrap.querySelector(".knob-tip");
              svg.setAttribute("aria-label", control.Label);
              svg.setAttribute("aria-valuemin", binding.Minimum);
              svg.setAttribute("aria-valuemax", binding.Maximum);
              if (readOnly) svg.setAttribute("aria-disabled", "true");
              let p = 0;
              const paint = () => {
                const degrees = 135 + 270 * p;
                valueArc.setAttribute("d", p > 0.002 ? arcPath(38, 135, degrees) : "");
                pointer.setAttribute("transform", `rotate(${(degrees - 270).toFixed(2)} 50 50)`);
                svg.setAttribute("aria-valuenow", denormalize(binding, p).toFixed(3));
                if (options.onPaint) options.onPaint(denormalize(binding, p));
              };
              if (!readOnly) {
                let startY = 0;
                let startX = 0;
                let startP = 0;
                let finePointer = null;
                let fineStartY = 0;
                let fineStartX = 0;
                let fineStartP = 0;
                svg.addEventListener("pointerdown", event => {
                  // Multitouch: a second finger on an already-dragging knob is a fine adjust.
                  if (dragging.has(dragKey)) {
                    if (finePointer !== null) return;
                    event.preventDefault();
                    finePointer = event.pointerId;
                    fineStartY = event.clientY;
                    fineStartX = event.clientX;
                    fineStartP = p;
                    try { svg.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                    return;
                  }
                  event.preventDefault();
                  try { svg.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                  dragging.add(dragKey);
                  svg.classList.add("active");
                  startY = event.clientY;
                  startX = event.clientX;
                  startP = p;
                });
                svg.addEventListener("pointermove", event => {
                  if (!svg.hasPointerCapture(event.pointerId)) return;
                  if (event.pointerId === finePointer) {
                    const fineTravel = (fineStartY - event.clientY) + (event.clientX - fineStartX);
                    p = clamp01(fineStartP + fineTravel / 1400);
                    paint();
                    send(denormalize(binding, p));
                    return;
                  }
                  const travel = (startY - event.clientY) + (event.clientX - startX);
                  p = clamp01(startP + travel / 220);
                  paint();
                  send(denormalize(binding, p));
                });
                const release = event => {
                  if (event.pointerId === finePointer) {
                    // Re-seed the base drag so it continues smoothly from the fine-adjusted value.
                    startY = event.clientY;
                    startX = event.clientX;
                    startP = p;
                    finePointer = null;
                    return;
                  }
                  if (!svg.hasPointerCapture(event.pointerId)) return;
                  svg.releasePointerCapture(event.pointerId);
                  svg.classList.remove("active");
                  dragging.delete(dragKey);
                  applyState();
                };
                svg.addEventListener("pointerup", release);
                svg.addEventListener("pointercancel", release);
                svg.addEventListener("wheel", event => {
                  event.preventDefault();
                  p = clamp01(p - Math.sign(event.deltaY) * 0.03);
                  paint();
                  send(denormalize(binding, p));
                }, { passive: false });
                attachKeyboard(svg, binding, () => p, next => { p = next; paint(); send(denormalize(binding, p)); });
              }
              paint();
              return { el: wrap, update(value) { if (dragging.has(dragKey)) return; p = normalize(binding, value); paint(); } };
            }

            function createMeter(binding, vertical) {
              const element = document.createElement("div");
              element.className = "meter" + (vertical ? " vertical" : "");
              element.setAttribute("role", "meter");
              element.setAttribute("aria-valuemin", binding.Minimum);
              element.setAttribute("aria-valuemax", binding.Maximum);
              const cells = [];
              for (let i = 0; i < 22; i++) {
                const cell = document.createElement("span");
                cell.className = "cell";
                element.append(cell);
                cells.push(cell);
              }
              return {
                el: element,
                update(value) {
                  const p = normalize(binding, value);
                  element.setAttribute("aria-valuenow", Number(value).toFixed(3));
                  cells.forEach((cell, index) => {
                    const position = (index + 0.5) / cells.length;
                    cell.className = "cell" + (position <= p ? (position > 0.9 ? " hot" : position > 0.75 ? " warm" : " lit") : "");
                  });
                }
              };
            }

            function badge(text, modifier) {
              const element = document.createElement("span");
              element.className = "badge" + (modifier ? " " + modifier : "");
              element.textContent = text;
              return element;
            }

            function addHead(card, control, withReadout) {
              const head = document.createElement("div");
              head.className = "head";
              const label = document.createElement("span");
              label.className = "label";
              label.textContent = control.Label || control.WidgetName || control.Type;
              head.append(label);
              if (control.IsReadOnly) head.append(badge("RO"));
              if (control.IsInverted) head.append(badge("INV", "accent"));
              let readout = null;
              if (withReadout) {
                readout = document.createElement("span");
                readout.className = "readout";
                head.append(readout);
              }
              card.append(head);
              return readout;
            }

            function addBody(card) {
              const body = document.createElement("div");
              body.className = "body";
              card.append(body);
              return body;
            }

            function addHint(card, text) {
              card.classList.add("unbound");
              const hint = document.createElement("span");
              hint.className = "hint";
              hint.textContent = text;
              addBody(card).append(hint);
            }

            // Editable gradient widget with the graph editor's logic: color swatches under the
            // ramp, click the strip to insert a step, drag a swatch down to the trash zone to
            // remove it, click a swatch to edit its color, plus reverse and distribute evenly.
            function buildGradientEditor(control, binding, register) {
              const readOnly = binding.Mode === "ReadOnly" || control.IsReadOnly === true;
              const key = `gradient:${control.Id}`;
              const wrap = document.createElement("div");
              wrap.className = "gradient-editor" + (readOnly ? " readonly" : "");
              const track = document.createElement("div");
              track.className = "gradient-track";
              const handleRow = document.createElement("div");
              handleRow.className = "gradient-handles";
              const insertLine = document.createElement("div");
              insertLine.className = "gradient-insert-line";
              insertLine.style.display = "none";
              handleRow.append(insertLine);
              const trash = document.createElement("div");
              trash.className = "gradient-trash";
              trash.textContent = "Drag here to remove";
              const panel = document.createElement("div");
              panel.className = "gradient-panel";
              wrap.append(track, handleRow, trash, panel);

              const colorInput = document.createElement("input");
              colorInput.type = "color";
              colorInput.setAttribute("aria-label", `${control.Label} stop color`);
              const positionInput = document.createElement("input");
              positionInput.type = "number";
              positionInput.min = "0";
              positionInput.max = "1";
              positionInput.step = "0.001";
              positionInput.setAttribute("aria-label", `${control.Label} stop position`);
              const alphaInput = document.createElement("input");
              alphaInput.type = "number";
              alphaInput.min = "0";
              alphaInput.max = "1";
              alphaInput.step = "0.01";
              alphaInput.setAttribute("aria-label", `${control.Label} stop alpha`);
              const interpSelect = document.createElement("select");
              interpSelect.setAttribute("aria-label", `${control.Label} interpolation`);
              for (const name of ["Linear", "Hold", "Smooth", "OkLab", "Spline"]) {
                const item = document.createElement("option");
                item.value = name;
                item.textContent = name;
                interpSelect.append(item);
              }
              const reverseButton = document.createElement("button");
              reverseButton.type = "button";
              reverseButton.className = "gradient-del";
              reverseButton.textContent = "Reverse";
              const distributeButton = document.createElement("button");
              distributeButton.type = "button";
              distributeButton.className = "gradient-del";
              distributeButton.textContent = "Spread";
              const removeButton = document.createElement("button");
              removeButton.type = "button";
              removeButton.className = "gradient-del";
              removeButton.textContent = "Remove";
              const usageHint = document.createElement("span");
              usageHint.className = "hint";
              usageHint.textContent = readOnly
                                          ? "Read-only gradient"
                                          : "Drag swatches · click the strip to add · drag down to remove";
              panel.append(colorInput, positionInput, alphaInput, interpSelect, reverseButton, distributeButton, removeButton, usageHint);

              const parse = text => {
                try {
                  const parsed = JSON.parse(text);
                  if (parsed && Array.isArray(parsed.steps) && parsed.steps.length) return parsed;
                } catch { /* malformed push keeps the current ramp */ }
                return null;
              };

              const defaultGradient = () => ({
                interpolation: "Linear",
                steps: [
                  { p: 0, c: [0.07, 0.07, 0.09, 1] },
                  { p: 0.5, c: [0, 0.62, 0.72, 1] },
                  { p: 1, c: [0.94, 0.97, 0.96, 1] },
                ],
              });

              let gradient = parse(control.Gradient) || defaultGradient();
              let selected = null;
              let dragPointer = null;
              let dragStartX = 0;
              let dragStartY = 0;
              const handles = new Map();

              const sortedSteps = () => [...gradient.steps].sort((a, b) => a.p - b.p);

              const sample = (grad, p) => {
                const steps = sortedSteps();
                if (!steps.length) return [0, 0, 0, 1];
                if (p <= steps[0].p) return steps[0].c;
                for (let i = 0; i < steps.length - 1; i++) {
                  const a = steps[i];
                  const b = steps[i + 1];
                  if (p <= b.p) {
                    // Hold renders solid left-band colors, exactly like Gradient.Sample; the
                    // other interpolations approximate with a linear ramp in the strip preview.
                    if (grad.interpolation === "Hold") return a.c;
                    const k = b.p === a.p ? 0 : (p - a.p) / (b.p - a.p);
                    return a.c.map((v, ci) => v + (b.c[ci] - v) * k);
                  }
                }
                return steps[steps.length - 1].c;
              };

              const cssColor = c =>
                `rgba(${c.slice(0, 3).map(v => Math.round(clamp01(v) * 255)).join(",")},${clamp01(c[3] === undefined ? 1 : c[3]).toFixed(3)})`;

              const toCss = grad => {
                const steps = sortedSteps();
                if (grad.interpolation === "Hold") {
                  const parts = [];
                  let pos = 0;
                  steps.forEach((s, i) => {
                    const end = i + 1 < steps.length ? steps[i + 1].p : 1;
                    parts.push(`${cssColor(s.c)} ${(pos * 100).toFixed(2)}%`, `${cssColor(s.c)} ${(end * 100).toFixed(2)}%`);
                    pos = end;
                  });
                  return `linear-gradient(90deg, ${parts.join(",")})`;
                }
                return `linear-gradient(90deg, ${steps.map(s => `${cssColor(s.c)} ${(s.p * 100).toFixed(2)}%`).join(",")})`;
              };

              const paint = () => {
                if (!gradient) return;
                track.style.background = toCss(gradient);
                const seen = new Set();
                for (const step of sortedSteps()) {
                  seen.add(step);
                  let handle = handles.get(step);
                  if (!handle) {
                    handle = document.createElement("div");
                    handle.className = "gradient-stop";
                    handle.step = step;
                    handleRow.append(handle);
                    attachHandleEvents(handle);
                    handles.set(step, handle);
                  }
                  handle.classList.toggle("selected", step === selected);
                  handle.style.left = `${(step.p * 100).toFixed(2)}%`;
                  handle.style.background = cssColor(step.c);
                }

                for (const [step, handle] of [...handles]) {
                  if (!seen.has(step)) {
                    handle.remove();
                    handles.delete(step);
                  }
                }

                const rgba = value => Number(value ?? 0);
                colorInput.value = selected
                                       ? "#" + selected.c.slice(0, 3).map(v => Math.round(clamp01(rgba(v)) * 255).toString(16).padStart(2, "0")).join("")
                                       : "";
                colorInput.disabled = !selected;
                positionInput.value = selected ? selected.p.toFixed(3) : "";
                positionInput.disabled = !selected;
                alphaInput.value = selected ? clamp01(selected.c[3] === undefined ? 1 : selected.c[3]).toFixed(2) : "";
                alphaInput.disabled = !selected;
                removeButton.disabled = !selected || gradient.steps.length <= 1;
                distributeButton.disabled = gradient.steps.length < 2;
                interpSelect.value = gradient.interpolation || "Linear";
              };

              const send = () => {
                if (readOnly) return;
                const payload = {
                  controlId: control.Id,
                  gradient: JSON.stringify({
                    interpolation: gradient.interpolation || "Linear",
                    steps: gradient.steps.map(s => ({ p: Number(clamp01(s.p).toFixed(4)), c: s.c.map(v => Number(clamp01(v).toFixed(4))) })),
                  }),
                };
                // Record the sent serialization so the next state echo cannot re-adopt mid-edit.
                lastPushed = payload.gradient;
                pending.set(control.Id, payload);
                if (!flushTimer) flushTimer = setTimeout(flushValues, 30);
              };

              const selectAndPaint = step => {
                selected = step;
                paint();
              };

              const positionAt = event => {
                const rect = handleRow.getBoundingClientRect();
                return clamp01((event.clientX - rect.left) / Math.max(1, rect.width));
              };

              // Anchors the shared color input under the swatch so the picker opens at the handle,
              // mirroring the graph editor's per-handle color popup.
              function positionColorInputAt(handle) {
                const rect = handle.getBoundingClientRect();
                colorInput.style.position = "fixed";
                colorInput.style.left = `${Math.round(rect.left + rect.width / 2)}px`;
                colorInput.style.top = `${Math.round(rect.bottom + 6)}px`;
                colorInput.style.zIndex = "5";
                const restore = () => {
                  colorInput.style.position = "";
                  colorInput.style.left = "";
                  colorInput.style.top = "";
                  colorInput.style.zIndex = "";
                  colorInput.removeEventListener("change", restore);
                  colorInput.removeEventListener("blur", restore);
                };
                colorInput.addEventListener("change", restore);
                colorInput.addEventListener("blur", restore);
              }

              const addStopAt = event => {
                if (readOnly) return;
                const p = positionAt(event);
                const step = { p, c: [...sample(gradient, p)] };
                gradient.steps.push(step);
                selectAndPaint(step);
                send();
              };

              const trashThreshold = () => {
                const rowRect = handleRow.getBoundingClientRect();
                return rowRect.bottom + 18;
              };

              let dragMoved = false;
              let dragTrashing = false;

              const beginDrag = (event, handle) => {
                if (readOnly) return;
                event.preventDefault();
                event.stopPropagation();
                selectAndPaint(handle.step);
                dragPointer = event.pointerId;
                dragMoved = false;
                dragTrashing = false;
                dragStartX = event.clientX;
                dragStartY = event.clientY;
                try { handle.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                handle.classList.add("dragging");
                wrap.classList.add("trashing");
              };

              const moveDrag = (event, handle) => {
                if (dragPointer !== event.pointerId) return;
                if (Math.abs(event.clientY - dragStartY) > 3 || Math.abs(event.clientX - dragStartX) > 3)
                  dragMoved = true;
                dragTrashing = dragMoved && event.clientY > trashThreshold();
                handle.classList.toggle("trashing", dragTrashing);
                trash.classList.toggle("hover", dragTrashing);
                if (!dragTrashing) {
                  handle.step.p = positionAt(event);
                }
                paint();
                if (!dragTrashing) send();
              };

              const endDrag = (event, handle) => {
                if (dragPointer !== event.pointerId) return;
                dragPointer = null;
                handle.classList.remove("dragging", "trashing");
                trash.classList.remove("hover");
                wrap.classList.remove("trashing");
                if (dragTrashing && gradient.steps.length > 1) {
                  gradient.steps = gradient.steps.filter(step => step !== handle.step);
                  if (selected === handle.step) selected = null;
                  paint();
                  send();
                  return;
                }
                if (!dragMoved) {
                  // Plain click on a swatch: open the color picker at the handle like the graph does.
                  positionColorInputAt(handle);
                  selectAndPaint(handle.step);
                  try { colorInput.showPicker(); } catch { /* falls back to the panel input */ }
                  return;
                }
                send();
              };

              function attachHandleEvents(handle) {
                handle.addEventListener("pointerdown", event => beginDrag(event, handle));
                handle.addEventListener("pointermove", event => moveDrag(event, handle));
                handle.addEventListener("pointerup", event => endDrag(event, handle));
                handle.addEventListener("pointercancel", event => endDrag(event, handle));
              }

              // Hover preview line + insert on strip click, mirroring the graph editor's insert area.
              handleRow.addEventListener("pointermove", event => {
                if (readOnly || dragPointer !== null || event.target !== handleRow) {
                  insertLine.style.display = "none";
                  return;
                }
                insertLine.style.display = "block";
                insertLine.style.left = `${(positionAt(event) * 100).toFixed(2)}%`;
              });
              handleRow.addEventListener("pointerleave", () => { insertLine.style.display = "none"; });
              handleRow.addEventListener("pointerdown", event => {
                if (event.target !== handleRow) return;
                addStopAt(event);
              });

              const removeSelected = () => {
                if (readOnly || !selected || gradient.steps.length <= 1) return;
                gradient.steps = gradient.steps.filter(step => step !== selected);
                selected = null;
                paint();
                send();
              };

              const reverseSteps = () => {
                if (readOnly) return;
                for (const step of gradient.steps) step.p = 1 - step.p;
                paint();
                send();
              };

              const distributeSteps = () => {
                if (readOnly || gradient.steps.length < 2) return;
                const steps = sortedSteps();
                // Hold renders n equal bands (the last step owns [n-1)/n, 1]), so its spread
                // divides by the count, not the count-minus-one - matching the graph editor.
                const hold = gradient.interpolation === "Hold";
                steps.forEach((step, index) => { step.p = hold ? index / steps.length : index / (steps.length - 1); });
                paint();
                send();
              };

              colorInput.addEventListener("input", () => {
                if (!selected || readOnly) return;
                const hex = colorInput.value;
                selected.c = [
                  parseInt(hex.slice(1, 3), 16) / 255,
                  parseInt(hex.slice(3, 5), 16) / 255,
                  parseInt(hex.slice(5, 7), 16) / 255,
                  selected.c[3] === undefined ? 1 : selected.c[3],
                ];
                paint();
                send();
              });

              alphaInput.addEventListener("input", () => {
                if (!selected || readOnly) return;
                const a = clamp01(Number(alphaInput.value));
                if (Number.isFinite(a)) selected.c[3] = a;
                paint();
                send();
              });

              positionInput.addEventListener("change", () => {
                if (!selected || readOnly) return;
                const p = clamp01(Number(positionInput.value));
                if (Number.isFinite(p)) selected.p = p;
                paint();
                send();
              });

              interpSelect.addEventListener("change", () => {
                if (readOnly) return;
                gradient.interpolation = interpSelect.value;
                paint();
                send();
              });

              reverseButton.addEventListener("click", reverseSteps);
              distributeButton.addEventListener("click", distributeSteps);
              removeButton.addEventListener("click", removeSelected);

              let lastPushed = "";
              paint();
              register(() => {
                if (dragPointer !== null) return;
                // Live state is the truth; the late-layout annotation is only a fallback for the
                // window before the editor's first push. Preferring the annotation would pin the
                // widget to the 600ms snapshot for the page's lifetime.
                const pushedRaw = (typeof state[key] === "string" ? state[key] : null) ?? pendingGradients.get(control.Id);
                if (!pushedRaw) return;
                const serialized = pushedRaw.trim();
                if (serialized === lastPushed) return;
                lastPushed = serialized;
                const pushed = parse(serialized);
                if (!pushed) return;
                gradient = pushed;
                selected = null;
                paint();
              });

              return wrap;
            }

            function renderControl(control, register) {
              const card = document.createElement("section");
              card.className = "control";
              card.dataset.controlId = control.Id;
              card.dataset.controlType = control.Type;
              card.title = control.Tooltip || "";
              if (control.Bounds) {
                // Free placement: the designer's normalized position wins over the responsive grid.
                card.style.position = "absolute";
                card.style.left = `${control.Bounds.X * 100}%`;
                card.style.top = `${control.Bounds.Y * 100}%`;
                card.style.width = `${control.Bounds.Width * 100}%`;
                card.style.height = `${control.Bounds.Height * 100}%`;
              } else {
                card.style.gridColumn = `${control.X + 1} / span ${control.Width}`;
                card.style.gridRow = `${control.Y + 1} / span ${control.Height}`;
              }
              const binding = control.Binding;
              const isTall = control.Bounds
                ? control.Bounds.Height > control.Bounds.Width
                : control.Height > control.Width;

              if (control.Type === "Label") {
                card.classList.add("label-card");
                const text = document.createElement("div");
                text.className = "label-text";
                text.textContent = control.Label;
                addBody(card).append(text);
                return card;
              }

              if (control.Type === "Header" || control.Type === "Separator") {
                // Layout-only widgets: headings group the cards below them, rules divide sections.
                card.classList.add(control.Type === "Header" ? "header-card" : "separator-card");
                const rule = document.createElement("div");
                rule.className = control.Type === "Header" ? "header-text" : "separator-rule";
                if (control.Type === "Header") rule.textContent = control.Label;
                const row = addBody(card);
                row.append(rule);
                if (control.Type === "Header") {
                  const chevron = document.createElement("button");
                  chevron.className = "collapse-btn";
                  chevron.type = "button";
                  chevron.textContent = control.Collapsed ? "▸" : "▾";
                  chevron.setAttribute("aria-label", control.Collapsed ? "Expand" : "Collapse");
                  chevron.addEventListener("click", async () => {
                    try {
                      const result = await (await api("/api/collapse", {
                        method: "POST",
                        body: JSON.stringify({ controlId: control.Id, collapsed: !control.Collapsed }),
                      })).json();
                      control.Collapsed = result.collapsed;
                      render();
                    } catch (error) { showToast(error.message || "Collapse failed"); }
                  });
                  row.append(chevron);
                }
                return card;
              }

              if (control.Type === "XYPad") {
                addHead(card, control, false);
                const body = addBody(card);
                if (!control.XBinding || !control.YBinding) {
                  addHint(card, "Bind both X and Y axes in the editor");
                  return card;
                }
                const xBinding = control.XBinding;
                const yBinding = control.YBinding;
                const pad = document.createElement("div");
                pad.className = "xy-pad";
                pad.tabIndex = 0;
                pad.setAttribute("role", "application");
                pad.setAttribute("aria-label", `${control.Label} XY control`);
                pad.innerHTML = '<div class="xy-guide h"></div><div class="xy-guide v"></div><div class="xy-crosshair"></div>';
                const guideH = pad.querySelector(".xy-guide.h");
                const guideV = pad.querySelector(".xy-guide.v");
                const crosshair = pad.querySelector(".xy-crosshair");
                const footer = document.createElement("div");
                footer.className = "xy-readout";
                const xText = document.createElement("span");
                const yText = document.createElement("span");
                const xCaption = document.createElement("b");
                xCaption.textContent = "X";
                const yCaption = document.createElement("b");
                yCaption.textContent = "Y";
                const xValue = document.createElement("span");
                const yValue = document.createElement("span");
                xText.append(xCaption, document.createTextNode(" "), xValue);
                yText.append(yCaption, document.createTextNode(" "), yValue);
                footer.append(xText, yText);
                let px = 0;
                let py = 0;
                const paint = () => {
                  crosshair.style.left = `${px * 100}%`;
                  crosshair.style.top = `${(1 - py) * 100}%`;
                  guideH.style.top = `${(1 - py) * 100}%`;
                  guideV.style.left = `${px * 100}%`;
                  xValue.textContent = format(denormalize(xBinding, px), xBinding);
                  yValue.textContent = format(denormalize(yBinding, py), yBinding);
                };
                const send = () => queuePoint(control, denormalize(xBinding, px), denormalize(yBinding, py));
                let finePointer = null;
                let fineBaseX = 0;
                let fineBaseY = 0;
                let fineX = 0;
                let fineY = 0;
                const fromPointer = event => {
                  const rect = pad.getBoundingClientRect();
                  px = clamp01((event.clientX - rect.left) / rect.width);
                  py = 1 - clamp01((event.clientY - rect.top) / rect.height);
                  paint();
                  send();
                };
                pad.addEventListener("pointerdown", event => {
                  event.preventDefault();
                  // Multitouch: a second finger on an already-dragging pad is a fine adjust.
                  if (dragging.has(control.Id)) {
                    if (finePointer !== null) return;
                    finePointer = event.pointerId;
                    fineBaseX = px;
                    fineBaseY = py;
                    fineX = event.clientX;
                    fineY = event.clientY;
                    try { pad.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                    return;
                  }
                  try { pad.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                  dragging.add(control.Id);
                  fromPointer(event);
                });
                pad.addEventListener("pointermove", event => {
                  if (event.pointerId === finePointer) {
                    const rect = pad.getBoundingClientRect();
                    px = clamp01(fineBaseX + (event.clientX - fineX) / rect.width * 0.15);
                    py = clamp01(fineBaseY - (event.clientY - fineY) / rect.height * 0.15);
                    paint();
                    send();
                    return;
                  }
                  if (pad.hasPointerCapture(event.pointerId)) fromPointer(event);
                });
                const release = event => {
                  if (event.pointerId === finePointer) {
                    finePointer = null;
                    return;
                  }
                  if (!pad.hasPointerCapture(event.pointerId)) return;
                  pad.releasePointerCapture(event.pointerId);
                  dragging.delete(control.Id);
                  applyState();
                };
                pad.addEventListener("pointerup", release);
                pad.addEventListener("pointercancel", release);
                pad.addEventListener("keydown", event => {
                  const step = 0.02;
                  if (event.key === "ArrowLeft") px = clamp01(px - step);
                  else if (event.key === "ArrowRight") px = clamp01(px + step);
                  else if (event.key === "ArrowUp") py = clamp01(py + step);
                  else if (event.key === "ArrowDown") py = clamp01(py - step);
                  else return;
                  event.preventDefault();
                  paint();
                  send();
                });
                body.append(pad, footer);
                paint();
                register(() => {
                  if (dragging.has(control.Id)) return;
                  px = normalize(xBinding, state[`${control.Id}:x`] ?? xBinding.Minimum);
                  py = normalize(yBinding, state[`${control.Id}:y`] ?? yBinding.Minimum);
                  paint();
                });
                return card;
              }

              if (control.Type === "PolarPad") {
                addHead(card, control, false);
                const body = addBody(card);
                if (!control.XBinding || !control.YBinding) {
                  addHint(card, "Bind radius (X) and angle (Y) in the editor");
                  return card;
                }
                const xBinding = control.XBinding;
                const yBinding = control.YBinding;
                const pad = document.createElement("div");
                pad.className = "xy-pad polar";
                pad.tabIndex = 0;
                pad.setAttribute("role", "application");
                pad.setAttribute("aria-label", `${control.Label} polar control`);
                pad.innerHTML = '<div class="polar-ring"></div><div class="polar-handle"></div>';
                const handle = pad.querySelector(".polar-handle");
                const footer = document.createElement("div");
                footer.className = "xy-readout";
                const rValue = document.createElement("span");
                const aValue = document.createElement("span");
                footer.append(rValue, aValue);
                let pr = 0.5;
                let pa = 0;
                const paint = () => {
                  const rect = pad.getBoundingClientRect();
                  const rad = Math.max(1, Math.min(rect.width, rect.height) / 2 - 6);
                  const angle = pa * 2 * Math.PI - Math.PI / 2;
                  handle.style.left = `${rect.width / 2 + Math.cos(angle) * pr * rad}px`;
                  handle.style.top = `${rect.height / 2 + Math.sin(angle) * pr * rad}px`;
                  rValue.textContent = `R ${format(denormalize(xBinding, pr), xBinding)}`;
                  aValue.textContent = `A ${format(denormalize(yBinding, pa), yBinding)}`;
                };
                const send = () => queuePoint(control, denormalize(xBinding, pr), denormalize(yBinding, pa));
                let finePointer = null;
                let fineBaseR = 0;
                let fineBaseA = 0;
                let fineX = 0;
                let fineY = 0;
                const fromPointer = event => {
                  const rect = pad.getBoundingClientRect();
                  const dx = event.clientX - (rect.left + rect.width / 2);
                  const dy = event.clientY - (rect.top + rect.height / 2);
                  const rad = Math.max(1, Math.min(rect.width, rect.height) / 2 - 6);
                  pr = clamp01(Math.hypot(dx, dy) / rad);
                  pa = ((Math.atan2(dy, dx) + Math.PI / 2) / (2 * Math.PI) + 1) % 1;
                  paint();
                  send();
                };
                pad.addEventListener("pointerdown", event => {
                  event.preventDefault();
                  // Multitouch: a second finger on an already-dragging pad is a fine adjust.
                  if (dragging.has(control.Id)) {
                    if (finePointer !== null) return;
                    finePointer = event.pointerId;
                    fineBaseR = pr;
                    fineBaseA = pa;
                    fineX = event.clientX;
                    fineY = event.clientY;
                    try { pad.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                    return;
                  }
                  try { pad.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                  dragging.add(control.Id);
                  fromPointer(event);
                });
                pad.addEventListener("pointermove", event => {
                  if (event.pointerId === finePointer) {
                    const rect = pad.getBoundingClientRect();
                    const cx = rect.left + rect.width / 2;
                    const cy = rect.top + rect.height / 2;
                    const rad = Math.max(1, Math.min(rect.width, rect.height) / 2 - 6);
                    const fdx = fineX - cx;
                    const fdy = fineY - cy;
                    const dx = event.clientX - cx;
                    const dy = event.clientY - cy;
                    pr = clamp01(fineBaseR + (Math.hypot(dx, dy) - Math.hypot(fdx, fdy)) / rad * 0.15);
                    let angleDelta = Math.atan2(dy, dx) - Math.atan2(fdy, fdx);
                    while (angleDelta > Math.PI) angleDelta -= 2 * Math.PI;
                    while (angleDelta < -Math.PI) angleDelta += 2 * Math.PI;
                    pa = ((fineBaseA + angleDelta * 0.15 / (2 * Math.PI)) % 1 + 1) % 1;
                    paint();
                    send();
                    return;
                  }
                  if (pad.hasPointerCapture(event.pointerId)) fromPointer(event);
                });
                const release = event => {
                  if (event.pointerId === finePointer) {
                    finePointer = null;
                    return;
                  }
                  if (!pad.hasPointerCapture(event.pointerId)) return;
                  pad.releasePointerCapture(event.pointerId);
                  dragging.delete(control.Id);
                  applyState();
                };
                pad.addEventListener("pointerup", release);
                pad.addEventListener("pointercancel", release);
                pad.addEventListener("keydown", event => {
                  const step = 0.04;
                  if (event.key === "ArrowLeft") pa = (pa - step + 1) % 1;
                  else if (event.key === "ArrowRight") pa = (pa + step) % 1;
                  else if (event.key === "ArrowUp") pr = clamp01(pr + step);
                  else if (event.key === "ArrowDown") pr = clamp01(pr - step);
                  else return;
                  event.preventDefault();
                  paint();
                  send();
                });
                body.append(pad, footer);
                paint();
                register(() => {
                  if (dragging.has(control.Id)) return;
                  pr = normalize(xBinding, state[`${control.Id}:x`] ?? xBinding.Minimum);
                  pa = normalize(yBinding, state[`${control.Id}:y`] ?? yBinding.Minimum);
                  paint();
                });
                return card;
              }

              if (control.Type === "NavigationLink") {
                addHead(card, control, false);
                const body = addBody(card);
                const link = (control.Link || "").trim();
                const button = document.createElement("button");
                button.type = "button";
                button.className = "nav-link";
                button.textContent = link || control.Label || "Go";
                button.title = link ? link : "Set a page name or http(s) URL in the widget settings";
                button.addEventListener("click", () => navigateLink(control));
                body.append(button);
                return card;
              }

              if (control.Type === "Group") {
                addHead(card, control, false);
                const body = addBody(card);
                const panel = document.createElement("div");
                panel.className = "group-panel";
                panel.textContent = control.Label || "";
                body.append(panel);
                return card;
              }

              if (control.Type === "FilePicker") {
                addHead(card, control, false);
                const body = addBody(card);
                if (!binding) {
                  addHint(card, "Bind a string path parameter in the TiXL editor");
                  return card;
                }
                const picker = document.createElement("div");
                picker.className = "file-picker";
                const pathText = document.createElement("div");
                pathText.className = "file-path";
                pathText.textContent = "Set a path below or in the editor";
                const row = document.createElement("div");
                row.className = "file-row";
                const input = document.createElement("input");
                input.type = "text";
                input.placeholder = "Type a path...";
                input.setAttribute("aria-label", `${control.Label} path`);
                const setButton = document.createElement("button");
                setButton.type = "button";
                setButton.className = "file-set";
                setButton.textContent = "Set";
                if (binding.Mode === "ReadOnly") {
                  input.disabled = true;
                  setButton.disabled = true;
                } else {
                  const submit = () => {
                    const text = input.value.trim();
                    if (!text) return;
                    pending.set(`${control.Id}:text`, { controlId: control.Id, text });
                    if (!flushTimer) flushTimer = setTimeout(flushValues, 30);
                    pathText.textContent = text;
                    input.value = "";
                  };
                  setButton.addEventListener("click", submit);
                  input.addEventListener("keydown", event => {
                    if (event.key === "Enter") { event.preventDefault(); submit(); }
                  });
                }
                row.append(input, setButton);
                picker.append(pathText, row);
                body.append(picker);
                return card;
              }

              if (control.Type === "VideoTexture" || control.Type === "Viewer") {
                addHead(card, control, false);
                const body = addBody(card);
                if (!binding) {
                  addHint(card, control.Type === "Viewer"
                                    ? "Bind an operator output in the TiXL editor"
                                    : "Bind a texture input in the TiXL editor");
                  return card;
                }
                const image = document.createElement("img");
                image.className = "video-tex";
                image.alt = control.Label;
                // Image tags cannot send headers: pass the token as a query parameter.
                const tokenQuery = token ? `?token=${encodeURIComponent(token)}` : "";
                image.src = `/api/texture/${control.Id}.mjpg${tokenQuery}`;
                image.addEventListener("error", () => {
                  if (image.isConnected) {
                    const hint = document.createElement("span");
                    hint.className = "hint";
                    hint.textContent = "Waiting for frames in the TiXL editor";
                    image.replaceWith(hint);
                  }
                });
                body.append(image);
                return card;
              }

              if (control.Type === "Pads" || control.Type === "MultiSlider") {
                addHead(card, control, false);
                const body = addBody(card);
                const channels = control.Channels || [];
                if (!channels.length) {
                  addHint(card, "Add channels in the TiXL editor");
                  return card;
                }
                if (control.Type === "Pads") {
                  const grid = document.createElement("div");
                  grid.className = "pads";
                  grid.style.gridTemplateColumns = `repeat(${Math.max(1, control.Columns || 4)}, minmax(0, 1fr))`;
                  channels.forEach((channel, index) => {
                    const channelBinding = channel.Binding;
                    if (!channelBinding) return;
                    const button = document.createElement("button");
                    button.type = "button";
                    button.className = "pad";
                    const indexBadge = document.createElement("span");
                    indexBadge.className = "index";
                    indexBadge.textContent = String(index + 1).padStart(2, "0");
                    const text = document.createElement("span");
                    text.textContent = channel.Label || String(index + 1);
                    button.append(indexBadge, text);
                    button.setAttribute("aria-label", `${control.Label}: ${channel.Label || index + 1}`);
                    const paint = value => {
                      const active = isOn(channelBinding, value);
                      button.classList.toggle("active", active);
                      button.setAttribute("aria-pressed", String(active));
                    };
                    if (channelBinding.Mode === "Momentary" || channelBinding.Mode === "Trigger") {
                      button.addEventListener("pointerdown", event => {
                        event.preventDefault();
                        button.classList.add("active");
                        queueChannel(control, index, channelBinding.Maximum);
                      });
                      const release = () => {
                        button.classList.remove("active");
                        queueChannel(control, index, channelBinding.Minimum);
                      };
                      button.addEventListener("pointerup", release);
                      button.addEventListener("pointercancel", release);
                      button.addEventListener("pointerleave", release);
                    } else if (channelBinding.Mode === "Toggle") {
                      button.addEventListener("click", () => {
                        const active = button.classList.contains("active");
                        queueChannel(control, index, active ? channelBinding.Minimum : channelBinding.Maximum);
                      });
                    } else {
                      button.disabled = true;
                    }
                    paint(state[`${control.Id}:c${index}`] ?? channelBinding.Minimum);
                    register(() => paint(state[`${control.Id}:c${index}`] ?? channelBinding.Minimum));
                    grid.append(button);
                  });
                  body.append(grid);
                  return card;
                }
                const list = document.createElement("div");
                list.className = "multi-slider";
                channels.forEach((channel, index) => {
                  const channelBinding = channel.Binding;
                  if (!channelBinding) return;
                  const row = document.createElement("div");
                  row.className = "multi-row";
                  const name = document.createElement("span");
                  name.className = "label";
                  name.textContent = channel.Label || `Channel ${index + 1}`;
                  const value = document.createElement("span");
                  value.className = "readout";
                  const dragKey = `${control.Id}:c${index}`;
                  const fader = createFader(control, channelBinding, {
                    slim: true,
                    dragKey,
                    ariaLabel: `${control.Label}: ${channel.Label || index + 1}`,
                    send: next => queueChannel(control, index, next),
                    onPaint: next => { value.textContent = format(next, channelBinding); }
                  });
                  row.append(name, fader.el, value);
                  list.append(row);
                  const update = () => fader.update(state[dragKey] ?? channelBinding.Minimum);
                  update();
                  register(update);
                });
                body.append(list);
                return card;
              }

              if (control.Type === "RangeSlider" || control.Type === "VectorInput" || control.Type === "ColorPicker") {
                addHead(card, control, false);
                const body = addBody(card);
                const channels = control.Channels || [];
                if (!channels.length || channels.some(channel => !channel.Binding)) {
                  addHint(card, "Bind every slot in the TiXL editor");
                  return card;
                }
                const dragKeyFor = index => `${control.Id}:c${index}`;
                if (control.Type === "RangeSlider") {
                  const slider = document.createElement("div");
                  slider.className = "range-slider";
                  const fill = document.createElement("span");
                  fill.className = "range-fill";
                  slider.append(fill);
                  const thumbs = channels.map((channel, index) => {
                    const thumb = document.createElement("div");
                    thumb.className = "range-thumb";
                    thumb.tabIndex = 0;
                    thumb.setAttribute("role", "slider");
                    thumb.setAttribute("aria-label", `${control.Label}: ${channel.Label || index + 1}`);
                    thumb.setAttribute("aria-valuemin", channel.Binding.Minimum);
                    thumb.setAttribute("aria-valuemax", channel.Binding.Maximum);
                    slider.append(thumb);
                    return thumb;
                  });
                  const readOnly = channels.some(channel => channel.Binding.Mode === "ReadOnly");
                  if (readOnly) {
                    slider.classList.add("readonly");
                    thumbs.forEach(thumb => { thumb.tabIndex = -1; thumb.setAttribute("aria-disabled", "true"); });
                  }
                  const positions = () => channels.map((channel, index) =>
                    normalize(channel.Binding, state[dragKeyFor(index)] ?? channel.Binding.Minimum));
                  const paint = () => {
                    const [lo, hi] = positions();
                    thumbs.forEach((thumb, index) => {
                      const channelBinding = channels[index].Binding;
                      const value = state[dragKeyFor(index)] ?? channelBinding.Minimum;
                      thumb.style.left = `calc(${(index === 0 ? lo : hi) * 100}% - 8px)`;
                      thumb.setAttribute("aria-valuenow", value);
                    });
                    fill.style.left = `${lo * 100}%`;
                    fill.style.width = `${Math.max(0, hi - lo) * 100}%`;
                  };
                  const moveTo = (index, p) => {
                    // Slots drive independent bindings, so thumbs may cross freely; a non-crossing
                    // clamp would trap a thumb whenever both slots start at their minimums.
                    queueChannel(control, index, denormalize(channels[index].Binding, clamp01(p)));
                  };
                  if (!readOnly) {
                    let activeThumb = -1;
                    slider.addEventListener("pointerdown", event => {
                      // Multitouch: a second finger on an active range slider is ignored.
                      if (activeThumb >= 0) return;
                      const rect = slider.getBoundingClientRect();
                      const p = clamp01((event.clientX - rect.left) / rect.width);
                      const [lo, hi] = positions();
                      activeThumb = Math.abs(p - lo) <= Math.abs(p - hi) ? 0 : 1;
                      dragging.add(dragKeyFor(0));
                      dragging.add(dragKeyFor(1));
                      try { slider.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                      moveTo(activeThumb, p);
                    });
                    slider.addEventListener("pointermove", event => {
                      if (activeThumb < 0) return;
                      const rect = slider.getBoundingClientRect();
                      moveTo(activeThumb, clamp01((event.clientX - rect.left) / rect.width));
                    });
                    const release = () => {
                      if (activeThumb < 0) return;
                      activeThumb = -1;
                      dragging.delete(dragKeyFor(0));
                      dragging.delete(dragKeyFor(1));
                      applyState();
                    };
                    slider.addEventListener("pointerup", release);
                    slider.addEventListener("pointercancel", release);
                    channels.forEach((channel, index) => {
                      attachKeyboard(thumbs[index], channel.Binding,
                        () => normalize(channel.Binding, state[dragKeyFor(index)] ?? channel.Binding.Minimum),
                        p => moveTo(index, p));
                    });
                  }
                  paint();
                  register(() => {
                    if (dragging.has(dragKeyFor(0)) || dragging.has(dragKeyFor(1))) return;
                    paint();
                  });
                  body.append(slider);
                  return card;
                }
                if (control.Type === "ColorPicker") {
                  const swatch = document.createElement("div");
                  swatch.className = "color-swatch";
                  const paintSwatch = () => {
                    const component = index => denormalize(channels[index].Binding, state[dragKeyFor(index)] ?? channels[index].Binding.Minimum);
                    const byte = value => Math.round(clamp01(value) * 255);
                    swatch.style.background = `rgb(${byte(component(0))} ${byte(component(1))} ${byte(component(2))} / ${(clamp01(component(3)) * 100).toFixed(1)}%)`;
                  };
                  paintSwatch();
                  register(paintSwatch);
                  body.append(swatch);
                }
                const list = document.createElement("div");
                list.className = "multi-slider";
                channels.forEach((channel, index) => {
                  const channelBinding = channel.Binding;
                  const row = document.createElement("div");
                  row.className = "multi-row";
                  const name = document.createElement("span");
                  name.className = "label";
                  name.textContent = channel.Label || `Slot ${index + 1}`;
                  const value = document.createElement("span");
                  value.className = "readout";
                  const dragKey = dragKeyFor(index);
                  const fader = createFader(control, channelBinding, {
                    slim: true,
                    dragKey,
                    ariaLabel: `${control.Label}: ${channel.Label || index + 1}`,
                    send: next => queueChannel(control, index, next),
                    onPaint: next => { value.textContent = format(next, channelBinding); }
                  });
                  row.append(name, fader.el, value);
                  list.append(row);
                  const update = () => fader.update(state[dragKey] ?? channelBinding.Minimum);
                  update();
                  register(update);
                });
                body.append(list);
                return card;
              }

              if (control.Type === "StepSequencer") {
                addHead(card, control, false);
                const body = addBody(card);
                const steps = control.Channels || [];
                if (!steps.length) {
                  addHint(card, "Add steps in the TiXL editor");
                  return card;
                }
                const readOnly = steps.some(channel => channel.Binding && channel.Binding.Mode === "ReadOnly");
                const grid = document.createElement("div");
                grid.className = "step-seq" + (readOnly ? " readonly" : "");
                grid.style.gridTemplateColumns = `repeat(${steps.length}, minmax(0, 1fr))`;
                const cells = steps.map((channel, index) => {
                  const cell = document.createElement("div");
                  cell.className = "step-cell";
                  if (control.StepsPerBeat > 1 && (index + 1) % control.StepsPerBeat === 0 && index + 1 < steps.length)
                    cell.classList.add("beat-end");
                  cell.title = channel.Label || `Step ${index + 1}`;
                  const fill = document.createElement("div");
                  fill.className = "step-fill";
                  const badge = document.createElement("span");
                  badge.className = "step-index";
                  badge.textContent = String(index + 1);
                  cell.append(fill, badge);
                  grid.append(cell);
                  return { cell, fill, binding: channel.Binding, index };
                });
                const paintCell = entry => {
                  if (!entry.binding) return;
                  const value = state[`${control.Id}:c${entry.index}`] ?? entry.binding.Minimum;
                  entry.fill.style.height = `${(normalize(entry.binding, value) * 100).toFixed(2)}%`;
                };
                const paintAll = () => cells.forEach(paintCell);
                if (!readOnly) {
                  let scrubbing = false;
                  const paintStep = event => {
                    const rect = grid.getBoundingClientRect();
                    const index = Math.min(cells.length - 1,
                                           Math.max(0, Math.floor((event.clientX - rect.left) / rect.width * cells.length)));
                    const entry = cells[index];
                    if (!entry.binding) return;
                    const p = clamp01(1 - (event.clientY - rect.top) / rect.height);
                    queueChannel(control, index, denormalize(entry.binding, p));
                  };
                  grid.addEventListener("pointerdown", event => {
                    event.preventDefault();
                    // Multitouch: a second finger while scrubbing the sequencer is ignored.
                    if (scrubbing) return;
                    try { grid.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                    scrubbing = true;
                    cells.forEach(entry => dragging.add(`${control.Id}:c${entry.index}`));
                    paintStep(event);
                  });
                  grid.addEventListener("pointermove", event => {
                    if (scrubbing && grid.hasPointerCapture(event.pointerId)) paintStep(event);
                  });
                  const release = event => {
                    if (!scrubbing || !grid.hasPointerCapture(event.pointerId)) return;
                    scrubbing = false;
                    cells.forEach(entry => dragging.delete(`${control.Id}:c${entry.index}`));
                    applyState();
                  };
                  grid.addEventListener("pointerup", release);
                  grid.addEventListener("pointercancel", release);
                }
                const paintPlayhead = () => {
                  const raw = control.SyncToTransport ? state[`${control.Id}:ph`] : undefined;
                  const active = raw === undefined ? -1 : Math.min(cells.length - 1, Math.max(0, Math.floor(raw)));
                  cells.forEach((entry, index) => entry.cell.classList.toggle("playhead", index === active));
                };
                paintAll();
                paintPlayhead();
                register(() => {
                  if (cells.some(entry => dragging.has(`${control.Id}:c${entry.index}`))) return;
                  paintAll();
                  paintPlayhead();
                });
                body.append(grid);
                return card;
              }

              if (control.Type === "Gradient") {
                addHead(card, control, false);
                const body = addBody(card);
                if (binding && !(control.Channels || []).length) {
                  // Gradient-parameter widget: the same editable gradient the graph uses.
                  body.append(buildGradientEditor(control, binding, register));
                  return card;
                }
                addHint(card, "Bind a gradient parameter in the TiXL editor");
                return card;
              }

              if (control.Type === "Crossfader") {
                const readout = addHead(card, control, true);
                const body = addBody(card);
                const value = () => state[control.Id] ?? binding.Minimum;
                const wrap = document.createElement("div");
                wrap.className = "crossfader";
                const startLabel = document.createElement("span");
                startLabel.className = "crossfader-end";
                startLabel.textContent = "A";
                const endLabel = document.createElement("span");
                endLabel.className = "crossfader-end";
                endLabel.textContent = "B";
                const fader = createFader(control, binding, {
                  dragKey: control.Id,
                  ariaLabel: control.Label,
                  send: next => queueValue(control, next),
                  onPaint: next => { readout.textContent = format(next, binding); }
                });
                wrap.append(startLabel, fader.el, endLabel);
                body.append(wrap);
                fader.update(value());
                register(() => fader.update(value()));
                return card;
              }

              if (control.Type === "EndlessEncoder") {
                const readout = addHead(card, control, true);
                const body = addBody(card);
                if (!binding) {
                  addHint(card, "Bind a parameter in the TiXL editor");
                  return card;
                }
                const readOnly = binding.Mode === "ReadOnly";
                const value = () => state[control.Id] ?? binding.Minimum;
                const span = Math.max(0.00001, binding.Maximum - binding.Minimum);
                const step = binding.Step > 0 ? binding.Step : span / 20;
                const wrap = document.createElement("div");
                wrap.className = "encoder-wrap";
                const dial = document.createElement("div");
                dial.className = "encoder-dial" + (readOnly ? " readonly" : "");
                dial.setAttribute("role", "slider");
                dial.setAttribute("aria-label", `${control.Label}: endless encoder`);
                const pointer = document.createElement("div");
                pointer.className = "pointer";
                dial.append(pointer);
                wrap.append(dial, readout);
                body.append(wrap);
                let lastY = 0;
                let finePointer = null;
                let fineLastY = 0;
                dial.addEventListener("pointerdown", event => {
                  if (readOnly) return;
                  event.preventDefault();
                  // Multitouch: a second finger on an already-dragging encoder is a fine adjust.
                  if (dragging.has(control.Id)) {
                    if (finePointer !== null) return;
                    finePointer = event.pointerId;
                    fineLastY = event.clientY;
                    try { dial.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                    return;
                  }
                  lastY = event.clientY;
                  dragging.add(control.Id);
                  try { dial.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                });
                dial.addEventListener("pointermove", event => {
                  if (readOnly || !dial.hasPointerCapture(event.pointerId)) return;
                  if (event.pointerId === finePointer) {
                    const delta = (fineLastY - event.clientY) / 120 * 0.15;
                    if (Math.abs(delta) < 0.001) return;
                    fineLastY = event.clientY;
                    queueValue(control, Math.max(binding.Minimum, Math.min(binding.Maximum, value() + delta * step)));
                    return;
                  }
                  const delta = (lastY - event.clientY) / 120;
                  if (Math.abs(delta) < 0.001) return;
                  lastY = event.clientY;
                  queueValue(control, Math.max(binding.Minimum, Math.min(binding.Maximum, value() + delta * step)));
                });
                const release = event => {
                  if (event.pointerId === finePointer) {
                    // Re-seed the base drag so it continues smoothly from the fine-adjusted position.
                    lastY = event.clientY;
                    finePointer = null;
                    return;
                  }
                  if (!dial.hasPointerCapture(event.pointerId)) return;
                  dragging.delete(control.Id);
                  applyState();
                };
                dial.addEventListener("pointerup", release);
                dial.addEventListener("pointercancel", release);
                const paint = () => {
                  const p = normalize(binding, value());
                  pointer.style.transform = `rotate(${(-135 + p * 270).toFixed(1)}deg) translate(-50%, 0)`;
                  readout.textContent = format(value(), binding);
                };
                paint();
                register(() => { if (!dragging.has(control.Id)) paint(); });
                return card;
              }

              if (control.Type === "LedMatrix") {
                addHead(card, control, false);
                const body = addBody(card);
                const channels = control.Channels || [];
                const bound = channels.filter(channel => channel.Binding);
                if (!bound.length) {
                  addHint(card, "Bind channels in the TiXL editor");
                  return card;
                }
                const columns = Math.min(channels.length, Math.max(1, control.Columns || 4));
                const grid = document.createElement("div");
                grid.className = "led-matrix";
                grid.style.gridTemplateColumns = `repeat(${columns}, minmax(0, 1fr))`;
                const lamps = channels.map((channel, index) => {
                  const lamp = document.createElement("div");
                  lamp.className = "led-lamp";
                  lamp.title = channel.Label || `Lamp ${index + 1}`;
                  const fill = document.createElement("div");
                  fill.className = "lamp-fill";
                  const badge = document.createElement("span");
                  badge.className = "lamp-index";
                  badge.textContent = String(index + 1);
                  lamp.append(fill, badge);
                  grid.append(lamp);
                  return { fill, binding: channel.Binding, key: `${control.Id}:c${index}` };
                });
                const paint = () => lamps.forEach(lamp => {
                  if (!lamp.binding) return;
                  const value = state[lamp.key] ?? lamp.binding.Minimum;
                  lamp.fill.style.opacity = (0.12 + normalize(lamp.binding, value) * 0.88).toFixed(3);
                });
                paint();
                register(paint);
                body.append(grid);
                return card;
              }

              if (control.Type === "Envelope") {
                addHead(card, control, false);
                const body = addBody(card);
                const channels = control.Channels || [];
                const labels = ["A", "D", "S", "R"];
                const bound = channels.map((channel, index) => ({ channel, index }))
                                      .filter(entry => entry.channel.Binding);
                if (bound.length < 4) {
                  addHint(card, "Bind all four stages (attack, decay, sustain, release) in the TiXL editor");
                  return card;
                }
                const readOnly = bound.some(entry => entry.channel.Binding.Mode === "ReadOnly");
                const editor = document.createElement("div");
                editor.className = "env-editor";
                const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
                svg.setAttribute("preserveAspectRatio", "none");
                const polyline = document.createElementNS("http://www.w3.org/2000/svg", "polyline");
                polyline.setAttribute("fill", "none");
                polyline.setAttribute("stroke", "var(--accent, #009eb8)");
                polyline.setAttribute("stroke-width", "2");
                svg.append(polyline);
                editor.append(svg);
                const keyFor = index => `${control.Id}:c${index}`;
                const stageValue = index => state[keyFor(index)] ?? channels[index].Binding.Minimum;
                const stageP = index => {
                  const stageBinding = channels[index].Binding;
                  return normalize(stageBinding, stageValue(index));
                };
                // Attack/decay/release map the x axis, sustain the y axis (matching the editor).
                const geometry = () => {
                  const w = editor.clientWidth || 1;
                  const h = editor.clientHeight || 1;
                  const attackX = Math.max(0.06, stageP(0) * 0.34) * w;
                  const decayX = attackX + Math.max(0.08, stageP(1) * 0.3) * w;
                  const sustainY = (1 - (0.1 + stageP(2) * 0.85)) * h;
                  const releaseX = Math.max(0.12, 0.25 + stageP(3) * 0.7) * w;
                  const sustainEndX = Math.max(decayX + 4, releaseX - 4);
                  return {
                    w, h,
                    points: [[0, h], [attackX, 0], [decayX, sustainY], [sustainEndX, sustainY], [releaseX, h]],
                    handles: [[attackX, 0], [decayX, sustainY], [sustainEndX, sustainY], [releaseX, h - 2]],
                  };
                };
                const handles = labels.map((label, index) => {
                  const handle = document.createElement("div");
                  handle.className = "env-handle" + (readOnly ? " readonly" : "");
                  handle.setAttribute("role", "slider");
                  handle.setAttribute("aria-label", `${control.Label}: ${labels[index]}`);
                  handle.textContent = "";
                  const tag = document.createElement("span");
                  tag.className = "env-label";
                  tag.textContent = label;
                  editor.append(handle, tag);
                  return { handle, tag };
                });
                const paint = () => {
                  const geo = geometry();
                  polyline.setAttribute("points", geo.points.map(point => `${point[0].toFixed(1)},${point[1].toFixed(1)}`).join(" "));
                  handles.forEach((entry, index) => {
                    const position = geo.handles[index];
                    entry.handle.style.left = `${position[0].toFixed(1)}px`;
                    entry.handle.style.top = `${position[1].toFixed(1)}px`;
                    entry.tag.style.left = `${(position[0] + 10).toFixed(1)}px`;
                    entry.tag.style.top = `${Math.max(2, position[1] - 14).toFixed(1)}px`;
                  });
                };
                if (!readOnly) {
                  let activeStage = -1;
                  const moveTo = (index, event) => {
                    const rect = editor.getBoundingClientRect();
                    const stageBinding = channels[index].Binding;
                    let p;
                    if (index === 2)
                      p = clamp01(1 - (event.clientY - rect.top) / rect.height);
                    else
                      p = clamp01((event.clientX - rect.left) / rect.width);
                    queueChannel(control, index, denormalize(stageBinding, p));
                  };
                  handles.forEach((entry, index) => {
                    entry.handle.addEventListener("pointerdown", event => {
                      event.preventDefault();
                      // Multitouch: a second finger while an envelope handle is active is ignored.
                      if (activeStage >= 0) return;
                      activeStage = index;
                      dragging.add(keyFor(index));
                      try { entry.handle.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                      moveTo(index, event);
                    });
                    entry.handle.addEventListener("pointermove", event => {
                      if (activeStage !== index || !entry.handle.hasPointerCapture(event.pointerId)) return;
                      moveTo(index, event);
                    });
                    const release = event => {
                      if (activeStage !== index || !entry.handle.hasPointerCapture(event.pointerId)) return;
                      activeStage = -1;
                      dragging.delete(keyFor(index));
                      applyState();
                    };
                    entry.handle.addEventListener("pointerup", release);
                    entry.handle.addEventListener("pointercancel", release);
                  });
                }
                paint();
                register(() => {
                  if (handles.some((entry, index) => dragging.has(keyFor(index)))) return;
                  paint();
                });
                body.append(editor);
                return card;
              }

              if (!binding) {
                addHead(card, control, false);
                addHint(card, "Not bound to a parameter");
                return card;
              }

              const currentValue = () => state[control.Id] ?? binding.Minimum;

              if (control.Type === "Selector" && control.Options && control.Options.length) {
                addHead(card, control, false);
                const selector = document.createElement("select");
                selector.setAttribute("aria-label", control.Label);
                for (const option of control.Options) {
                  const item = document.createElement("option");
                  item.value = option.Value;
                  item.textContent = option.Label;
                  selector.append(item);
                }
                const paint = value => {
                  const nearest = control.Options.reduce((best, option) =>
                    Math.abs(option.Value - value) < Math.abs(best.Value - value) ? option : best,
                    control.Options[0]);
                  selector.value = String(nearest.Value);
                };
                selector.addEventListener("change", () => queueValue(control, Number(selector.value)));
                addBody(card).append(selector);
                paint(currentValue());
                register(() => paint(currentValue()));
                return card;
              }

              if (control.Type === "RadioGroup") {
                const options = control.Options || [];
                if (!options.length) {
                  addHead(card, control, false);
                  addHint(card, "Add options in the TiXL editor");
                  return card;
                }
                addHead(card, control, false);
                const group = document.createElement("div");
                group.className = "radio-group";
                group.setAttribute("role", "radiogroup");
                group.setAttribute("aria-label", control.Label);
                const buttons = options.map(option => {
                  const item = document.createElement("button");
                  item.type = "button";
                  item.className = "radio-option";
                  item.setAttribute("role", "radio");
                  item.textContent = option.Label;
                  item.addEventListener("click", () => queueValue(control, option.Value));
                  group.append(item);
                  return { item, value: option.Value };
                });
                const paint = value => {
                  for (const entry of buttons) {
                    const selected = Math.abs(entry.value - value) < 0.0001;
                    entry.item.classList.toggle("selected", selected);
                    entry.item.setAttribute("aria-checked", String(selected));
                  }
                };
                addBody(card).append(group);
                paint(currentValue());
                register(() => paint(currentValue()));
                return card;
              }

              if (control.Type === "Timeline") {
                const readout = addHead(card, control, true);
                const body = addBody(card);
                if (!control.Collapsed) {
                  const widget = createFader(control, binding, {
                    dragKey: control.Id,
                    send: next => queueValue(control, next),
                    onPaint: next => { readout.textContent = formatTime(next); }
                  });
                  body.append(widget.el);
                  widget.update(currentValue());
                  register(() => widget.update(currentValue()));
                }
                const chevron = document.createElement("button");
                chevron.className = "collapse-btn";
                chevron.type = "button";
                chevron.textContent = control.Collapsed ? "▸" : "▾";
                chevron.setAttribute("aria-label", control.Collapsed ? "Expand" : "Collapse");
                chevron.addEventListener("click", async () => {
                  try {
                    const result = await (await api("/api/collapse", {
                      method: "POST",
                      body: JSON.stringify({ controlId: control.Id, collapsed: !control.Collapsed }),
                    })).json();
                    control.Collapsed = result.collapsed;
                    render();
                  } catch (error) { showToast(error.message || "Collapse failed"); }
                });
                body.append(chevron);
                return card;
              }

              if (control.Type === "NumberField") {
                const readout = addHead(card, control, true);
                const field = document.createElement("div");
                field.className = "number-field" + (binding.Mode === "ReadOnly" ? " readonly" : "");
                field.tabIndex = binding.Mode === "ReadOnly" ? -1 : 0;
                field.setAttribute("role", "slider");
                field.setAttribute("aria-label", control.Label);
                const paint = value => {
                  readout.textContent = format(value, binding);
                  field.style.setProperty("--p", normalize(binding, value).toFixed(4));
                  field.setAttribute("aria-valuenow", Number(value).toFixed(3));
                };
                if (binding.Mode !== "ReadOnly") {
                  let startPointer = 0;
                  let startValue = 0;
                  field.addEventListener("pointerdown", event => {
                    event.preventDefault();
                    // Multitouch: a second finger on an already-dragging field is ignored.
                    if (dragging.has(control.Id)) return;
                    try { field.setPointerCapture(event.pointerId); } catch { /* synthetic pointers cannot capture */ }
                    dragging.add(control.Id);
                    startPointer = event.clientX;
                    startValue = currentValue();
                  });
                  field.addEventListener("pointermove", event => {
                    if (!field.hasPointerCapture(event.pointerId)) return;
                    // 160 px of horizontal travel sweeps the binding's full range.
                    const next = startValue + (event.clientX - startPointer) / 160 * rangeOf(binding);
                    paint(next);
                    queueValue(control, next);
                  });
                  const release = event => {
                    if (!field.hasPointerCapture(event.pointerId)) return;
                    field.releasePointerCapture(event.pointerId);
                    dragging.delete(control.Id);
                    applyState();
                  };
                  field.addEventListener("pointerup", release);
                  field.addEventListener("pointercancel", release);
                  attachKeyboard(field, binding,
                                 () => normalize(binding, currentValue()),
                                 p => queueValue(control, denormalize(binding, p)));
                }
                addBody(card).append(field);
                paint(currentValue());
                register(() => {
                  if (dragging.has(control.Id)) return;
                  paint(currentValue());
                });
                return card;
              }

              if (control.Type === "Graph") {
                const readout = addHead(card, control, true);
                const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
                svg.setAttribute("class", "graph");
                svg.setAttribute("viewBox", "0 0 100 40");
                svg.setAttribute("preserveAspectRatio", "none");
                const line = document.createElementNS("http://www.w3.org/2000/svg", "polyline");
                svg.append(line);
                const history = [];
                const paint = value => {
                  readout.textContent = format(value, binding);
                  history.push(normalize(binding, value));
                  if (history.length > 120) history.shift();
                  const points = history.map((p, index) =>
                    `${(index / Math.max(1, history.length - 1) * 100).toFixed(2)},${(38 - p * 36).toFixed(2)}`).join(" ");
                  line.setAttribute("points", points);
                };
                addBody(card).append(svg);
                paint(currentValue());
                register(() => {
                  if (dragging.has(control.Id)) return;
                  paint(currentValue());
                });
                return card;
              }

              if (control.Type === "Fader" || control.Type === "Knob" || control.Type === "Selector") {
                const readout = addHead(card, control, true);
                const body = addBody(card);
                const send = next => queueValue(control, next);
                const widgetOptions = {
                  vertical: control.Type === "Fader" && isTall,
                  dragKey: control.Id,
                  send,
                  onPaint: next => { readout.textContent = format(next, binding); }
                };
                const widget = control.Type === "Knob"
                  ? createKnob(control, binding, widgetOptions)
                  : createFader(control, binding, widgetOptions);
                body.append(widget.el);
                widget.update(currentValue());
                register(() => widget.update(currentValue()));
                return card;
              }

              if (control.Type === "Toggle") {
                addHead(card, control, false);
                const row = document.createElement("div");
                row.className = "switch-row";
                row.setAttribute("role", "switch");
                row.setAttribute("tabindex", "0");
                row.setAttribute("aria-label", control.Label);
                const text = document.createElement("span");
                text.className = "switch-state";
                text.textContent = control.Label;
                const paint = value => {
                  const on = isOn(binding, value);
                  row.setAttribute("aria-checked", String(on));
                  row.classList.toggle("on", on);
                };
                const activate = () => {
                  const on = row.getAttribute("aria-checked") === "true";
                  queueValue(control, on ? binding.Minimum : binding.Maximum);
                };
                row.addEventListener("click", activate);
                row.addEventListener("keydown", event => {
                  if (event.key === "Enter" || event.key === " ")
                  {
                    event.preventDefault();
                    activate();
                  }
                });
                row.append(text);
                addBody(card).append(row);
                paint(currentValue());
                register(() => paint(currentValue()));
                return card;
              }

              if (control.Type === "Button") {
                addHead(card, control, false);
                const button = document.createElement("button");
                button.type = "button";
                button.className = "big-button";
                button.textContent = control.Label;
                if (binding.Mode === "Momentary") {
                  button.addEventListener("pointerdown", event => {
                    event.preventDefault();
                    button.classList.add("pressed");
                    queueValue(control, binding.Maximum);
                  });
                  const release = () => {
                    button.classList.remove("pressed");
                    queueValue(control, binding.Minimum);
                  };
                  button.addEventListener("pointerup", release);
                  button.addEventListener("pointercancel", release);
                  button.addEventListener("pointerleave", release);
                } else if (binding.Mode === "Toggle") {
                  button.addEventListener("click", () => {
                    const on = button.getAttribute("aria-pressed") === "true";
                    button.setAttribute("aria-pressed", String(!on));
                    queueValue(control, on ? binding.Minimum : binding.Maximum);
                  });
                  const paint = value => button.setAttribute("aria-pressed", String(isOn(binding, value)));
                  paint(currentValue());
                  register(() => paint(currentValue()));
                } else if (binding.Mode === "ReadOnly") {
                  button.disabled = true;
                } else {
                  button.addEventListener("click", () => {
                    button.classList.add("pressed");
                    setTimeout(() => button.classList.remove("pressed"), 140);
                    queueValue(control, binding.Maximum);
                  });
                }
                addBody(card).append(button);
                return card;
              }

              if (control.Type === "Meter") {
                const readout = addHead(card, control, true);
                const meter = createMeter(binding, isTall);
                addBody(card).append(meter.el);
                const update = () => {
                  const value = currentValue();
                  meter.update(value);
                  readout.textContent = format(value, binding);
                };
                update();
                register(update);
                return card;
              }

              addHead(card, control, false);
              addHint(card, `Unsupported widget type: ${control.Type}`);
              return card;
            }

            // XY sends both axes in one request, mirroring the scalar queue's batching.
            function queuePoint(control, x, y) {
              pending.set(control.Id, { controlId: control.Id, x, y });
              if (!flushTimer) flushTimer = setTimeout(flushValues, 30);
            }

            // Navigation links open http(s) targets in a new tab and switch pages by name,
            // mirroring the editor's NavigateLink; anything else reports the miss.
            function navigateLink(control) {
              const link = (control.Link || "").trim();
              if (!link) return;
              if (/^https?:\/\//i.test(link)) {
                window.open(link, "_blank", "noopener");
                return;
              }
              const index = layout.Pages.findIndex(page => (page.Name || "").toLowerCase() === link.toLowerCase());
              if (index < 0) {
                showToast(`No page named "${link}"`);
                return;
              }
              activePage = index;
              syncTabs();
              render();
            }

            function applyState() {
              for (const update of updaters) update();
            }

            function render() {
              // Narrow screens re-flow the authored grid into a two-column list (see .compact).
              const compact = matchMedia("(max-width: 640px)").matches;
              surface.classList.toggle("compact", compact);
              if (!layout || !layout.Pages.length) {
                surface.replaceChildren();
                updaters = [];
                emptyEl.hidden = false;
                return;
              }
              const page = layout.Pages[activePage] || layout.Pages[0];
              const signature = activePage + "|" + JSON.stringify(page);
              if (signature !== pageSignature) {
                pageSignature = signature;
                updaters = [];
                dragging.clear();
                surface.replaceChildren();
                const hasFreePlacement = page.Controls.some(control => control.Bounds);
                const allFreePlacement = page.Controls.length > 0 && page.Controls.every(control => control.Bounds);
                const cellScale = Math.min(4, Math.max(0.4, page.CellSize || 1));
                surface.style.setProperty("--col-min", `${(4 * cellScale).toFixed(2)}rem`);
                surface.style.gridTemplateColumns = `repeat(${Math.max(1, page.GridColumns)}, minmax(var(--col-min, 5.5rem), ${(17 * cellScale).toFixed(2)}rem))`;
                surface.style.gridTemplateRows = allFreePlacement ? "none" : `repeat(${page.GridRows}, minmax(${(6 * cellScale).toFixed(2)}rem, auto))`;
                surface.style.minHeight = hasFreePlacement ? "70vh" : "";
                for (const control of page.Controls) {
                  if (control.Visible === false) continue; // Hidden widgets stay editor-only.
                  surface.append(renderControl(control, update => updaters.push(update)));
                  if (control.Locked === true) {
                    const card = surface.lastElementChild;
                    if (card) {
                      card.classList.add("locked");
                      card.title = "Locked in the TiXL editor";
                    }
                  }
                }
                const placed = page.Controls.filter(control => control.Visible !== false);
                emptyEl.hidden = placed.length > 0;
                subtitleEl.textContent = `${page.Name} - ${placed.length} widget${placed.length === 1 ? "" : "s"}`;
              }
              applyState();
            }

            function syncTabs() {
              [...pagesEl.children].forEach((tab, index) => tab.setAttribute("aria-selected", String(index === activePage)));
              [...sidebarPagesEl.children].forEach((link, index) => link.setAttribute("aria-selected", String(index === activePage)));
            }

            function buildPages() {
              pagesEl.replaceChildren();
              sidebarPagesEl.replaceChildren();
              pagesEl.hidden = layout.Pages.length < 2;
              layout.Pages.forEach((page, index) => {
                const name = page.Name || `Page ${index + 1}`;
                const tab = document.createElement("button");
                tab.type = "button";
                tab.className = "page-tab";
                tab.setAttribute("role", "tab");
                tab.textContent = name;
                tab.addEventListener("click", () => {
                  activePage = index;
                  syncTabs();
                  render();
                });
                pagesEl.append(tab);

                const link = document.createElement("button");
                link.type = "button";
                link.className = "sidebar-link";
                link.textContent = name;
                link.addEventListener("click", () => {
                  activePage = index;
                  sidebarEl.classList.remove("open");
                  syncTabs();
                  render();
                });
                sidebarPagesEl.append(link);
              });
              syncTabs();
            }

            let rtcRetrying = false;
            let lastRtcRetry = 0;

            // The realtime channel only negotiates once per page load; when the editor restarts
            // (or the channel drops before it opened), retry quietly instead of staying on polls.
            function maybeRetryRealtime() {
              if (rtcChannel || rtcRetrying || document.hidden) return;
              const now = Date.now();
              if (now - lastRtcRetry < 10000) return;
              lastRtcRetry = now;
              rtcRetrying = true;
              setupRealtime().finally(() => { rtcRetrying = false; });
            }

            async function refreshState() {
              try {
                const response = await api("/api/state");
                state = await response.json();
                setStatus("ok", rtcChannel ? "Live (RTC)" : "Live");
                render();
                maybeRetryRealtime();
              } catch (error) {
                setStatus("bad", "Offline");
                showToast(error.message);
              } finally {
                // The RTC channel pushes every change; the poll only stays as a slow fallback
                // and keep-alive, so a LAN dashboard does not hammer the editor with requests.
                setTimeout(refreshState, document.hidden ? 2000 : rtcChannel ? 2000 : 200);
              }
              }



            let rtcChannel = null;

            async function setupRealtime() {
              if (typeof RTCPeerConnection === "undefined") return;
              try {
                // Poll first: the offer carries the editor's ICE servers, because Chromium answers
                // with mDNS-only candidates when the page has no STUN server to gather from.
                let offerInfo = null;
                for (let attempt = 0; attempt < 24 && !offerInfo; attempt++) {
                  await new Promise(resolve => setTimeout(resolve, 500));
                  const pollResponse = await api("/api/rtc/signal", { method: "POST", body: JSON.stringify({ payload: JSON.stringify({ t: "poll" }) }) });
                  const pollText = await pollResponse.text();
                  if (!pollText || pollText === "{}") continue;
                  const poll = JSON.parse(pollText);
                  if (poll.t === "offer") offerInfo = poll;
                }

                if (!offerInfo) return;
                const pc = new RTCPeerConnection({ iceServers: (offerInfo.iceServers || []).map(url => ({ urls: url })) });
                pc.onconnectionstatechange = () => {
                  try { console.log("rtc connection state: " + pc.connectionState); } catch { /* diagnostics only */ }
                };
                pc.ondatachannel = event => {
                  const channel = event.channel;
                  channel.binaryType = "arraybuffer";
                  channel.onopen = () => {
                    rtcChannel = channel;
                    console.log("rtc channel open");
                    setStatus("ok", "Live (RTC)");
                  };
                  channel.onclose = () => {
                    if (rtcChannel === channel) {
                      rtcChannel = null;
                      setStatus("ok", rtcChannel ? "Live (RTC)" : "Live");
                    }
                  };
                  channel.onmessage = event => {
                    try {
                      const text = typeof event.data === "string" ? event.data : new TextDecoder().decode(new Uint8Array(event.data));
                      state = JSON.parse(text);
                      render();
                    } catch { /* ignore malformed pushes */ }
                  };
                };
                const localCandidates = [];
                pc.onicecandidate = event => {
                  if (event.candidate) localCandidates.push({ candidate: event.candidate.candidate, mid: event.candidate.sdpMid || "" });
                };

                await pc.setRemoteDescription({ type: "offer", sdp: offerInfo.sdp });
                for (const candidate of offerInfo.candidates || []) {
                  try { await pc.addIceCandidate({ candidate: candidate.candidate, sdpMid: candidate.mid }); } catch { /* stale */ }
                }
                const answer = await pc.createAnswer();
                await pc.setLocalDescription(answer);
                await api("/api/rtc/signal", { method: "POST", body: JSON.stringify({ payload: JSON.stringify({ t: "answer", sdp: pc.localDescription.sdp }) }) });
                for (const candidate of localCandidates) {
                  try { await api("/api/rtc/signal", { method: "POST", body: JSON.stringify({ payload: JSON.stringify({ t: "ice", ...candidate }) }) }); } catch { /* polling keeps working */ }
                }
              } catch (error) {
                try { console.log("rtc setup failed: " + (error && error.message)); } catch { /* diagnostics only */ }
              }
            }

            // MIDI learn: press the topbar button, click a widget, then move a MIDI control.
            // The click handler runs in the capture phase so the widget's own pointer
            // handlers never fire while a target is being picked.
            const midiBtn = document.querySelector("#midi-learn-btn");
            let midiLearnActive = false;
            let midiLearnTarget = null;
            let midiAccess = null;

            function highlightLearnTarget() {
              surface.querySelectorAll(".learn-target").forEach(el => el.classList.remove("learn-target"));
              if (!midiLearnTarget) return;
              const card = surface.querySelector(`[data-control-id="${midiLearnTarget}"]`);
              if (card) card.classList.add("learn-target");
            }

            function attachMidiInputs() {
              if (!midiAccess) return;
              midiAccess.inputs.forEach(input => {
                input.onmidimessage = event => handleMidiMessage(event.data);
              });
            }

            function handleMidiMessage(data) {
              if (!midiLearnActive || !midiLearnTarget || !data || data.length < 2) return;
              const status = data[0] & 0xF0;
              const channel = (data[0] & 0x0F) + 1;
              let messageType = null;
              let number = 0;
              if (status === 0xB0) { messageType = "ControlChange"; number = data[1]; }
              else if (status === 0x90) { if (data[2] === 0) return; messageType = "NoteVelocity"; number = data[1]; }
              else if (status === 0x80) { messageType = "NoteVelocity"; number = data[1]; }
              else if (status === 0xE0) { messageType = "PitchBend"; number = 0; }
              else return;

              api("/api/midi-bind", {
                method: "POST",
                body: JSON.stringify({ controlId: midiLearnTarget, messageType, channel, number }),
              })
                .then(response => response.json())
                .then(result => {
                  showToast("Bound " + result.name);
                  midiLearnTarget = null;
                  highlightLearnTarget();
                })
                .catch(error => showToast("MIDI bind failed: " + error.message));
            }

            midiBtn.addEventListener("click", async event => {
              event.stopPropagation();
              if (midiLearnActive) {
                midiLearnActive = false;
                midiLearnTarget = null;
                midiBtn.classList.remove("active");
                highlightLearnTarget();
                showToast("MIDI learn off");
                return;
              }
              try {
                if (midiAccess == null) midiAccess = await navigator.requestMIDIAccess({ sysex: false });
              } catch {
                showToast("Web MIDI is not available in this browser");
                return;
              }
              midiLearnActive = true;
              midiBtn.classList.add("active");
              midiLearnTarget = null;
              highlightLearnTarget();
              showToast("MIDI learn: click a widget, then move a MIDI control");
              attachMidiInputs();
              midiAccess.onstatechange = attachMidiInputs;
            });

            document.addEventListener("click", event => {
              if (!midiLearnActive) return;
              const card = event.target.closest("#surface .control");
              if (!card) return;
              event.preventDefault();
              event.stopPropagation();
              midiLearnTarget = card.dataset.controlId;
              highlightLearnTarget();
            }, true);

            matchMedia("(max-width: 640px)").addEventListener("change", () => render());

            async function start() {
              try {
                layout = await (await api("/api/layout")).json();
                titleEl.textContent = layout.Name;
                document.title = `${layout.Name} - TiXL Control Surface`;
                buildPages();
                await refreshState();
                setupRealtime();
                // The first layout fetch can predate the editor's first gradient push; pick the
                // annotations up once, shortly after load (see pendingGradients).
                setTimeout(async () => {
                  try {
                    const fresh = await (await api("/api/layout")).json();
                    for (const page of fresh.Pages) {
                      for (const control of page.Controls) {
                        if (control.Type === "Gradient" && typeof control.Gradient === "string")
                          pendingGradients.set(control.Id, control.Gradient);
                      }
                    }
                    applyState();
                  } catch { /* keep the current ramps */ }
                }, 600);
              } catch (error) {
                setStatus("bad", "Unavailable");
                subtitleEl.textContent = "Could not reach the editor";
                showToast(error.message);
                setTimeout(refreshState, 2000);
              }
            }
            start();
          </script>
        </body>
        </html>
        """;
}
