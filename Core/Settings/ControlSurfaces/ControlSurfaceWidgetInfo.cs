#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace T3.Core.Settings.ControlSurfaces;

/// <summary>
/// How a widget type carries values. The shape decides which binding fields are valid and how the
/// dashboard and the value router treat the control.
/// </summary>
public enum ControlSurfaceComponentShape
{
    /// <summary>Display-only; a binding is optional and must be read-only when present.</summary>
    None,

    /// <summary>Read-only view of one texture composition binding (video texture).</summary>
    Texture,

    /// <summary>One scalar composition binding.</summary>
    Scalar,

    /// <summary>Separate X and Y axis bindings (XY pad).</summary>
    Axes,

    /// <summary>
    /// A fixed number of channel slots with predefined labels (a range slider's Min/Max, a color
    /// picker's R/G/B/A). Each slot is an independent composition binding.
    /// </summary>
    FixedSlots,

    /// <summary>A user-managed list of channels (pad grids, multi-sliders).</summary>
    ChannelList,

    /// <summary>
    /// One editable color gradient bound to a gradient parameter. Stops, colors and interpolation
    /// live in the bound input; the widget edits them in place (no per-channel bindings).
    /// </summary>
    Gradient,
}

/// <summary>
/// Static description of one dashboard widget type: its component shape, allowed binding modes,
/// default size, and editor copy. The validator, the value router, and the layout editor all derive
/// their per-widget behavior from this table, so adding a widget type is one enum value plus one
/// entry here (plus the dashboard renderer).
/// </summary>
public sealed record ControlSurfaceWidgetInfo(ControlSurfaceControlType Type,
                                              string DisplayName,
                                              string Tooltip,
                                              ControlSurfaceComponentShape Shape,
                                              int MinComponents,
                                              int MaxComponents,
                                              int DefaultComponents,
                                              string[]? SlotLabels,
                                              int DefaultColumns,
                                              int DefaultRows,
                                              bool IsReadOnly,
                                              bool UsesOptions,
                                              IReadOnlyList<ControlSurfaceBindingMode> AllowedModes)
{
    private static readonly ControlSurfaceWidgetInfo[] Items =
        [
            new(ControlSurfaceControlType.Fader,
                "Fader",
                "Linear slider for continuous parameters.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                3, 2,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Knob,
                "Knob",
                "Rotary dial for continuous parameters.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                2, 2,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Button,
                "Button",
                "Presses a bound parameter; momentary, latched, or fire-once.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                2, 1,
                false, false,
                [ControlSurfaceBindingMode.Momentary,
                 ControlSurfaceBindingMode.Toggle,
                 ControlSurfaceBindingMode.Trigger,
                 ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Toggle,
                "Toggle",
                "Switches a bound parameter on and off.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                2, 2,
                false, false,
                [ControlSurfaceBindingMode.Toggle, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.XYPad,
                "XY Pad",
                "Two-dimensional pad driving two parameters at once.",
                ControlSurfaceComponentShape.Axes,
                2, 2, 2, null,
                3, 3,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Selector,
                "Selector",
                "Dropdown that picks one of several predefined values.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                3, 2,
                false, true,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.RadioGroup,
                "Radio Group",
                "Segmented buttons that pick one of several predefined values.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                4, 1,
                false, true,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.NumberField,
                "Number Field",
                "Numeric readout with drag-to-scrub editing.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                2, 1,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Timeline,
                "Timeline",
                "Scrubber for time parameters, shown as minutes:seconds.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                6, 1,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Graph,
                "Graph",
                "Read-only history graph of the bound value over time.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                3, 2,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Label,
                "Label",
                "Static text for annotations.",
                ControlSurfaceComponentShape.None,
                0, 0, 0, null,
                3, 1,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Header,
                "Header",
                "Section heading that groups the widgets below it.",
                ControlSurfaceComponentShape.None,
                0, 0, 0, null,
                6, 1,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Separator,
                "Separator",
                "Horizontal divider between widget groups.",
                ControlSurfaceComponentShape.None,
                0, 0, 0, null,
                6, 1,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Meter,
                "Meter",
                "Read-only level display for signal or audio values.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                2, 2,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Pads,
                "Pads",
                "Grid of independently bound pad buttons.",
                ControlSurfaceComponentShape.ChannelList,
                1, ControlSurfaceLayoutValidator.MaximumChannels, 4, null,
                4, 4,
                false, false,
                [ControlSurfaceBindingMode.Momentary,
                 ControlSurfaceBindingMode.Toggle,
                 ControlSurfaceBindingMode.Trigger,
                 ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.MultiSlider,
                "Multi Slider",
                "Stacked faders, one per bound channel.",
                ControlSurfaceComponentShape.ChannelList,
                1, ControlSurfaceLayoutValidator.MaximumChannels, 4, null,
                3, 4,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.RangeSlider,
                "Range Slider",
                "Two thumbs that drive two parameters, such as a range's minimum and maximum.",
                ControlSurfaceComponentShape.FixedSlots,
                2, 2, 2, ["Min", "Max"],
                3, 2,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.VectorInput,
                "Vector Input",
                "Stacked faders that drive the components of a vector parameter.",
                ControlSurfaceComponentShape.FixedSlots,
                2, 4, 3, null,
                2, 3,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.ColorPicker,
                "Color Picker",
                "Four faders that drive red, green, blue and alpha parameters.",
                ControlSurfaceComponentShape.FixedSlots,
                4, 4, 4, ["R", "G", "B", "A"],
                2, 4,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.StepSequencer,
                "Step Sequencer",
                "A row of steps, each with its own bound level. Click or drag a step to change it.",
                ControlSurfaceComponentShape.ChannelList,
                1, ControlSurfaceLayoutValidator.MaximumChannels, 8, null,
                8, 2,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Gradient,
                "Gradient",
                "Editable color gradient bound to a gradient parameter: drag stops, click the bar to add one, pick colors - like the gradient editor in the graph.",
                ControlSurfaceComponentShape.Gradient,
                0, 0, 0, null,
                4, 2,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Crossfader,
                "Crossfader",
                "A wide A/B fader for blending between two ends of a parameter.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                6, 1,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.EndlessEncoder,
                "Endless Encoder",
                "Relative rotary encoder: each turn nudges the bound value by the step amount instead of jumping to a position.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                2, 2,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.LedMatrix,
                "LED Matrix",
                "Read-only grid of indicator lamps, one per bound channel, lit by each value.",
                ControlSurfaceComponentShape.ChannelList,
                1, ControlSurfaceLayoutValidator.MaximumChannels, 8, null,
                4, 4,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Envelope,
                "Envelope",
                "ADSR-style envelope with four draggable points driving four bound parameters (attack, decay, sustain, release).",
                ControlSurfaceComponentShape.FixedSlots,
                4, 4, 4, ["Attack", "Decay", "Sustain", "Release"],
                3, 3,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.PolarPad,
                "Polar Pad",
                "Radial pad driving two parameters: radius and angle (one full turn).",
                ControlSurfaceComponentShape.Axes,
                2, 2, 2, null,
                3, 3,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.NavigationLink,
                "Navigation Link",
                "Button that jumps to another page by name or opens an http(s) URL.",
                ControlSurfaceComponentShape.None,
                0, 0, 0, null,
                2, 1,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Group,
                "Group",
                "Visual panel that groups widgets placed on top of it.",
                ControlSurfaceComponentShape.None,
                0, 0, 0, null,
                6, 4,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.FilePicker,
                "File Picker",
                "Shows and sets a string file-path parameter. Browse in the editor or type a path in the browser.",
                ControlSurfaceComponentShape.Scalar,
                1, 1, 1, null,
                3, 1,
                false, false,
                [ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.VideoTexture,
                "Video Texture",
                "Shows a texture input live: connect a render or video output in the graph. Display-only.",
                ControlSurfaceComponentShape.Texture,
                1, 1, 1, null,
                3, 2,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),

            new(ControlSurfaceControlType.Viewer,
                "Viewer",
                "Shows an operator's output like the output view: drag to orbit the op's camera, wheel to zoom, right-drag to pan. Display-only.",
                ControlSurfaceComponentShape.Texture,
                1, 1, 1, null,
                4, 3,
                true, false,
                [ControlSurfaceBindingMode.ReadOnly]),
        ];

    public static IReadOnlyDictionary<ControlSurfaceControlType, ControlSurfaceWidgetInfo> All { get; } =
        CreateIndex();

    /// <summary>Looks up the descriptor for a defined widget type. Throws for undefined enum values.</summary>
    public static ControlSurfaceWidgetInfo Get(ControlSurfaceControlType type)
    {
        if (!All.TryGetValue(type, out var info))
            throw new ArgumentOutOfRangeException(nameof(type), type, "Widget type is not supported.");

        return info;
    }

    /// <summary>
    /// Lookup that tolerates undefined enum values (deserialized project data may predate or
    /// postdate this build), so validation can report the problem instead of crashing.
    /// </summary>
    public static bool TryGet(ControlSurfaceControlType type, [NotNullWhen(true)] out ControlSurfaceWidgetInfo? info)
    {
        return All.TryGetValue(type, out info);
    }

    private static IReadOnlyDictionary<ControlSurfaceControlType, ControlSurfaceWidgetInfo> CreateIndex()
    {
        var index = new Dictionary<ControlSurfaceControlType, ControlSurfaceWidgetInfo>(Items.Length);
        foreach (var item in Items)
            index.Add(item.Type, item);

        return index;
    }
}
