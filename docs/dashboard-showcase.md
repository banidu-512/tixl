# Dashboard showcase layout

A complete example layout that exercises every control-surface widget type (19 of 19). The code
below builds it with the public layout model; it is the same layout the UI probe
(`%TEMP%\opencode\csurf-ui\Program.cs`) serves for browser screenshots.

Bindings reference placeholder composition children; when building a real surface inside TiXL, use
the editor ("Add bound control", learn mode, or pinned operators) or replace the placeholder GUIDs
with real `compositionChildId` / `inputId` pairs.

Widget inventory: Fader, Knob, Button (Momentary / Toggle / Trigger), Toggle, XYPad, Selector,
RadioGroup, NumberField, Timeline, Graph (read-only), Label, Header, Separator, Meter (read-only),
Pads, MultiSlider, RangeSlider, VectorInput, ColorPicker.

```csharp
using T3.Core.Settings.ControlSurfaces;

static ControlSurfaceLayout BuildShowcaseLayout()
{
    static ControlSurfaceBinding Binding(float max = 1,
                                         ControlSurfaceBindingMode mode = ControlSurfaceBindingMode.Continuous,
                                         float step = 0,
                                         bool invert = false) => new()
    {
        CompositionChildId = Guid.NewGuid(),
        InputId = Guid.NewGuid(),
        Maximum = max,
        Mode = mode,
        Step = step,
        Invert = invert,
    };

    var performance = new ControlSurfacePage
    {
        Name = "Performance",
        GridColumns = 12,
        GridRows = 6,
        Controls =
        {
            new ControlSurfaceControl { Label = "Big Label", Type = ControlSurfaceControlType.Label, X = 0, Y = 0, Width = 12, Height = 1 },
            new ControlSurfaceControl { Label = "Amount", Type = ControlSurfaceControlType.Fader, X = 0, Y = 1, Width = 1, Height = 3, Binding = Binding() },
            new ControlSurfaceControl { Label = "Rotation", Type = ControlSurfaceControlType.Knob, X = 1, Y = 1, Width = 2, Height = 3, Binding = Binding() },
            new ControlSurfaceControl { Label = "Smooth", Type = ControlSurfaceControlType.Toggle, X = 3, Y = 1, Width = 2, Height = 1, Binding = Binding(mode: ControlSurfaceBindingMode.Toggle) },
            new ControlSurfaceControl { Label = "Trigger", Type = ControlSurfaceControlType.Button, X = 3, Y = 2, Width = 2, Height = 1, Binding = Binding(mode: ControlSurfaceBindingMode.Momentary) },
            new ControlSurfaceControl { Label = "Freeze", Type = ControlSurfaceControlType.Button, X = 3, Y = 3, Width = 2, Height = 1, Binding = Binding(mode: ControlSurfaceBindingMode.Toggle) },
            new ControlSurfaceControl { Label = "Level", Type = ControlSurfaceControlType.Meter, X = 5, Y = 1, Width = 2, Height = 3, Binding = Binding(mode: ControlSurfaceBindingMode.ReadOnly) },
            new ControlSurfaceControl { Label = "Mode", Type = ControlSurfaceControlType.Selector, X = 7, Y = 1, Width = 2, Height = 1,
                Binding = Binding(), Options = { new ControlSurfaceSelectorOption { Label = "Soft", Value = 0 }, new ControlSurfaceSelectorOption { Label = "Medium", Value = 0.5f }, new ControlSurfaceSelectorOption { Label = "Hard", Value = 1 } } },
            new ControlSurfaceControl { Label = "Position", Type = ControlSurfaceControlType.XYPad, X = 7, Y = 2, Width = 3, Height = 2,
                XBinding = Binding(), YBinding = Binding() },
            new ControlSurfaceControl { Label = "Scene Pad", Type = ControlSurfaceControlType.Pads, X = 10, Y = 1, Width = 2, Height = 3, Columns = 2,
                Channels = { new() { Label = "A", Binding = Binding(mode: ControlSurfaceBindingMode.Toggle) },
                             new() { Label = "B", Binding = Binding(mode: ControlSurfaceBindingMode.Toggle) },
                             new() { Label = "C", Binding = Binding(mode: ControlSurfaceBindingMode.Momentary) },
                             new() { Label = "D", Binding = Binding(mode: ControlSurfaceBindingMode.Momentary) } } },
            new ControlSurfaceControl { Label = "Strips", Type = ControlSurfaceControlType.MultiSlider, X = 0, Y = 4, Width = 12, Height = 2,
                Channels = { new() { Label = "Red", Binding = Binding() }, new() { Label = "Green", Binding = Binding() },
                             new() { Label = "Blue", Binding = Binding() }, new() { Label = "Alpha", Binding = Binding() } } },
        }
    };

    var canvas = new ControlSurfacePage
    {
        Name = "Canvas",
        GridColumns = 12,
        GridRows = 8,
        Controls =
        {
            new ControlSurfaceControl { Label = "Canvas Title", Type = ControlSurfaceControlType.Label, Bounds = new() { X = 0.03f, Y = 0.04f, Width = 0.94f, Height = 0.12f } },
            new ControlSurfaceControl { Label = "Grow", Type = ControlSurfaceControlType.Fader, Bounds = new() { X = 0.04f, Y = 0.22f, Width = 0.28f, Height = 0.68f }, Binding = Binding() },
            new ControlSurfaceControl { Label = "Hue", Type = ControlSurfaceControlType.Knob, Bounds = new() { X = 0.36f, Y = 0.22f, Width = 0.22f, Height = 0.34f }, Binding = Binding() },
            new ControlSurfaceControl { Label = "Blur", Type = ControlSurfaceControlType.Knob, Bounds = new() { X = 0.36f, Y = 0.6f, Width = 0.22f, Height = 0.3f }, Binding = Binding() },
            new ControlSurfaceControl { Label = "XY Move", Type = ControlSurfaceControlType.XYPad, Bounds = new() { X = 0.62f, Y = 0.22f, Width = 0.34f, Height = 0.45f },
                XBinding = Binding(), YBinding = Binding() },
            new ControlSurfaceControl { Label = "Strobe", Type = ControlSurfaceControlType.Button, Bounds = new() { X = 0.62f, Y = 0.72f, Width = 0.16f, Height = 0.18f }, Binding = Binding(mode: ControlSurfaceBindingMode.Momentary) },
            new ControlSurfaceControl { Label = "Output", Type = ControlSurfaceControlType.Meter, Bounds = new() { X = 0.81f, Y = 0.72f, Width = 0.15f, Height = 0.18f }, Binding = Binding(mode: ControlSurfaceBindingMode.ReadOnly) },
        }
    };

    var slots = new ControlSurfacePage
    {
        Name = "Slots",
        GridColumns = 12,
        GridRows = 6,
        Controls =
        {
            new ControlSurfaceControl { Label = "Slot widgets", Type = ControlSurfaceControlType.Header, X = 0, Y = 0, Width = 6, Height = 1 },
            new ControlSurfaceControl { Label = "Range", Type = ControlSurfaceControlType.RangeSlider, X = 0, Y = 1, Width = 6, Height = 1,
                Channels = { new() { Label = "Min", Binding = Binding() }, new() { Label = "Max", Binding = Binding() } } },
            new ControlSurfaceControl { Label = "Vector", Type = ControlSurfaceControlType.VectorInput, X = 0, Y = 2, Width = 3, Height = 2,
                Channels = { new() { Label = "X", Binding = Binding() }, new() { Label = "Y", Binding = Binding() }, new() { Label = "Z", Binding = Binding() } } },
            new ControlSurfaceControl { Label = "Color", Type = ControlSurfaceControlType.ColorPicker, X = 3, Y = 2, Width = 3, Height = 2,
                Channels = { new() { Label = "R", Binding = Binding() }, new() { Label = "G", Binding = Binding() },
                             new() { Label = "B", Binding = Binding() }, new() { Label = "A", Binding = Binding() } } },
            new ControlSurfaceControl { Label = "Divider", Type = ControlSurfaceControlType.Separator, X = 0, Y = 4, Width = 6, Height = 1 },
            new ControlSurfaceControl { Label = "Scalar widgets", Type = ControlSurfaceControlType.Header, X = 6, Y = 0, Width = 6, Height = 1 },
            new ControlSurfaceControl { Label = "Inverted", Type = ControlSurfaceControlType.Fader, X = 6, Y = 1, Width = 1, Height = 3, Binding = Binding(invert: true) },
            new ControlSurfaceControl { Label = "Preset", Type = ControlSurfaceControlType.RadioGroup, X = 7, Y = 1, Width = 4, Height = 1,
                Binding = Binding(), Options = { new ControlSurfaceSelectorOption { Label = "Soft", Value = 0 }, new ControlSurfaceSelectorOption { Label = "Medium", Value = 0.5f }, new ControlSurfaceSelectorOption { Label = "Hard", Value = 1 } } },
            new ControlSurfaceControl { Label = "Fire", Type = ControlSurfaceControlType.Button, X = 11, Y = 1, Width = 1, Height = 1, Binding = Binding(mode: ControlSurfaceBindingMode.Trigger) },
            new ControlSurfaceControl { Label = "Count", Type = ControlSurfaceControlType.NumberField, X = 7, Y = 2, Width = 2, Height = 1, Binding = Binding() },
            new ControlSurfaceControl { Label = "Time", Type = ControlSurfaceControlType.Timeline, X = 9, Y = 2, Width = 3, Height = 1, Binding = Binding(max: 180) },
            new ControlSurfaceControl { Label = "History", Type = ControlSurfaceControlType.Graph, X = 7, Y = 3, Width = 5, Height = 3, Binding = Binding(mode: ControlSurfaceBindingMode.ReadOnly) },
        }
    };

    return new ControlSurfaceLayout { Name = "Stage A", Pages = { performance, canvas, slots } };
}
```

Serve it standalone (browsers only need the dashboard, not the editor):

```csharp
var server = new ControlSurfaceWebServer(BuildShowcaseLayout(),
    new ControlSurfaceWebServerOptions { Port = 44100 });
await server.StartAsync();
```

Without a `RealtimeTransport` the page automatically falls back to HTTP polling; see
[control-surface-dashboard-redesign.md](control-surface-dashboard-redesign.md) for the WebRTC
realtime path.
