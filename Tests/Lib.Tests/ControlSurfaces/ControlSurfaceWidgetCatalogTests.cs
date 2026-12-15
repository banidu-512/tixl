#nullable enable
using System;
using System.Linq;
using T3.Core.Settings.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

/// <summary>
/// Table-driven checks that run against every widget type in the catalog: each type must have a
/// complete descriptor, a control built purely from descriptor defaults must validate cleanly, and
/// binding modes outside the descriptor's allowed set must be rejected. Adding an enum value
/// automatically pulls it into all three checks.
/// </summary>
public sealed class ControlSurfaceWidgetCatalogTests
{
    public static TheoryData<ControlSurfaceControlType> Types { get; } = CreateTypes();

    [Theory]
    [MemberData(nameof(Types))]
    public void DescriptorIsComplete(ControlSurfaceControlType type)
    {
        var info = ControlSurfaceWidgetInfo.Get(type);

        Assert.False(string.IsNullOrWhiteSpace(info.DisplayName));
        Assert.True(info.MinComponents >= 0, $"{type}: MinComponents must not be negative.");
        Assert.True(info.MaxComponents >= info.MinComponents, $"{type}: MaxComponents must not be below MinComponents.");
        Assert.InRange(info.DefaultComponents, info.MinComponents, info.MaxComponents);
        Assert.InRange(info.DefaultColumns, 1, ControlSurfaceLayoutValidator.MaximumGridSize);
        Assert.InRange(info.DefaultRows, 1, ControlSurfaceLayoutValidator.MaximumGridSize);
        Assert.NotEmpty(info.AllowedModes);

        if (info.Shape == ControlSurfaceComponentShape.FixedSlots)
        {
            Assert.True(info.MinComponents >= 2, $"{type}: fixed slots start at two components.");
            // Labels are optional (VectorInput has none); when present they cover every slot.
            Assert.True(info.SlotLabels == null || info.SlotLabels.Length == info.MaxComponents,
                        $"{type}: slot labels must cover every slot.");
        }

        if (info.Shape == ControlSurfaceComponentShape.ChannelList)
            Assert.Equal(ControlSurfaceLayoutValidator.MaximumChannels, info.MaxComponents);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void DefaultControlValidates(ControlSurfaceControlType type)
    {
        var layout = MakeLayout(type, ControlSurfaceWidgetInfo.Get(type).AllowedModes[0]);

        var issues = ControlSurfaceLayoutValidator.Validate(layout);

        Assert.True(issues.Count == 0,
                    $"{type}: default descriptor control must validate: {Describe(issues)}");
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void BindingModesOutsideAllowedSetAreRejected(ControlSurfaceControlType type)
    {
        var info = ControlSurfaceWidgetInfo.Get(type);
        if (info.Shape == ControlSurfaceComponentShape.None)
            return; // display-only widgets carry no bindings; covered by DisplayOnlyBindingRules

        foreach (var mode in Enum.GetValues<ControlSurfaceBindingMode>())
        {
            var issues = ControlSurfaceLayoutValidator.Validate(MakeLayout(type, mode));

            Assert.Equal(info.AllowedModes.Contains(mode), issues.Count == 0);
        }
    }

    [Fact]
    public void DisplayOnlyBindingRules()
    {
        // A read-only binding is the only allowed binding on display-only widgets...
        var readOnly = MakeLayout(ControlSurfaceControlType.Label, ControlSurfaceBindingMode.ReadOnly);
        readOnly.Pages[0].Controls[0].Binding = MakeBinding(ControlSurfaceBindingMode.ReadOnly);
        Assert.Empty(ControlSurfaceLayoutValidator.Validate(readOnly));

        // ...anything else is rejected.
        var continuous = MakeLayout(ControlSurfaceControlType.Label, ControlSurfaceBindingMode.Continuous);
        continuous.Pages[0].Controls[0].Binding = MakeBinding(ControlSurfaceBindingMode.Continuous);
        Assert.NotEmpty(ControlSurfaceLayoutValidator.Validate(continuous));
    }

    private static TheoryData<ControlSurfaceControlType> CreateTypes()
    {
        var data = new TheoryData<ControlSurfaceControlType>();
        foreach (var value in Enum.GetValues<ControlSurfaceControlType>())
            data.Add(value);

        return data;
    }

    /// <summary>
    /// Builds the smallest valid layout for a widget type: one control sized and populated purely
    /// from the type's descriptor (default size, default channel count, slot labels where
    /// declared), bound with the given mode. Only the binding modes vary between calls.
    /// </summary>
    private static ControlSurfaceLayout MakeLayout(ControlSurfaceControlType type, ControlSurfaceBindingMode mode)
    {
        var info = ControlSurfaceWidgetInfo.Get(type);
        var control = new ControlSurfaceControl
        {
            Type = type,
            Label = info.DisplayName,
            Width = info.DefaultColumns,
            Height = info.DefaultRows,
        };

        switch (info.Shape)
        {
            case ControlSurfaceComponentShape.None:
                break;

            case ControlSurfaceComponentShape.Texture:
                // Texture views carry the same optional read-only binding rules as display-only widgets.
                control.Binding = MakeBinding(mode);
                break;

            case ControlSurfaceComponentShape.Scalar:
                control.Binding = MakeBinding(mode);
                break;

            case ControlSurfaceComponentShape.Axes:
                control.XBinding = MakeBinding(mode);
                control.YBinding = MakeBinding(mode);
                break;

            case ControlSurfaceComponentShape.Gradient:
                // Gradient widgets bind one gradient parameter (no channels).
                control.Binding = MakeBinding(mode);
                break;

            case ControlSurfaceComponentShape.FixedSlots:
                for (var index = 0; index < info.MaxComponents; index++)
                {
                    control.Channels.Add(new ControlSurfaceChannel
                                         {
                                             Label = info.SlotLabels?[index] ?? $"Slot {index + 1}",
                                             Binding = MakeBinding(mode),
                                         });
                }

                break;

            case ControlSurfaceComponentShape.ChannelList:
                for (var index = 0; index < info.DefaultComponents; index++)
                {
                    control.Channels.Add(new ControlSurfaceChannel
                                         {
                                             Label = $"Channel {index + 1}",
                                             Binding = MakeBinding(mode),
                                         });
                }

                break;
        }

        if (info.UsesOptions)
        {
            control.Options.Add(new ControlSurfaceSelectorOption { Label = "Off", Value = 0 });
            control.Options.Add(new ControlSurfaceSelectorOption { Label = "On", Value = 1 });
        }

        return new ControlSurfaceLayout
        {
            Pages =
            [
                new ControlSurfacePage
                {
                    GridColumns = Math.Max(1, info.DefaultColumns),
                    GridRows = Math.Max(1, info.DefaultRows),
                    Controls = [control],
                },
            ],
        };
    }

    private static ControlSurfaceBinding MakeBinding(ControlSurfaceBindingMode mode) => new()
    {
        CompositionChildId = Guid.NewGuid(),
        InputId = Guid.NewGuid(),
        Mode = mode,
        Minimum = 0,
        Maximum = 1,
    };

    private static string Describe(System.Collections.Generic.IReadOnlyList<ControlSurfaceValidationIssue> issues)
        => string.Join("; ", issues.Select(issue => $"{issue.Path}: {issue.Message}"));
}
