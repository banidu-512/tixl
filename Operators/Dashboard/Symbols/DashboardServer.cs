namespace Dashboard;

/// <summary>
/// Serves this composition's Control Surfaces layout as a browser dashboard. Phones, tablets and
/// desktop browsers on the network can then drive the layout's bound inputs; every change arrives
/// here and is applied on the update thread. The Control Surfaces editor window remains the place
/// to design pages, bind parameters and configure OSC/MIDI mappings - this op starts and stops the
/// same layout from the graph.
/// </summary>
[Guid("7a2f4c8e-9b1d-4e3f-a5c6-2d8e9f0a1b2c")]
internal sealed class DashboardServer : Instance<DashboardServer>, IStatusProvider
{
    [Input(Guid = "b3c4d5e6-f7a8-4b9c-8d1e-0f2a3b4c5d6e")]
    public readonly InputSlot<bool> Enabled = new(false);

    /** HTTP port the dashboard listens on. Must differ from a dashboard started in the Control Surfaces window. */
    [Input(Guid = "c5d6e7f8-a9b0-4c1d-9e2f-3a4b5c6d7e8f")]
    public readonly InputSlot<int> Port = new(44101);

    /** Serve on all network interfaces so phones and tablets can connect. Needs a 6+ character token. */
    [Input(Guid = "d7e8f9a0-b1c2-4d3e-8f4a-5b6c7d8e9f0a")]
    public readonly InputSlot<bool> AllowLan = new(false);

    /** Access token for LAN clients, 6+ characters. Ignored for loopback-only dashboards. */
    [Input(Guid = "e9f0a1b2-c3d4-4e5f-9a6b-7c8d9e0f1a2b")]
    public readonly InputSlot<string> Token = new(string.Empty);

    /** The dashboard URL while the server is running; empty otherwise. Feed this into a QR-code or text op. */
    [Output(Guid = "f1a2b3c4-d5e6-4f7a-8b9c-0d1e2f3a4b5c", DirtyFlagTrigger = DirtyFlagTrigger.Always)]
    public readonly Slot<string> Url = new(string.Empty);

    /** 1 while the server is running, 0 otherwise. */
    [Output(Guid = "a3b4c5d6-e7f8-4a9b-8c0d-1e2f3a4b5c6d", DirtyFlagTrigger = DirtyFlagTrigger.Always)]
    public readonly Slot<float> Running = new();

    public DashboardServer()
    {
        Url.UpdateAction += Update;
        Running.UpdateAction += Update;
    }

    private ControlSurfaceWebServer _server;
    private ControlSurfaceLayout _layout;
    private int _activePort;
    private bool _activeLan;
    private string _status = "Enable the op to serve the composition's Control Surfaces layout in a browser.";
    private bool _failed;

    private void Update(EvaluationContext context)
    {
        ApplyPendingChanges();

        var wantRunning = Enabled.GetValue(context);
        var port = Math.Clamp(Port.GetValue(context), 1, 65535);
        var allowLan = AllowLan.GetValue(context);
        var token = Token.GetValue(context)?.Trim() ?? string.Empty;

        if (_server != null && (_activePort != port || _activeLan != allowLan || _activeToken != token))
        {
            StopServer();
        }

        if (wantRunning && _server == null)
        {
            TryStart(port, allowLan, token);
        }
        else if (!wantRunning && _server != null)
        {
            StopServer();
        }

        Url.Value = _server is { IsRunning: true } ? $"http://{(allowLan ? LocalAddress() : "127.0.0.1")}:{_activePort}/" : string.Empty;
        Running.Value = _server is { IsRunning: true } ? 1 : 0;
    }

    private string _activeToken = string.Empty;

    private void TryStart(int port, bool allowLan, string token)
    {
        var compositionOp = Parent;
        if (compositionOp?.Symbol is not { } symbol)
        {
            _status = "Place the op in a composition to serve its layout.";
            _failed = true;
            return;
        }

        if (allowLan && token.Length < 6)
        {
            _status = "LAN access needs a token of at least 6 characters.";
            _failed = true;
            return;
        }

        var layouts = symbol.CompositionSettings?.ControlSurfaces;
        if (layouts is not { Count: > 0 })
        {
            _status = "This composition has no Control Surfaces layout - open the Control Surfaces window and add a widget first.";
            _failed = true;
            return;
        }
        _layout = layouts[0];
        _activePort = port;
        _activeLan = allowLan;
        _activeToken = token;

        var options = new ControlSurfaceWebServerOptions
        {
            BindAddress = allowLan ? IPAddress.Any : IPAddress.Loopback,
            Port = port,
            AccessToken = allowLan && token.Length > 0 ? token : null,
        };

        try
        {
            var server = new ControlSurfaceWebServer(_layout, options, OnRemoteChange);
            _server = server;
            foreach (var page in _layout.Pages)
            {
                foreach (var control in page.Controls)
                {
                    SeedInitialValue(compositionOp, control);
                }
            }

            var startTask = server.StartAsync();
            if (!startTask.Wait(TimeSpan.FromSeconds(3)) || !server.IsRunning)
            {
                _server = null;
                _failed = true;
                _status = "Could not bind the port - is a dashboard already running in the Control Surfaces window?";
                _ = server.DisposeAsync();
                return;
            }

            _failed = false;
            _status = $"Dashboard live at http://127.0.0.1:{port}/";
        }
        catch (Exception exception)
        {
            _server = null;
            _failed = true;
            _status = exception.Message.Contains("address")
                          ? "Could not bind the port - is a dashboard already running in the Control Surfaces window?"
                          : $"Could not start the dashboard: {exception.Message}";
            Log.Debug($"{exception.Message}");
        }
    }

    private void SeedInitialValue(Instance compositionOp, ControlSurfaceControl control)
    {
        var binding = control.Binding ?? control.XBinding;
        if (binding == null)
            return;

        if (!compositionOp.Symbol.Children.TryGetValue(binding.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(binding.InputId, out var input)
            || input.Value is not InputValue<float> floatValue)
            return;

        _server?.SetValue(control.Id, ControlSurfaceAxis.Value, floatValue.Value);
    }

    private void StopServer()
    {
        if (_server == null)
            return;

        try
        {
            _server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception exception)
        {
            Log.Debug($"Dashboard server did not stop cleanly: {exception.Message}");
        }
        _server = null;
        _status = "Dashboard stopped.";
    }

    private readonly ConcurrentQueue<ControlSurfaceValueChange> _pendingChanges = new();

    private void OnRemoteChange(ControlSurfaceValueChange change)
    {
        _pendingChanges.Enqueue(change);
    }

    private void ApplyPendingChanges()
    {
        if (_pendingChanges.IsEmpty || Parent?.Symbol is not { } symbol)
            return;

        while (_pendingChanges.TryDequeue(out var change))
        {
            ApplyChange(symbol, change);
        }
    }

    private void ApplyChange(Symbol symbol, ControlSurfaceValueChange change)
    {
        if (!symbol.Children.TryGetValue(change.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(change.InputId, out var input)
            || input.Value is not InputValue<float>)
            return;

        var clamped = change.Value;
        var binding = FindBinding(change.ControlId, change.Channel >= 0 ? change.Channel : -1);
        if (binding != null)
            clamped = Math.Clamp(clamped, binding.Minimum, binding.Maximum);

        input.IsDefault = false;
        input.Value.Assign(new InputValue<float>(clamped));
        InvalidateInstances(symbol, symbolChild, input.InputDefinition.Id);
    }

    private ControlSurfaceBinding FindBinding(Guid controlId, int channel)
    {
        if (_layout == null)
            return null;

        foreach (var page in _layout.Pages)
        {
            foreach (var control in page.Controls)
            {
                if (control.Id != controlId)
                    continue;

                if (channel >= 0 && channel < control.Channels.Count)
                    return control.Channels[channel].Binding;

                return control.Binding ?? control.XBinding;
            }
        }

        return null;
    }

    private static void InvalidateInstances(Symbol symbol, Symbol.Child symbolChild, Guid inputDefinitionId)
    {
        foreach (var parentInstance in symbol.InstancesOfSelf)
        {
            if (!parentInstance.Children.TryGetChildInstance(symbolChild.Id, out var instance, allowCreate: false))
                continue;

            foreach (var slot in instance.Inputs)
            {
                if (slot.Id == inputDefinitionId)
                    slot.DirtyFlag.ForceInvalidate();
            }
        }
    }

    private static string LocalAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint endpoint)
                return endpoint.Address.ToString();
        }
        catch
        {
            // fall through to the loopback address
        }
        return "127.0.0.1";
    }

    public IStatusProvider.StatusLevel GetStatusLevel()
        => _server is { IsRunning: true } ? IStatusProvider.StatusLevel.Success
             : _failed ? IStatusProvider.StatusLevel.Warning
             : IStatusProvider.StatusLevel.Undefined;

    public string GetStatusMessage() => _status;
}
