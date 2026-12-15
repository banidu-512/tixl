#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace T3.Core.Settings.ControlSurfaces;

public sealed record ControlSurfaceValidationIssue(string Path, string Message);

/// <summary>Validates layout data before it is saved or exposed to a remote client.</summary>
public static class ControlSurfaceLayoutValidator
{
    public const int MaximumGridSize = 64;
    public const int MaximumChannels = 256;

    public static IReadOnlyList<ControlSurfaceValidationIssue> Validate(ControlSurfaceLayout? layout)
    {
        var issues = new List<ControlSurfaceValidationIssue>();
        if (layout == null)
        {
            issues.Add(new ControlSurfaceValidationIssue("$", "Layout is missing."));
            return issues;
        }

        if (layout.SchemaVersion != ControlSurfaceLayout.CurrentSchemaVersion)
            Add(issues, "$.schemaVersion", $"Unsupported schema version {layout.SchemaVersion}.");

        var ids = new HashSet<Guid>();
        AddId(issues, ids, layout.Id, "$.id");

        if (string.IsNullOrWhiteSpace(layout.Name))
            Add(issues, "$.name", "Layout name is required.");

        if (layout.Pages == null || layout.Pages.Count == 0)
        {
            Add(issues, "$.pages", "At least one page is required.");
            return issues;
        }

        var pageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var pageIndex = 0; pageIndex < layout.Pages.Count; pageIndex++)
        {
            var page = layout.Pages[pageIndex];
            var pagePath = $"$.pages[{pageIndex}]";
            if (page == null)
            {
                Add(issues, pagePath, "Page is missing.");
                continue;
            }

            AddId(issues, ids, page.Id, $"{pagePath}.id");
            if (string.IsNullOrWhiteSpace(page.Name))
                Add(issues, $"{pagePath}.name", "Page name is required.");
            else if (!pageNames.Add(page.Name.Trim()))
                Add(issues, $"{pagePath}.name", "Page names must be unique within a layout.");

            if (page.GridColumns is < 1 or > MaximumGridSize)
                Add(issues, $"{pagePath}.gridColumns", $"Grid columns must be between 1 and {MaximumGridSize}.");
            if (page.GridRows is < 1 or > MaximumGridSize)
                Add(issues, $"{pagePath}.gridRows", $"Grid rows must be between 1 and {MaximumGridSize}.");

            if (page.Controls == null)
            {
                Add(issues, $"{pagePath}.controls", "Control list is missing.");
                continue;
            }

            for (var controlIndex = 0; controlIndex < page.Controls.Count; controlIndex++)
            {
                var control = page.Controls[controlIndex];
                var controlPath = $"{pagePath}.controls[{controlIndex}]";
                if (control == null)
                {
                    Add(issues, controlPath, "Control is missing.");
                    continue;
                }

                AddId(issues, ids, control.Id, $"{controlPath}.id");
                if (string.IsNullOrWhiteSpace(control.Label))
                    Add(issues, $"{controlPath}.label", "Control label is required.");

                if (!Enum.IsDefined(control.Type))
                    Add(issues, $"{controlPath}.type", "Control type is not supported.");

                if (control.Bounds is { } bounds)
                {
                    ValidateBounds(bounds, $"{controlPath}.bounds", issues);
                }
                else if (control.X < 0 || control.Y < 0 || control.Width <= 0 || control.Height <= 0
                         || page.GridColumns is < 1 or > MaximumGridSize
                         || page.GridRows is < 1 or > MaximumGridSize
                         || control.X + control.Width > page.GridColumns
                         || control.Y + control.Height > page.GridRows)
                {
                    Add(issues, controlPath, "Control bounds must fit inside the page grid.");
                }

                if (control.Columns is < 1 or > 32)
                    Add(issues, $"{controlPath}.columns", "Columns must be between 1 and 32.");

                // Per-widget rules come from the descriptor table; unknown (deserialized) types fall
                // back to the scalar rules so validation reports problems instead of crashing.
                ControlSurfaceWidgetInfo.TryGet(control.Type, out var widgetInfo);
                switch (widgetInfo?.Shape)
                {
                    case ControlSurfaceComponentShape.Gradient:
                    {
                        // Gradient widgets bind one gradient parameter. Two channels are tolerated
                        // as the legacy two-thumb form so existing layouts keep loading.
                        if (control.Binding != null)
                            ValidateBinding(control.Binding, control.Type, $"{controlPath}.binding", issues);
                        if (control.XBinding != null || control.YBinding != null)
                            Add(issues, controlPath, "Only XY pads may define axis bindings.");
                        if (control.Options is { Count: > 0 })
                            Add(issues, $"{controlPath}.options", "Only selector controls may define options.");
                        if (control.Channels is { Count: not 0 and not 2 })
                            Add(issues, $"{controlPath}.channels", "Gradient controls define no channels (two are tolerated for older layouts).");
                        break;
                    }

                    case ControlSurfaceComponentShape.ChannelList:
                        ValidateCompositeControl(control, controlPath, issues);
                        break;

                    case ControlSurfaceComponentShape.Axes:
                    {
                        if (control.Binding != null)
                            Add(issues, $"{controlPath}.binding", "XY pads use separate X and Y bindings.");
                        if (control.XBinding == null)
                            Add(issues, $"{controlPath}.xBinding", "An X-axis composition binding is required.");
                        if (control.YBinding == null)
                            Add(issues, $"{controlPath}.yBinding", "A Y-axis composition binding is required.");
                        if (control.XBinding != null)
                            ValidateBinding(control.XBinding, ControlSurfaceControlType.XYPad, $"{controlPath}.xBinding", issues);
                        if (control.YBinding != null)
                            ValidateBinding(control.YBinding, ControlSurfaceControlType.XYPad, $"{controlPath}.yBinding", issues);
                        if (control.Channels is { Count: > 0 })
                            Add(issues, $"{controlPath}.channels", "Only pads and multi-sliders may define channels.");
                        break;
                    }

                    case ControlSurfaceComponentShape.None:
                    case ControlSurfaceComponentShape.Texture:
                    {
                        // Display-only widgets need no binding; one present must still be read-only.
                        if (control.Binding != null)
                            ValidateBinding(control.Binding, control.Type, $"{controlPath}.binding", issues);
                        if (control.XBinding != null || control.YBinding != null)
                            Add(issues, controlPath, "Only XY pads may define axis bindings.");
                        if (control.Channels is { Count: > 0 })
                            Add(issues, $"{controlPath}.channels", "Only pads and multi-sliders may define channels.");
                        if (control.Options is { Count: > 0 })
                            Add(issues, $"{controlPath}.options", "Only selector controls may define options.");
                        break;
                    }

                    case ControlSurfaceComponentShape.FixedSlots:
                    {
                        if (control.Binding != null)
                            Add(issues, $"{controlPath}.binding", $"{widgetInfo!.DisplayName} controls use channels rather than a scalar binding.");
                        if (control.XBinding != null || control.YBinding != null)
                            Add(issues, controlPath, $"{widgetInfo!.DisplayName} controls use channels rather than axis bindings.");
                        if (control.Options is { Count: > 0 })
                            Add(issues, $"{controlPath}.options", "Only selector controls may define options.");
                        ValidateFixedSlots(control, controlPath, widgetInfo!, issues);
                        break;
                    }

                    default:
                    {
                        if (control.Type != ControlSurfaceControlType.Label && control.Binding == null)
                            Add(issues, $"{controlPath}.binding", "This control requires a composition binding.");
                        if (control.Binding != null)
                            ValidateBinding(control.Binding, control.Type, $"{controlPath}.binding", issues);
                        if (control.XBinding != null || control.YBinding != null)
                            Add(issues, controlPath, "Only XY pads may define axis bindings.");
                        if (control.Channels is { Count: > 0 })
                            Add(issues, $"{controlPath}.channels", "Only pads and multi-sliders may define channels.");

                        if (widgetInfo?.UsesOptions == true || (widgetInfo == null && control.Type == ControlSurfaceControlType.Selector))
                            ValidateSelectorOptions(control, controlPath, issues);
                        else if (control.Options is { Count: > 0 })
                            Add(issues, $"{controlPath}.options", "Only selector controls may define options.");
                        break;
                    }
                }
            }
        }

        if (layout.InputMappings == null)
        {
            Add(issues, "$.inputMappings", "Input mapping list is missing.");
            return issues;
        }

        for (var mappingIndex = 0; mappingIndex < layout.InputMappings.Count; mappingIndex++)
        {
            var mapping = layout.InputMappings[mappingIndex];
            var mappingPath = $"$.inputMappings[{mappingIndex}]";
            if (mapping == null)
            {
                Add(issues, mappingPath, "Input mapping is missing.");
                continue;
            }

            AddId(issues, ids, mapping.Id, $"{mappingPath}.id");
            if (string.IsNullOrWhiteSpace(mapping.Name))
                Add(issues, $"{mappingPath}.name", "Input mapping name is required.");
            if (!Enum.IsDefined(mapping.Protocol))
                Add(issues, $"{mappingPath}.protocol", "Input protocol is not supported.");

            if (!float.IsFinite(mapping.InputMinimum)
                || !float.IsFinite(mapping.InputMaximum)
                || mapping.InputMinimum >= mapping.InputMaximum)
                Add(issues, mappingPath, "Input range must be finite and minimum must be less than maximum.");

            switch (mapping.Protocol)
            {
                case ControlSurfaceInputProtocol.Osc:
                    if (string.IsNullOrWhiteSpace(mapping.OscAddress) || !mapping.OscAddress.StartsWith('/'))
                        Add(issues, $"{mappingPath}.oscAddress", "OSC address must start with '/'.");
                    if (mapping.OscArgumentIndex < 0)
                        Add(issues, $"{mappingPath}.oscArgumentIndex", "OSC argument index cannot be negative.");
                    break;
                case ControlSurfaceInputProtocol.Midi:
                    if (!Enum.IsDefined(mapping.MidiMessageType))
                        Add(issues, $"{mappingPath}.midiMessageType", "MIDI message type is not supported.");
                    if (mapping.MidiChannel is < 0 or > 16)
                        Add(issues, $"{mappingPath}.midiChannel", "MIDI channel must be 0 (any) or between 1 and 16.");
                    if (mapping.MidiNumber is < 0 or > 127)
                        Add(issues, $"{mappingPath}.midiNumber", "MIDI controller/note number must be between 0 and 127.");
                    break;
            }

            if (mapping.TargetBinding == null)
            {
                Add(issues, $"{mappingPath}.targetBinding", "A target composition input is required.");
                continue;
            }

            ValidateBinding(mapping.TargetBinding,
                            ControlSurfaceControlType.Fader,
                            $"{mappingPath}.targetBinding",
                            issues);
            if (mapping.TargetBinding.Mode != ControlSurfaceBindingMode.Continuous)
                Add(issues, $"{mappingPath}.targetBinding.mode", "External input routes require a continuous target binding.");
        }

        return issues;
    }

    private static void ValidateSelectorOptions(ControlSurfaceControl control,
                                                string controlPath,
                                                ICollection<ControlSurfaceValidationIssue> issues)
    {
        if (control.Options == null)
        {
            Add(issues, $"{controlPath}.options", "Selector option list is missing.");
            return;
        }

        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new HashSet<float>();
        for (var optionIndex = 0; optionIndex < control.Options.Count; optionIndex++)
        {
            var option = control.Options[optionIndex];
            var path = $"{controlPath}.options[{optionIndex}]";
            if (option == null)
            {
                Add(issues, path, "Selector option is missing.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(option.Label))
                Add(issues, $"{path}.label", "Selector option label is required.");
            else if (!labels.Add(option.Label.Trim()))
                Add(issues, $"{path}.label", "Selector option labels must be unique.");

            if (!float.IsFinite(option.Value))
            {
                Add(issues, $"{path}.value", "Selector option value must be finite.");
                continue;
            }

            if (control.Binding is { } binding
                && (option.Value < binding.Minimum || option.Value > binding.Maximum))
                Add(issues, $"{path}.value", "Selector option value must fit inside the binding range.");

            if (!values.Add(option.Value))
                Add(issues, $"{path}.value", "Selector option values must be unique.");
        }
    }

    /// <summary>
    /// Free placement is expressed as fractions of the page, so one layout keeps its proportions on
    /// every screen. Only the page edges are hard limits; the editor clamps the rest interactively.
    /// </summary>
    private static void ValidateBounds(ControlSurfaceBounds bounds,
                                       string path,
                                       ICollection<ControlSurfaceValidationIssue> issues)
    {
        if (!float.IsFinite(bounds.X) || !float.IsFinite(bounds.Y)
            || !float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height))
        {
            Add(issues, path, "Free placement must be finite.");
            return;
        }

        const float tolerance = 0.0001f;
        if (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0
            || bounds.X + bounds.Width > 1 + tolerance
            || bounds.Y + bounds.Height > 1 + tolerance)
        {
            Add(issues, path, "Free placement must fit inside the page with a positive size.");
        }
    }

    private static void ValidateCompositeControl(ControlSurfaceControl control,
                                                 string controlPath,
                                                 ICollection<ControlSurfaceValidationIssue> issues)
    {
        if (control.Binding != null)
            Add(issues, $"{controlPath}.binding", $"{control.Type} controls use channels rather than a scalar binding.");
        if (control.XBinding != null || control.YBinding != null)
            Add(issues, controlPath, $"{control.Type} controls use channels rather than axis bindings.");
        if (control.Options is { Count: > 0 })
            Add(issues, $"{controlPath}.options", "Only selector controls may define options.");

        if (control.Channels == null || control.Channels.Count == 0)
        {
            Add(issues, $"{controlPath}.channels", "At least one channel is required.");
            return;
        }

        if (control.Channels.Count > MaximumChannels)
            Add(issues, $"{controlPath}.channels", $"A control may not have more than {MaximumChannels} channels.");

        ValidateChannelEntries(control.Channels, controlPath, control.Type, issues);
    }

    /// <summary>
    /// Fixed-slot widgets (a range slider's Min/Max, a color picker's R/G/B/A) carry exactly the
    /// number of channels their descriptor declares, with labels the descriptor suggests.
    /// </summary>
    private static void ValidateFixedSlots(ControlSurfaceControl control,
                                           string controlPath,
                                           ControlSurfaceWidgetInfo widgetInfo,
                                           ICollection<ControlSurfaceValidationIssue> issues)
    {
        if (control.Channels == null || control.Channels.Count == 0)
        {
            Add(issues, $"{controlPath}.channels", $"A {widgetInfo.DisplayName} requires {SlotCountText(widgetInfo)}.");
            return;
        }

        if (control.Channels.Count < widgetInfo.MinComponents || control.Channels.Count > widgetInfo.MaxComponents)
        {
            Add(issues, $"{controlPath}.channels", $"A {widgetInfo.DisplayName} requires {SlotCountText(widgetInfo)}.");
            return;
        }

        ValidateChannelEntries(control.Channels, controlPath, control.Type, issues);
    }

    private static string SlotCountText(ControlSurfaceWidgetInfo widgetInfo)
    {
        return widgetInfo.MinComponents == widgetInfo.MaxComponents
                   ? $"exactly {widgetInfo.MinComponents} channel slots"
                   : $"between {widgetInfo.MinComponents} and {widgetInfo.MaxComponents} channel slots";
    }

    private static void ValidateChannelEntries(IReadOnlyList<ControlSurfaceChannel> channels,
                                               string controlPath,
                                               ControlSurfaceControlType controlType,
                                               ICollection<ControlSurfaceValidationIssue> issues)
    {
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var channelIndex = 0; channelIndex < channels.Count; channelIndex++)
        {
            var channel = channels[channelIndex];
            var channelPath = $"{controlPath}.channels[{channelIndex}]";
            if (channel == null)
            {
                Add(issues, channelPath, "Channel is missing.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(channel.Label))
                Add(issues, $"{channelPath}.label", "Channel label is required.");
            else if (!labels.Add(channel.Label.Trim()))
                Add(issues, $"{channelPath}.label", "Channel labels must be unique within a control.");

            if (channel.Binding == null)
            {
                Add(issues, $"{channelPath}.binding", "A channel requires a composition binding.");
                continue;
            }

            ValidateBinding(channel.Binding, controlType, $"{channelPath}.binding", issues);
        }
    }

    private static void ValidateBinding(ControlSurfaceBinding binding,
                                        ControlSurfaceControlType controlType,
                                        string bindingPath,
                                        ICollection<ControlSurfaceValidationIssue> issues)
    {
        if (binding.CompositionChildId == Guid.Empty)
            Add(issues, $"{bindingPath}.compositionChildId", "Composition child ID is required.");
        if (binding.InputId == Guid.Empty)
            Add(issues, $"{bindingPath}.inputId", "Input ID is required.");

        if (!float.IsFinite(binding.Minimum) || !float.IsFinite(binding.Maximum) || binding.Minimum > binding.Maximum)
            Add(issues, bindingPath, "Binding range must be finite and minimum must not exceed maximum.");

        if (!float.IsFinite(binding.Step) || binding.Step < 0)
            Add(issues, $"{bindingPath}.step", "Step must be zero or a finite positive value.");

        if (!string.IsNullOrWhiteSpace(binding.OscOutputAddress) && !binding.OscOutputAddress.StartsWith('/'))
            Add(issues, $"{bindingPath}.oscOutputAddress", "OSC feedback address must start with '/'.");

        if (!Enum.IsDefined(binding.Mode))
        {
            Add(issues, $"{bindingPath}.mode", "Binding mode is not supported.");
            return;
        }

        if (!Enum.IsDefined(binding.Curve))
            Add(issues, $"{bindingPath}.curve", "Response curve is not supported.");

        // Mode compatibility comes from the widget descriptor table; unknown control types keep the
        // legacy behavior of rejecting every mode.
        var modeIsCompatible = ControlSurfaceWidgetInfo.TryGet(controlType, out var widgetInfo)
                               && widgetInfo.AllowedModes.Contains(binding.Mode);

        if (!modeIsCompatible)
            Add(issues, $"{bindingPath}.mode", $"Binding mode {binding.Mode} is not valid for {controlType} controls.");
    }

    private static void AddId(ICollection<ControlSurfaceValidationIssue> issues,
                              ISet<Guid> ids,
                              Guid id,
                              string path)
    {
        if (id == Guid.Empty)
        {
            Add(issues, path, "ID is required.");
            return;
        }

        if (!ids.Add(id))
            Add(issues, path, "IDs must be unique within a layout.");
    }

    private static void Add(ICollection<ControlSurfaceValidationIssue> issues, string path, string message)
    {
        issues.Add(new ControlSurfaceValidationIssue(path, message));
    }
}
