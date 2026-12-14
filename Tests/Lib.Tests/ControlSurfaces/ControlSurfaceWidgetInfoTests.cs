#nullable enable
using System;
using System.Linq;
using T3.Core.Settings.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceWidgetInfoTests
{
    [Fact]
    public void EveryWidgetTypeHasADescriptorEntry()
    {
        var definedTypes = Enum.GetValues<ControlSurfaceControlType>();

        Assert.NotEmpty(definedTypes);
        foreach (var type in definedTypes)
        {
            Assert.True(ControlSurfaceWidgetInfo.TryGet(type, out _), $"{type} has no descriptor entry.");
            Assert.Equal(type, ControlSurfaceWidgetInfo.Get(type).Type);
        }

        Assert.Equal(definedTypes.Length, ControlSurfaceWidgetInfo.All.Count);
    }

    [Fact]
    public void DescriptorsAreInternallyConsistent()
    {
        foreach (var info in ControlSurfaceWidgetInfo.All.Values)
        {
            Assert.False(string.IsNullOrWhiteSpace(info.DisplayName), $"{info.Type} needs a display name.");
            Assert.False(string.IsNullOrWhiteSpace(info.Tooltip), $"{info.Type} needs a tooltip.");
            Assert.True(info.DefaultColumns > 0, $"{info.Type} needs a positive default width.");
            Assert.True(info.DefaultRows > 0, $"{info.Type} needs a positive default height.");

            Assert.InRange(info.DefaultComponents, Math.Max(info.MinComponents, 0), info.MaxComponents);
            Assert.True(info.MinComponents <= info.MaxComponents, $"{info.Type} has an inverted component range.");

            if (info.Shape == ControlSurfaceComponentShape.FixedSlots)
            {
                if (info.MinComponents == info.MaxComponents)
                {
                    Assert.NotNull(info.SlotLabels);
                    Assert.Equal(info.MinComponents, info.SlotLabels!.Length);
                }
                else
                {
                    Assert.Null(info.SlotLabels);
                    Assert.True(info.MinComponents >= 2, $"{info.Type} needs at least two slots.");
                    Assert.True(info.MaxComponents <= ControlSurfaceLayoutValidator.MaximumChannels,
                                $"{info.Type} exceeds the validator channel cap.");
                }
            }
            else
            {
                Assert.Null(info.SlotLabels);
            }

            if (info.Shape == ControlSurfaceComponentShape.ChannelList)
                Assert.True(info.MaxComponents <= ControlSurfaceLayoutValidator.MaximumChannels,
                            $"{info.Type} exceeds the validator channel cap.");

            Assert.NotEmpty(info.AllowedModes);
            foreach (var mode in info.AllowedModes)
                Assert.True(Enum.IsDefined(mode), $"{info.Type} allows undefined mode {mode}.");
        }
    }

    [Fact]
    public void Read_onlyWidgetsDeclareNoWritableModes()
    {
        Assert.True(ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Meter).IsReadOnly);
        var meterModes = ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Meter).AllowedModes;
        Assert.Single(meterModes);
        Assert.Equal(ControlSurfaceBindingMode.ReadOnly, meterModes[0]);
    }

    [Fact]
    public void LegacyModeCompatibilityRulesSurviveTheDescriptorTable()
    {
        // Spot-checks pinning the pre-descriptor validator behavior for existing widgets.
        Assert.Contains(ControlSurfaceBindingMode.Continuous,
                        ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Fader).AllowedModes);
        Assert.DoesNotContain(ControlSurfaceBindingMode.Toggle,
                              ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Fader).AllowedModes);

        Assert.Contains(ControlSurfaceBindingMode.Toggle,
                        ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Toggle).AllowedModes);
        Assert.DoesNotContain(ControlSurfaceBindingMode.Continuous,
                              ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Toggle).AllowedModes);

        var buttonModes = ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Button).AllowedModes;
        Assert.Contains(ControlSurfaceBindingMode.Momentary, buttonModes);
        Assert.Contains(ControlSurfaceBindingMode.Trigger, buttonModes);
        Assert.DoesNotContain(ControlSurfaceBindingMode.Continuous, buttonModes);

        Assert.Equal(ControlSurfaceComponentShape.Axes,
                     ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.XYPad).Shape);
        Assert.Equal(ControlSurfaceComponentShape.ChannelList,
                     ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Pads).Shape);
        Assert.True(ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Selector).UsesOptions);
        Assert.True(ControlSurfaceWidgetInfo.Get(ControlSurfaceControlType.Label).IsReadOnly);
    }

    [Fact]
    public void GetThrowsForUndefinedTypes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ControlSurfaceWidgetInfo.Get((ControlSurfaceControlType)9999));
    }
}
