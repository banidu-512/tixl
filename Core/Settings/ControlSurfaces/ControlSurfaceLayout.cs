#nullable enable
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Converters;

namespace T3.Core.Settings.ControlSurfaces;

/// <summary>
/// Project-owned description of a browser control surface. Runtime/network configuration deliberately
/// lives elsewhere so a layout can move with a composition without carrying machine-specific ports.
/// </summary>
public sealed class ControlSurfaceLayout
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Control Surface";
    public List<ControlSurfacePage> Pages { get; set; } = [];
    public List<ControlSurfaceInputMapping> InputMappings { get; set; } = [];

    /// <summary>
    /// Operators pinned in the Control Surfaces editor window, by composition child id. Pinned
    /// nodes keep their scalar float inputs reachable for one-click binding regardless of the
    /// current graph selection. Ids that no longer resolve are ignored, never errors.
    /// </summary>
    public List<Guid> PinnedOperators { get; set; } = [];
}

public sealed class ControlSurfaceInputMapping
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Input Mapping";

    [Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
    public ControlSurfaceInputProtocol Protocol { get; set; }

    public string OscAddress { get; set; } = "/control";
    public int OscArgumentIndex { get; set; }

    [Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
    public ControlSurfaceMidiMessageType MidiMessageType { get; set; } = ControlSurfaceMidiMessageType.ControlChange;

    /// <summary>Zero matches any channel; MIDI channel numbers are otherwise 1-16.</summary>
    public int MidiChannel { get; set; }
    public int MidiNumber { get; set; }
    public float InputMinimum { get; set; }
    public float InputMaximum { get; set; } = 127;
    public ControlSurfaceBinding TargetBinding { get; set; } = new();
}

[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum ControlSurfaceInputProtocol
{
    Osc,
    Midi,
}

[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum ControlSurfaceMidiMessageType
{
    ControlChange,
    NoteVelocity,
    PitchBend,
}

public sealed class ControlSurfacePage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Page";
    public int GridColumns { get; set; } = 12;
    public int GridRows { get; set; } = 8;

    /// <summary>Widget scale per grid unit (1 = 88x66 px at UI scale 1). Clamped on use.</summary>
    public float CellSize { get; set; } = 1.0f;
    public List<ControlSurfaceControl> Controls { get; set; } = [];
}

/// <summary>
/// A control is positioned in grid cells rather than pixels so the same page adapts to a phone,
/// tablet, or desktop browser.
/// </summary>
public sealed class ControlSurfaceControl
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Label { get; set; } = "Control";

    [Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
    public ControlSurfaceControlType Type { get; set; }

    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; } = 2;
    public int Height { get; set; } = 2;

    /// <summary>
    /// Free placement inside the page, in normalized 0-1 units. When set, the widget is positioned
    /// where the designer put it and the grid fields above are ignored; null keeps the responsive
    /// grid so a layout made for a phone still fills a desktop browser.
    /// </summary>
    public ControlSurfaceBounds? Bounds { get; set; }

    public ControlSurfaceBinding? Binding { get; set; }
    public ControlSurfaceBinding? XBinding { get; set; }
    public ControlSurfaceBinding? YBinding { get; set; }

    /// <summary>
    /// Individually bound elements of a composite control (pads or multi-slider). Scalar and XY
    /// widgets keep this list empty and use <see cref="Binding"/> / axis bindings instead.
    /// </summary>
    public List<ControlSurfaceChannel> Channels { get; set; } = [];

    /// <summary>Column count for pad grids; composite widgets use the page width otherwise.</summary>
    public int Columns { get; set; } = 4;

    /// <summary>
    /// Step Sequencer: how many steps form one beat. The sequencer UIs draw a divider after every
    /// group; 0 hides the dividers.
    /// </summary>
    public int StepsPerBeat { get; set; } = 4;

    /// <summary>Step Sequencer: highlight the step the TiXL transport is currently in.</summary>
    public bool SyncToTransport { get; set; }

    /// <summary>
    /// Navigation Link target: an http(s) URL opens in the system browser, any other text switches
    /// to the page with that name.
    /// </summary>
    public string Link { get; set; } = "";

    /// <summary>
    /// Locked widgets keep their live value visible but ignore pointer interaction in Operate
    /// mode (and in the browser dashboard), so show controls survive accidental touches.
    /// </summary>
    public bool Locked { get; set; }

    /// <summary>Hidden widgets are omitted from the Operate surface and the browser dashboard while staying editable here.</summary>
    public bool Visible { get; set; } = true;

    /// <summary>Header and Timeline cards can fold to a slim title strip; collapsed Timeline cards keep their value chip but drop the track.</summary>
    public bool Collapsed { get; set; }

    public List<ControlSurfaceSelectorOption> Options { get; set; } = [];
}

/// <summary>
/// One element of a composite control. Each channel is an independent composition binding so a single
/// pad grid or multi-slider can drive several inputs while remaining one layout widget.
/// </summary>
public sealed class ControlSurfaceChannel
{
    public string Label { get; set; } = "Channel";
    public ControlSurfaceBinding Binding { get; set; } = new();
}

public sealed class ControlSurfaceSelectorOption
{
    public string Label { get; set; } = "Option";
    public float Value { get; set; }
}

/// <summary>
/// Normalized placement of a freely positioned widget: 0-1 of the page width and height, with the
/// origin in the top-left corner. Sizes are fractions of the page, so the same layout keeps its
/// proportions on a phone, a tablet and a desktop browser.
/// </summary>
public sealed class ControlSurfaceBounds
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; } = 0.25f;
    public float Height { get; set; } = 0.2f;
}

[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum ControlSurfaceControlType
{
    Fader,
    Knob,
    Button,
    Toggle,
    XYPad,
    Selector,
    RadioGroup,
    NumberField,
    Timeline,
    Graph,
    Label,
    Header,
    Separator,
    Meter,
    Pads,
    MultiSlider,
    RangeSlider,
    VectorInput,
    ColorPicker,
    StepSequencer,
    Gradient,
    Crossfader,
    EndlessEncoder,
    LedMatrix,
    Envelope,
    PolarPad,
    NavigationLink,
    Group,
    FilePicker,
    VideoTexture,
    Viewer,
}

/// <summary>
/// A binding identifies a composition child/input by stable IDs, not display names. The editor
/// resolves these IDs against the active project before accepting any remote write.
/// </summary>
public sealed class ControlSurfaceBinding
{
    public Guid CompositionChildId { get; set; }
    public Guid InputId { get; set; }

    /// <summary>
    /// Writes a single component of a vector input instead of the whole input: 0-3 select
    /// X/Y/Z/W of an InputValue&lt;Vector2/3/4&gt; and -1 (the default) writes the whole
    /// scalar input. This lets pads and sliders drive vector-typed nodes component by
    /// component.
    /// </summary>
    public int ComponentIndex { get; set; } = -1;

    [Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
    public ControlSurfaceBindingMode Mode { get; set; } = ControlSurfaceBindingMode.Continuous;

    [Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
    public ControlSurfaceResponseCurve Curve { get; set; } = ControlSurfaceResponseCurve.Linear;

    /// <summary>
    /// How the widget takes control of an input that is also driven by other sources
    /// (animation, OSC/MIDI mappings, other widgets): Latest follows every change, Catch shows
    /// the live value and only starts writing once the user's drag crosses it, Override keeps
    /// the widget in control until it is released.
    /// </summary>
    [Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
    public ControlSurfaceTakeoverMode TakeoverMode { get; set; } = ControlSurfaceTakeoverMode.Latest;

    public float Minimum { get; set; }
    public float Maximum { get; set; } = 1;

    /// <summary>Zero means continuous; otherwise values are quantized to this positive interval.</summary>
    public float Step { get; set; }

    /// <summary>
    /// Mirrors the relationship between the widget position and the bound parameter: dragging a
    /// widget toward its maximum drives the parameter toward its minimum, and composition feedback
    /// is mirrored back into widget space. Off by default.
    /// </summary>
    public bool Invert { get; set; }

    /// <summary>
    /// Optional OSC address that receives this binding's value when a browser client changes it, so
    /// external software can follow the surface. The destination host and port are machine-local
    /// runtime settings, not project data; an empty value disables OSC feedback for this binding.
    /// </summary>
    public string? OscOutputAddress { get; set; }
}

[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum ControlSurfaceBindingMode
{
    Continuous,
    Momentary,
    Toggle,
    Trigger,
    ReadOnly,
}

[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum ControlSurfaceResponseCurve
{
    Linear,
    EaseIn,
    EaseOut,
    SmoothStep,
}

/// <summary>
/// How a widget takes control of an input that other sources also drive (animation, OSC/MIDI
/// mappings, other widgets): Latest takes over on every change, Catch requires the user's drag
/// to cross the live value first, Override keeps the widget in control until released.
/// </summary>
[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum ControlSurfaceTakeoverMode
{
    Latest,
    Catch,
    Override,
}
