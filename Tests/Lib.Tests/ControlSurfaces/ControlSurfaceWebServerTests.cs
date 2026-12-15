using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Rug.Osc;
using T3.Editor.ControlSurfaces;
using T3.Core.Settings.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceWebServerTests
{
    [Fact]
    public void Constructor_RejectsShortTokenForNonLoopbackBind()
    {
        Assert.Throws<ArgumentException>(() =>
            new ControlSurfaceWebServer(CreateLayout(),
                                        new ControlSurfaceWebServerOptions { BindAddress = IPAddress.Any, AccessToken = "abc" },
                                        _ => { }));
    }

    [Fact]
    public void Constructor_AllowsTokenlessOpenDashboardOnNonLoopbackBind()
    {
        // A null token is the explicit "no token" mode; it must not throw.
        var server = new ControlSurfaceWebServer(CreateLayout(),
                                                 new ControlSurfaceWebServerOptions { BindAddress = IPAddress.Any },
                                                 _ => { });
        Assert.NotNull(server);
    }

    [Fact]
    public async Task Server_ServesLayoutAndClampsIncomingValues()
    {
        var layout = CreateLayout();
        ControlSurfaceValueChange? receivedChange = null;
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            change => receivedChange = change);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        await server.StartAsync();

        var page = await client.GetStringAsync("/");
        Assert.Contains("TiXL Control Surface", page);

        var servedLayout = await client.GetStringAsync("/api/layout");
        Assert.Contains("\"Type\":\"Fader\"", servedLayout);

        var control = layout.Pages[0].Controls[0];
        var response = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, value = 0.63f });
        response.EnsureSuccessStatusCode();

        Assert.NotNull(receivedChange);
        Assert.Equal(control.Binding!.CompositionChildId, receivedChange.CompositionChildId);
        Assert.Equal(0.75f, receivedChange.Value);

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(0.75f, state[control.Id.ToString()]);
    }

    [Fact]
    public async Task Server_ServesFreePlacementForCanvasPages()
    {
        var layout = CreateLayout();
        layout.Pages[0].Controls[0].Bounds = new ControlSurfaceBounds
                                                {
                                                    X = 0.1f,
                                                    Y = 0.2f,
                                                    Width = 0.3f,
                                                    Height = 0.4f,
                                                };
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            _ => { });
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        var servedLayout = await client.GetStringAsync("/api/layout");
        Assert.Contains("\"Bounds\":{\"X\":0.1,\"Y\":0.2,\"Width\":0.3,\"Height\":0.4}", servedLayout);

        var page = await client.GetStringAsync("/");
        Assert.Contains("control.Bounds", page);
    }

    [Fact]
    public async Task Server_MapsAndPublishesBothXYAxes()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.XYPad;
        control.Binding = null;
        control.XBinding = new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Minimum = -1,
            Maximum = 1,
            Step = 0.5f,
            Mode = ControlSurfaceBindingMode.Continuous,
            Curve = ControlSurfaceResponseCurve.EaseOut,
        };
        control.YBinding = new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Minimum = 0,
            Maximum = 10,
            Step = 2,
            Mode = ControlSurfaceBindingMode.Continuous,
            Curve = ControlSurfaceResponseCurve.EaseIn,
        };

        var received = new List<ControlSurfaceValueChange>();
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            received.Add);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        var response = await client.PostAsJsonAsync("/api/values",
                                                    new { controlId = control.Id, x = 0.72f, y = 7.1f });
        response.EnsureSuccessStatusCode();

        Assert.Collection(received,
                          x =>
                          {
                              Assert.Equal(ControlSurfaceAxis.X, x.Axis);
                              Assert.Equal(control.XBinding.InputId, x.InputId);
                               Assert.Equal(1f, x.Value);
                          },
                          y =>
                          {
                              Assert.Equal(ControlSurfaceAxis.Y, y.Axis);
                              Assert.Equal(control.YBinding.InputId, y.InputId);
                               Assert.Equal(6f, y.Value);
                          });

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(1f, state[$"{control.Id}:x"]);
        Assert.Equal(6f, state[$"{control.Id}:y"]);
    }

    [Theory]
    [InlineData(ControlSurfaceResponseCurve.Linear, 0.5f)]
    [InlineData(ControlSurfaceResponseCurve.EaseIn, 0.25f)]
    [InlineData(ControlSurfaceResponseCurve.EaseOut, 0.75f)]
    [InlineData(ControlSurfaceResponseCurve.SmoothStep, 0.75f)]
    public async Task Server_AppliesBindingCurveBeforeStepQuantization(ControlSurfaceResponseCurve curve,
                                                                        float expected)
    {
        var layout = CreateLayout();
        var binding = layout.Pages[0].Controls[0].Binding!;
        binding.Curve = curve;
        binding.Step = 0.25f;
        ControlSurfaceValueChange? receivedChange = null;
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            change => receivedChange = change);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        var response = await client.PostAsJsonAsync("/api/values",
                                                    new { controlId = layout.Pages[0].Controls[0].Id, value = 0.6f });
        response.EnsureSuccessStatusCode();

        Assert.NotNull(receivedChange);
        Assert.Equal(expected, receivedChange.Value);
    }

    [Fact]
    public async Task Server_MapsSelectorValueToNearestNamedOption()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Selector;
        control.Options =
        [
            new ControlSurfaceSelectorOption { Label = "Low", Value = 0 },
            new ControlSurfaceSelectorOption { Label = "Medium", Value = 0.5f },
            new ControlSurfaceSelectorOption { Label = "High", Value = 1 },
        ];
        ControlSurfaceValueChange? receivedChange = null;
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            change => receivedChange = change);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        var layoutJson = await client.GetStringAsync("/api/layout");
        Assert.Contains("\"Label\":\"Medium\"", layoutJson);
        var page = await client.GetStringAsync("/");
        Assert.Contains("document.createElement(\"select\")", page);

        var response = await client.PostAsJsonAsync("/api/values",
                                                    new { controlId = control.Id, value = 0.62f });
        response.EnsureSuccessStatusCode();

        Assert.NotNull(receivedChange);
        Assert.Equal(0.5f, receivedChange.Value);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Server_SendsOscFeedbackWhenBoundValueChanges()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Binding!.OscOutputAddress = "/tixl/test/fader";
        var httpPort = GetFreePort();
        var oscPort = GetFreeUdpPort();
        using var receiver = new OscReceiver(IPAddress.Loopback, oscPort);
        receiver.Connect();
        ControlSurfaceWebServer? server = null;
        try
        {
            server = new ControlSurfaceWebServer(
                layout,
                new ControlSurfaceWebServerOptions
                {
                    Port = httpPort,
                    OscOutputTarget = new IPEndPoint(IPAddress.Loopback, oscPort),
                },
                // Mirrors the editor: it applies the browser change, then pushes the applied value
                // back so external OSC consumers follow the surface.
                change => server!.SetValue(change.ControlId, change.Axis, change.Value));
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
            await server.StartAsync();

            var response = await client.PostAsJsonAsync("/api/values",
                                                        new { controlId = control.Id, value = 0.6f });
            response.EnsureSuccessStatusCode();

            OscMessage? message = null;
            for (var attempt = 0; attempt < 100 && message is null; attempt++)
            {
                if (receiver.TryReceive(out var packet) && packet is OscMessage received)
                    message = received;
                else
                    await Task.Delay(20);
            }

            Assert.NotNull(message);
            Assert.Equal("/tixl/test/fader", message!.Address);
            var argument = Assert.Single(message);
            Assert.Equal(0.5f, Assert.IsType<float>(argument), 4);
        }
        finally
        {
            if (server != null)
                await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task Server_LeavesTheOscDestinationPortFreeForALocalListener()
    {
        var layout = CreateLayout();
        var httpPort = GetFreePort();
        var oscPort = GetFreeUdpPort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions
            {
                Port = httpPort,
                OscOutputTarget = new IPEndPoint(IPAddress.Loopback, oscPort),
            },
            _ => { });
        await server.StartAsync();

        // Feedback must originate from an ephemeral local port. When the sender binds the destination
        // port instead, a local listener cannot bind it: Linux rejects this with EADDRINUSE.
        using var receiver = new OscReceiver(IPAddress.Loopback, oscPort);
        receiver.Connect();
        Assert.Equal(oscPort, ((IPEndPoint)receiver.LocalEndPoint!).Port);
    }

    [Fact]
    public async Task Server_MapsEachChannelToItsOwnBinding()
    {
        var layout = CreateLayout();
        var control = ConfigureComposite(layout,
                                         ControlSurfaceControlType.MultiSlider,
                                         CreateBinding(0, 1, step: 0.25f),
                                         CreateBinding(0, 100, step: 10));
        var received = new List<ControlSurfaceValueChange>();
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            received.Add);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        var secondResponse = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, channel = 1, value = 54f });
        secondResponse.EnsureSuccessStatusCode();
        var firstResponse = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, channel = 0, value = 0.6f });
        firstResponse.EnsureSuccessStatusCode();

        Assert.Collection(received,
                          second =>
                          {
                              Assert.Equal(1, second.Channel);
                              Assert.Equal(control.Channels[1].Binding.InputId, second.InputId);
                              Assert.Equal(50f, second.Value, 4);
                          },
                          first =>
                          {
                              Assert.Equal(0, first.Channel);
                              Assert.Equal(control.Channels[0].Binding.InputId, first.InputId);
                              Assert.Equal(0.5f, first.Value, 4);
                          });

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(0.5f, state[$"{control.Id}:c0"]);
        Assert.Equal(50f, state[$"{control.Id}:c1"]);
    }

    [Fact]
    public async Task Server_RoutesSlotWidgetChannelsThroughTheirOwnBindings()
    {
        var layout = CreateLayout();
        var control = ConfigureComposite(layout,
                                         ControlSurfaceControlType.RangeSlider,
                                         CreateBinding(0, 1),
                                         CreateBinding(0, 1));
        control.Channels[0].Label = "Min";
        control.Channels[1].Label = "Max";
        var received = new List<ControlSurfaceValueChange>();
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            received.Add);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        var response = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, channel = 1, value = 0.75f });
        response.EnsureSuccessStatusCode();

        var change = Assert.Single(received);
        Assert.Equal(1, change.Channel);
        Assert.Equal(control.Channels[1].Binding.InputId, change.InputId);
        Assert.Equal(0.75f, change.Value, 4);

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(0.75f, state[$"{control.Id}:c1"]);
    }

    [Fact]
    public async Task Server_InvertsScalarWritesTowardTheCompositionButKeepsWidgetState()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Binding!.Invert = true;
        var received = new List<ControlSurfaceValueChange>();
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            received.Add);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        // 0.7 quantizes to 0.75 through the binding step, then mirrors to 0.25 for the composition.
        var response = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, value = 0.7f });
        response.EnsureSuccessStatusCode();

        Assert.Equal(0.25f, Assert.Single(received).Value, 4);

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(0.75f, state[$"{control.Id}"], 4);
    }

    [Fact]
    public async Task Server_InvertsCompositionFeedbackIntoWidgetSpace()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Binding!.Invert = true;

        await using var server = StartServer(layout, out var client);

        server.SetValue(control.Id, 0.3f);

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(0.7f, state[$"{control.Id}"], 4);
    }

    [Fact]
    public async Task Server_AppliesResponseCurveToCompositionFeedback()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Binding!.Curve = ControlSurfaceResponseCurve.EaseIn;

        await using var server = StartServer(layout, out var client);

        // The editor pushes the composition value (0.25); the browser must see the widget position
        // that produces it (sqrt(0.25) = 0.5 for EaseIn), not the raw composition value - otherwise
        // the thumb disagrees with the editor and repeated edits ratchet toward the minimum.
        server.SetValue(control.Id, 0.25f);

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(0.5f, state[$"{control.Id}"], 4);
    }

    [Fact]
    public async Task Server_ServesSlotWidgetChannelsInLayoutPayload()
    {
        var layout = CreateLayout();
        var control = ConfigureComposite(layout,
                                         ControlSurfaceControlType.ColorPicker,
                                         CreateBinding(0, 1),
                                         CreateBinding(0, 1),
                                         CreateBinding(0, 1),
                                         CreateBinding(0, 1));
        control.Channels[0].Label = "R";
        control.Channels[1].Label = "G";
        control.Channels[2].Label = "B";
        control.Channels[3].Label = "A";

        await using var server = StartServer(layout, out var client);

        var layoutJson = await client.GetStringAsync("/api/layout");
        Assert.Contains("\"Type\":\"ColorPicker\"", layoutJson);
        Assert.Contains("\"Label\":\"R\"", layoutJson);
        Assert.Contains("\"Label\":\"A\"", layoutJson);
    }

    [Fact]
    public async Task Server_ServesWidgetFactsFromTheDescriptorTable()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Binding!.Invert = true;

        await using var server = StartServer(layout, out var client);

        var layoutJson = await client.GetStringAsync("/api/layout");
        Assert.Contains("\"WidgetName\":\"Fader\"", layoutJson);
        Assert.Contains("\"Tooltip\":\"Linear slider for continuous parameters.\"", layoutJson);
        Assert.Contains("\"IsInverted\":true", layoutJson);
        Assert.Contains("\"IsReadOnly\":false", layoutJson);
    }

    [Fact]
    public async Task Server_MarksReadOnlyWidgetsFromTheDescriptorTable()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Meter;
        control.Binding!.Mode = ControlSurfaceBindingMode.ReadOnly;

        await using var server = StartServer(layout, out var client);

        var layoutJson = await client.GetStringAsync("/api/layout");
        Assert.Contains("\"WidgetName\":\"Meter\"", layoutJson);
        Assert.Contains("\"IsReadOnly\":true", layoutJson);
    }

    [Fact]
    public async Task Server_AnnotatesGradientWidgetsWithoutWarnings()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Gradient;
        control.Binding = new ControlSurfaceBinding
                              {
                                  CompositionChildId = Guid.NewGuid(),
                                  InputId = Guid.NewGuid(),
                                  Mode = ControlSurfaceBindingMode.Continuous,
                              };

        await using var server = StartServer(layout, out var client);

        // Two fetches mirror a browser load (initial + late gradient refresh): both must
        // annotate cleanly even while the editor has not pushed a gradient yet.
        var layoutJson = await client.GetStringAsync("/api/layout");
        Assert.Contains("\"WidgetName\":\"Gradient\"", layoutJson);

        server.SetGradient(control.Id, ControlSurfaceGradients.ToJson(ControlSurfaceGradients.CreateDefault()));
        var stateJson = await client.GetStringAsync("/api/state");
        Assert.Contains($"\"gradient:{control.Id}\"", stateJson);
        layoutJson = await client.GetStringAsync("/api/layout");
        // The annotation embeds the gradient JSON as a string; the browser parses it client-side.
        Assert.Contains("\\\"interpolation\\\":\\\"Linear\\\"", layoutJson);
    }

    private sealed class FakeDashboardRtcTransport : IDashboardRealtimeTransport
    {
        public event Action<string>? JsonLineReceived;

        public string? LastSignal;
        public string Reply = "{}";
        public List<string> Sent = [];

        public string? HandleSignal(string payloadJson)
        {
            LastSignal = payloadJson;
            return Reply;
        }

        public void SendJsonLine(string json) => Sent.Add(json);

        public void ReceiveLine(string json) => JsonLineReceived?.Invoke(json);
    }

    [Fact]
    public async Task Server_RtcSignalReturnsTransportReply()
    {
        var layout = CreateLayout();
        var fake = new FakeDashboardRtcTransport { Reply = "{\"t\":\"answer\",\"sdp\":\"s\"}" };
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port, RealtimeTransport = fake },
            _ => { });
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        var response = await client.PostAsJsonAsync("/api/rtc/signal", new { payload = "{\"t\":\"offer\",\"sdp\":\"o\"}" });
        response.EnsureSuccessStatusCode();
        Assert.Equal("{\"t\":\"answer\",\"sdp\":\"s\"}", await response.Content.ReadAsStringAsync());
        Assert.Contains("\"t\":\"offer\"", fake.LastSignal);
    }

    [Fact]
    public async Task Server_RtcSignalIsUnavailableWithoutTransport()
    {
        var layout = CreateLayout();
        await using var server = StartServer(layout, out var client);

        var response = await client.PostAsJsonAsync("/api/rtc/signal", new { payload = "{\"t\":\"offer\",\"sdp\":\"o\"}" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Server_RealtimeLinesApplyValueChangesAndPushState()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        var fake = new FakeDashboardRtcTransport();
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port, RealtimeTransport = fake },
            _ => { });
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        fake.ReceiveLine(System.Text.Json.JsonSerializer.Serialize(new { controlId = control.Id, value = 0.5f }));

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(0.5f, state[$"{control.Id}"], 4);

        var pushed = Assert.Single(fake.Sent);
        Assert.Contains($"\"{control.Id}\":0.5", pushed);
    }

    [Fact]
    public async Task Server_RapidValueChangesCoalesceRealtimePushes()
    {
        var layout = CreateLayout();
        var control = layout.Pages[0].Controls[0];
        var fake = new FakeDashboardRtcTransport();
        var port = GetFreePort();
        await using var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port, RealtimeTransport = fake },
            _ => { });
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await server.StartAsync();

        // A frame-rate burst of value changes must not send one full-state push per change.
        for (var i = 1; i <= 10; i++)
            fake.ReceiveLine(System.Text.Json.JsonSerializer.Serialize(new { controlId = control.Id, value = i / 10f }));

        // The trailing coalesced push fires within the window; give it room to land.
        await Task.Delay(200);

        var state = await client.GetFromJsonAsync<Dictionary<string, float>>("/api/state");
        Assert.NotNull(state);
        Assert.Equal(1f, state[$"{control.Id}"], 4);
        Assert.InRange(fake.Sent.Count, 2, 4);
        Assert.Contains($"\"{control.Id}\":1", fake.Sent[^1]);
    }

    [Fact]
    public async Task Server_RejectsChannelOutsideCompositeRange()
    {
        var layout = CreateLayout();
        var control = ConfigureComposite(layout,
                                         ControlSurfaceControlType.Pads,
                                         CreateBinding(0, 1, mode: ControlSurfaceBindingMode.Momentary));

        await using var server = StartServer(layout, out var client);

        var response = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, channel = 1, value = 1f });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Server_RequiresChannelForCompositeControl()
    {
        var layout = CreateLayout();
        var control = ConfigureComposite(layout,
                                         ControlSurfaceControlType.MultiSlider,
                                         CreateBinding(0, 1));

        await using var server = StartServer(layout, out var client);

        var response = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, value = 0.5f });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Server_RejectsReadOnlyChannel()
    {
        var layout = CreateLayout();
        var control = ConfigureComposite(layout,
                                         ControlSurfaceControlType.MultiSlider,
                                         CreateBinding(0, 1, mode: ControlSurfaceBindingMode.ReadOnly));

        await using var server = StartServer(layout, out var client);

        var response = await client.PostAsJsonAsync("/api/values", new { controlId = control.Id, channel = 0, value = 0.5f });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static ControlSurfaceWebServer StartServer(ControlSurfaceLayout layout,
                                                       out HttpClient client,
                                                       Action<ControlSurfaceValueChange>? onChanged = null)
    {
        var port = GetFreePort();
        var server = new ControlSurfaceWebServer(
            layout,
            new ControlSurfaceWebServerOptions { Port = port },
            onChanged ?? (_ => { }));
        client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        server.StartAsync().GetAwaiter().GetResult();
        return server;
    }

    private static ControlSurfaceControl ConfigureComposite(ControlSurfaceLayout layout,
                                                            ControlSurfaceControlType type,
                                                            params ControlSurfaceBinding[] channelBindings)
    {
        var control = layout.Pages[0].Controls[0];
        control.Type = type;
        control.Binding = null;
        control.XBinding = null;
        control.YBinding = null;
        control.Channels = [.. channelBindings.Select((binding, index) => new ControlSurfaceChannel
                                                                        {
                                                                            Label = $"Channel {index + 1}",
                                                                            Binding = binding,
                                                                        })];
        return control;
    }

    private static ControlSurfaceBinding CreateBinding(float minimum,
                                                       float maximum,
                                                       float step = 0,
                                                       ControlSurfaceBindingMode mode = ControlSurfaceBindingMode.Continuous)
    {
        return new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Minimum = minimum,
            Maximum = maximum,
            Step = step,
            Mode = mode,
        };
    }

    private static int GetFreeUdpPort()
    {
        using var client = new UdpClient(0, AddressFamily.InterNetwork);
        return ((IPEndPoint)client.Client.LocalEndPoint!).Port;
    }

    private static ControlSurfaceLayout CreateLayout()
    {
        return new ControlSurfaceLayout
        {
            Pages =
            [
                new ControlSurfacePage
                {
                    Name = "Performance",
                    Controls =
                    [
                        new ControlSurfaceControl
                        {
                            Label = "Intensity",
                            Type = ControlSurfaceControlType.Fader,
                            Binding = new ControlSurfaceBinding
                            {
                                CompositionChildId = Guid.NewGuid(),
                                InputId = Guid.NewGuid(),
                                Minimum = 0,
                                Maximum = 1,
                                Step = 0.25f,
                                Mode = ControlSurfaceBindingMode.Continuous,
                            },
                        },
                    ],
                },
            ],
        };
    }
}
