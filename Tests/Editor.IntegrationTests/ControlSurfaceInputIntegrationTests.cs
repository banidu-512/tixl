using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Editor.IntegrationTests;

public sealed class ControlSurfaceInputIntegrationTests
{
    [Fact]
    public async Task BrowserChange_UpdatesBoundCompositionInputOnEditorFrame_AndCanBeUndone()
    {
        using var editor = new IsolatedEditorFixture();
        var client = editor.Client;
        var baseline = client.GetGraphState();
        var baselineChildCount = baseline["children"]!.Count();
        var baselineConnectionCount = baseline["connections"]!.Count();
        var childId = client.AddOp("CubeMesh");
        var graph = client.GetGraphState(includeDefaults: true);
        var child = graph["children"]!.Children<JObject>()
                         .Single(candidate => candidate["childId"]!.Value<string>() == childId.ToString());
        var scaleInput = child["inputs"]!.Children<JObject>()
                              .Single(input => input["name"]!.Value<string>() == "Scale");
        var inputId = Guid.Parse(scaleInput["id"]!.Value<string>()!);
        var initialValue = scaleInput["value"]!.Value<float>();
        var requestedValue = initialValue < 0.5f ? 0.75f : 0.25f;
        var port = GetFreePort();
        var layoutId = Guid.Empty;

        try
        {
            var start = client.Call("startControlSurfaceIntegrationTest", new { childId, inputId, port })
                              .Require("startControlSurfaceIntegrationTest");
            layoutId = Guid.Parse(start["layoutId"]!.Value<string>()!);
            var controlId = Guid.Parse(start["controlId"]!.Value<string>()!);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            await WaitForDashboardAsync(http);

            using var response = await http.PostAsJsonAsync("/api/values", new { controlId, value = requestedValue });
            response.EnsureSuccessStatusCode();

            // Browser requests only enqueue the change. Pumping the running editor proves that the
            // editor-frame queue applies it through ChangeInputValueCommand rather than on Kestrel's thread.
            client.PumpFrames(3);
            Assert.Equal(requestedValue, ReadFloatInput(client, childId, "Scale"));

            client.Undo();
            client.PumpFrames(2);
            Assert.Equal(initialValue, ReadFloatInput(client, childId, "Scale"));
        }
        finally
        {
            if (layoutId != Guid.Empty)
            {
                client.Call("stopControlSurfaceIntegrationTest", new { layoutId }).Require("stopControlSurfaceIntegrationTest");
                client.PumpFrames(3);
            }

            // Leave the shared playground at its original graph state even when an assertion fails.
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var current = client.GetGraphState();
                if (current["children"]!.Count() <= baselineChildCount)
                    break;

                client.Undo();
                client.PumpFrames(2);
            }

            var restored = client.GetGraphState();
            Assert.Equal(baselineChildCount, restored["children"]!.Count());
            Assert.Equal(baselineConnectionCount, restored["connections"]!.Count());
        }
    }

    [Fact]
    public async Task BrowserChannelChange_UpdatesBoundCompositionInputOnEditorFrame_AndCanBeUndone()
    {
        using var editor = new IsolatedEditorFixture();
        var client = editor.Client;
        var baseline = client.GetGraphState();
        var baselineChildCount = baseline["children"]!.Count();
        var baselineConnectionCount = baseline["connections"]!.Count();
        var childId = client.AddOp("CubeMesh");
        var graph = client.GetGraphState(includeDefaults: true);
        var child = graph["children"]!.Children<JObject>()
                         .Single(candidate => candidate["childId"]!.Value<string>() == childId.ToString());
        var scaleInput = child["inputs"]!.Children<JObject>()
                              .Single(input => input["name"]!.Value<string>() == "Scale");
        var inputId = Guid.Parse(scaleInput["id"]!.Value<string>()!);
        var initialValue = scaleInput["value"]!.Value<float>();
        var requestedValue = initialValue < 0.5f ? 0.75f : 0.25f;
        var port = GetFreePort();
        var layoutId = Guid.Empty;

        try
        {
            // The test dashboard becomes a MultiSlider whose single channel targets the same input.
            var start = client.Call("startControlSurfaceIntegrationTest",
                                    new { childId, inputId, port, composite = true })
                              .Require("startControlSurfaceIntegrationTest");
            layoutId = Guid.Parse(start["layoutId"]!.Value<string>()!);
            var controlId = Guid.Parse(start["controlId"]!.Value<string>()!);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            await WaitForDashboardAsync(http);

            using var response = await http.PostAsJsonAsync("/api/values", new { controlId, channel = 0, value = requestedValue });
            response.EnsureSuccessStatusCode();
            var payload = JObject.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(0, payload["channel"]!.Value<int>());

            client.PumpFrames(3);
            Assert.Equal(requestedValue, ReadFloatInput(client, childId, "Scale"));

            client.Undo();
            client.PumpFrames(2);
            Assert.Equal(initialValue, ReadFloatInput(client, childId, "Scale"));
        }
        finally
        {
            if (layoutId != Guid.Empty)
            {
                client.Call("stopControlSurfaceIntegrationTest", new { layoutId }).Require("stopControlSurfaceIntegrationTest");
                client.PumpFrames(3);
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var current = client.GetGraphState();
                if (current["children"]!.Count() <= baselineChildCount)
                    break;

                client.Undo();
                client.PumpFrames(2);
            }

            var restored = client.GetGraphState();
            Assert.Equal(baselineChildCount, restored["children"]!.Count());
            Assert.Equal(baselineConnectionCount, restored["connections"]!.Count());
        }
    }

    [Fact]
    public async Task BrowserXYChange_UpdatesBothBoundInputsOnEditorFrame_AndBothCanBeUndone()
    {
        using var editor = new IsolatedEditorFixture();
        var client = editor.Client;
        var baseline = client.GetGraphState();
        var baselineChildCount = baseline["children"]!.Count();
        var baselineConnectionCount = baseline["connections"]!.Count();
        var childId = client.AddOp("CubeMesh");
        var graph = client.GetGraphState(includeDefaults: true);
        var child = graph["children"]!.Children<JObject>()
                         .Single(candidate => candidate["childId"]!.Value<string>() == childId.ToString());
        var inputs = child["inputs"]!.Children<JObject>().ToList();
        var xInput = inputs.Single(input => input["name"]!.Value<string>() == "Scale");
        var yInput = inputs.Single(input => input["name"]!.Value<string>() == "BevelWidth");
        var xInputId = Guid.Parse(xInput["id"]!.Value<string>()!);
        var yInputId = Guid.Parse(yInput["id"]!.Value<string>()!);
        var initialX = xInput["value"]!.Value<float>();
        var initialY = yInput["value"]!.Value<float>();
        var requestedX = initialX < 0.5f ? 0.75f : 0.25f;
        var requestedY = initialY < 0.5f ? 0.75f : 0.25f;
        var port = GetFreePort();
        var layoutId = Guid.Empty;

        try
        {
            var start = client.Call("startControlSurfaceIntegrationTest",
                                    new { childId, inputId = xInputId, secondInputId = yInputId, port })
                              .Require("startControlSurfaceIntegrationTest");
            layoutId = Guid.Parse(start["layoutId"]!.Value<string>()!);
            var controlId = Guid.Parse(start["controlId"]!.Value<string>()!);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            await WaitForDashboardAsync(http);

            using var response = await http.PostAsJsonAsync("/api/values",
                                                            new { controlId, x = requestedX, y = requestedY });
            response.EnsureSuccessStatusCode();

            // Both axis events are queued by the HTTP callback, then applied as separate undoable
            // input commands while the isolated editor pumps its normal frame loop.
            client.PumpFrames(3);
            Assert.Equal(requestedX, ReadFloatInput(client, childId, "Scale"));
            Assert.Equal(requestedY, ReadFloatInput(client, childId, "BevelWidth"));

            client.Undo();
            client.PumpFrames(2);
            client.Undo();
            client.PumpFrames(2);
            Assert.Equal(initialX, ReadFloatInput(client, childId, "Scale"));
            Assert.Equal(initialY, ReadFloatInput(client, childId, "BevelWidth"));
        }
        finally
        {
            if (layoutId != Guid.Empty)
            {
                client.Call("stopControlSurfaceIntegrationTest", new { layoutId }).Require("stopControlSurfaceIntegrationTest");
                client.PumpFrames(3);
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var current = client.GetGraphState();
                if (current["children"]!.Count() <= baselineChildCount)
                    break;

                client.Undo();
                client.PumpFrames(2);
            }

            var restored = client.GetGraphState();
            Assert.Equal(baselineChildCount, restored["children"]!.Count());
            Assert.Equal(baselineConnectionCount, restored["connections"]!.Count());
        }
    }

    [Fact]
    public async Task OscInput_UpdatesBoundCompositionInputOnEditorFrame_AndCanBeUndone()
    {
        using var editor = new IsolatedEditorFixture();
        var client = editor.Client;
        var baseline = client.GetGraphState();
        var baselineChildCount = baseline["children"]!.Count();
        var baselineConnectionCount = baseline["connections"]!.Count();
        var childId = client.AddOp("CubeMesh");
        var graph = client.GetGraphState(includeDefaults: true);
        var child = graph["children"]!.Children<JObject>()
                         .Single(candidate => candidate["childId"]!.Value<string>() == childId.ToString());
        var scaleInput = child["inputs"]!.Children<JObject>()
                              .Single(input => input["name"]!.Value<string>() == "Scale");
        var inputId = Guid.Parse(scaleInput["id"]!.Value<string>()!);
        var initialValue = scaleInput["value"]!.Value<float>();
        var requestedValue = initialValue < 0.5f ? 0.75f : 0.25f;
        var httpPort = GetFreePort();
        var oscPort = GetFreeUdpPort();
        const string oscAddress = "/tixl/control-surface/test";
        var layoutId = Guid.Empty;

        try
        {
            var start = client.Call("startControlSurfaceIntegrationTest",
                                    new
                                    {
                                        childId,
                                        inputId,
                                        port = httpPort,
                                        oscAddress,
                                        oscPort,
                                    })
                              .Require("startControlSurfaceIntegrationTest");
            layoutId = Guid.Parse(start["layoutId"]!.Value<string>()!);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
            await WaitForDashboardAsync(http);

            // A real OSC datagram on loopback, exactly like an external surface such as Open Stage
            // Control would send. The editor's shared OSC receiver routes it into the queue, and the
            // editor frame applies it through ChangeInputValueCommand.
            using (var sender = new Rug.Osc.OscSender(IPAddress.Loopback, oscPort))
            {
                sender.Connect();
                sender.Send(new Rug.Osc.OscMessage(oscAddress, requestedValue));
            }

            var applied = false;
            for (var attempt = 0; attempt < 100 && !applied; attempt++)
            {
                client.PumpFrames(2);
                applied = Math.Abs(ReadFloatInput(client, childId, "Scale") - requestedValue) < 0.0001f;
                if (!applied)
                    await Task.Delay(50);
            }

            Assert.True(applied, $"OSC value {requestedValue} was not applied to Scale.");
            client.Undo();
            client.PumpFrames(2);
            Assert.Equal(initialValue, ReadFloatInput(client, childId, "Scale"));
        }
        finally
        {
            if (layoutId != Guid.Empty)
            {
                client.Call("stopControlSurfaceIntegrationTest", new { layoutId }).Require("stopControlSurfaceIntegrationTest");
                client.PumpFrames(3);
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var current = client.GetGraphState();
                if (current["children"]!.Count() <= baselineChildCount)
                    break;

                client.Undo();
                client.PumpFrames(2);
            }

            var restored = client.GetGraphState();
            Assert.Equal(baselineChildCount, restored["children"]!.Count());
            Assert.Equal(baselineConnectionCount, restored["connections"]!.Count());
        }
    }

    [Fact]
    public async Task MidiInput_UpdatesBoundCompositionInputOnEditorFrame_AndCanBeUndone()
    {
        using var editor = new IsolatedEditorFixture();
        var client = editor.Client;
        var baseline = client.GetGraphState();
        var baselineChildCount = baseline["children"]!.Count();
        var baselineConnectionCount = baseline["connections"]!.Count();
        var childId = client.AddOp("CubeMesh");
        var graph = client.GetGraphState(includeDefaults: true);
        var child = graph["children"]!.Children<JObject>()
                         .Single(candidate => candidate["childId"]!.Value<string>() == childId.ToString());
        var scaleInput = child["inputs"]!.Children<JObject>()
                              .Single(input => input["name"]!.Value<string>() == "Scale");
        var inputId = Guid.Parse(scaleInput["id"]!.Value<string>()!);
        var initialValue = scaleInput["value"]!.Value<float>();
        var requestedValue = initialValue < 0.5f ? 1f : 0f;
        var midiValue = initialValue < 0.5f ? 127 : 0;
        var httpPort = GetFreePort();
        var layoutId = Guid.Empty;

        try
        {
            var start = client.Call("startControlSurfaceIntegrationTest",
                                    new
                                    {
                                        childId,
                                        inputId,
                                        port = httpPort,
                                        midi = true,
                                    })
                              .Require("startControlSurfaceIntegrationTest");
            layoutId = Guid.Parse(start["layoutId"]!.Value<string>()!);

            // A scripted controller fires CC7 through the editor's real MIDI pipeline:
            // device provider -> connection manager -> control-surface router -> pending
            // queue -> ChangeInputValueCommand on the editor frame.
            client.Call("sendControlSurfaceTestMidi",
                        new { controller = 7, value = midiValue })
                  .Require("sendControlSurfaceTestMidi");

            var applied = false;
            for (var attempt = 0; attempt < 100 && !applied; attempt++)
            {
                client.PumpFrames(2);
                applied = Math.Abs(ReadFloatInput(client, childId, "Scale") - requestedValue) < 0.0001f;
                if (!applied)
                    await Task.Delay(50);
            }

            Assert.True(applied, $"MIDI CC7 value {midiValue} was not applied to Scale.");
            client.Undo();
            client.PumpFrames(2);
            Assert.Equal(initialValue, ReadFloatInput(client, childId, "Scale"));
        }
        finally
        {
            if (layoutId != Guid.Empty)
            {
                client.Call("stopControlSurfaceIntegrationTest", new { layoutId }).Require("stopControlSurfaceIntegrationTest");
                client.PumpFrames(3);
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var current = client.GetGraphState();
                if (current["children"]!.Count() <= baselineChildCount)
                    break;

                client.Undo();
                client.PumpFrames(2);
            }

            var restored = client.GetGraphState();
            Assert.Equal(baselineChildCount, restored["children"]!.Count());
            Assert.Equal(baselineConnectionCount, restored["connections"]!.Count());
        }
    }

    [Fact]
    public async Task BrowserChange_SendsOscFeedbackToExternalReceiver()
    {
        using var editor = new IsolatedEditorFixture();
        var client = editor.Client;
        var baseline = client.GetGraphState();
        var baselineChildCount = baseline["children"]!.Count();
        var baselineConnectionCount = baseline["connections"]!.Count();
        var childId = client.AddOp("CubeMesh");
        var graph = client.GetGraphState(includeDefaults: true);
        var child = graph["children"]!.Children<JObject>()
                         .Single(candidate => candidate["childId"]!.Value<string>() == childId.ToString());
        var scaleInput = child["inputs"]!.Children<JObject>()
                              .Single(input => input["name"]!.Value<string>() == "Scale");
        var inputId = Guid.Parse(scaleInput["id"]!.Value<string>()!);
        var initialValue = scaleInput["value"]!.Value<float>();
        var requestedValue = initialValue < 0.5f ? 0.75f : 0.25f;
        var httpPort = GetFreePort();
        var feedbackPort = GetFreeUdpPort();
        const string feedbackAddress = "/tixl/control-surface/feedback";
        var layoutId = Guid.Empty;

        using var receiver = new Rug.Osc.OscReceiver(IPAddress.Loopback, feedbackPort);
        receiver.Connect();

        try
        {
            var start = client.Call("startControlSurfaceIntegrationTest",
                                    new
                                    {
                                        childId,
                                        inputId,
                                        port = httpPort,
                                        oscFeedbackAddress = feedbackAddress,
                                        oscFeedbackPort = feedbackPort,
                                    })
                              .Require("startControlSurfaceIntegrationTest");
            layoutId = Guid.Parse(start["layoutId"]!.Value<string>()!);
            var controlId = Guid.Parse(start["controlId"]!.Value<string>()!);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
            await WaitForDashboardAsync(http);

            using var response = await http.PostAsJsonAsync("/api/values", new { controlId, value = requestedValue });
            response.EnsureSuccessStatusCode();

            // The editor applies the browser change and then mirrors the applied value to the external
            // OSC destination on the editor frame, so pump frames while waiting for the datagram. The
            // initial pre-change state may also be emitted first; wait for the requested value.
            var received = new List<(string Address, float Value)>();
            for (var attempt = 0;
                 attempt < 100 && !received.Any(feedback => Math.Abs(feedback.Value - requestedValue) < 0.0001f);
                 attempt++)
            {
                client.PumpFrames(2);
                while (receiver.TryReceive(out var packet))
                {
                    if (packet is Rug.Osc.OscMessage receivedMessage
                        && receivedMessage.Count > 0
                        && receivedMessage[0] is float value)
                    {
                        received.Add((receivedMessage.Address, value));
                    }
                }

                if (!received.Any(feedback => Math.Abs(feedback.Value - requestedValue) < 0.0001f))
                    await Task.Delay(50);
            }

            var feedback = Assert.Single(received, item => Math.Abs(item.Value - requestedValue) < 0.0001f);
            Assert.Equal(feedbackAddress, feedback.Address);
        }
        finally
        {
            if (layoutId != Guid.Empty)
            {
                client.Call("stopControlSurfaceIntegrationTest", new { layoutId }).Require("stopControlSurfaceIntegrationTest");
                client.PumpFrames(3);
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var current = client.GetGraphState();
                if (current["children"]!.Count() <= baselineChildCount)
                    break;

                client.Undo();
                client.PumpFrames(2);
            }

            var restored = client.GetGraphState();
            Assert.Equal(baselineChildCount, restored["children"]!.Count());
            Assert.Equal(baselineConnectionCount, restored["connections"]!.Count());
        }
    }

    private static int GetFreeUdpPort()
    {
        using var client = new UdpClient(0, AddressFamily.InterNetwork);
        return ((IPEndPoint)client.Client.LocalEndPoint!).Port;
    }

    private static float ReadFloatInput(TiXL.DebugClient.DebugProtocolClient client, Guid childId, string inputName)
    {
        var graph = client.GetGraphState(includeDefaults: true);
        var child = graph["children"]!.Children<JObject>()
                         .Single(candidate => candidate["childId"]!.Value<string>() == childId.ToString());
        var input = child["inputs"]!.Children<JObject>()
                         .Single(candidate => candidate["name"]!.Value<string>() == inputName);
        return input["value"]!.Value<float>();
    }

    private static async Task WaitForDashboardAsync(HttpClient http)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Exception? lastError = null;
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                using var response = await http.GetAsync("/api/layout", timeout.Token);
                if (response.IsSuccessStatusCode)
                    return;

                lastError = new HttpRequestException($"Dashboard returned HTTP {(int)response.StatusCode}.");
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                lastError = exception;
            }

            await Task.Delay(100, timeout.Token);
        }

        throw new TimeoutException("The editor control-surface dashboard did not start.", lastError);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
