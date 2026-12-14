using T3.Core.Settings.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceLayoutValidatorTests
{
    [Fact]
    public void Validate_AcceptsResponsiveLayoutWithBoundFader()
    {
        var issues = ControlSurfaceLayoutValidator.Validate(CreateValidLayout());

        Assert.Empty(issues);
    }

    [Fact]
    public void Validate_RejectsUnknownSchemaVersion()
    {
        var layout = CreateValidLayout();
        layout.SchemaVersion++;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.schemaVersion");
    }

    [Fact]
    public void Validate_RejectsControlOutsideGrid()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].X = 11;
        layout.Pages[0].Controls[0].Width = 2;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0]");
    }

    [Fact]
    public void Validate_RejectsDuplicateIdentifiers()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Id = layout.Pages[0].Id;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].id");
    }

    [Fact]
    public void Validate_RequiresBindingsForInteractiveControls()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Binding = null;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].binding");
    }

    [Fact]
    public void Validate_AllowsUnboundStaticLabel()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Type = ControlSurfaceControlType.Label;
        layout.Pages[0].Controls[0].Binding = null;

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Theory]
    [InlineData(ControlSurfaceControlType.Header)]
    [InlineData(ControlSurfaceControlType.Separator)]
    public void Validate_AllowsUnboundLayoutOnlyWidgets(ControlSurfaceControlType type)
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Type = type;
        layout.Pages[0].Controls[0].Binding = null;

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_GraphRequiresReadOnlyBinding()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Type = ControlSurfaceControlType.Graph;
        layout.Pages[0].Controls[0].Binding!.Mode = ControlSurfaceBindingMode.Continuous;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].binding.mode");

        layout.Pages[0].Controls[0].Binding!.Mode = ControlSurfaceBindingMode.ReadOnly;

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_RadioGroupValidatesOptionsLikeSelector()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Type = ControlSurfaceControlType.RadioGroup;
        layout.Pages[0].Controls[0].Options =
        [
            new ControlSurfaceSelectorOption { Label = "Low", Value = 0 },
            new ControlSurfaceSelectorOption { Label = "High", Value = 0 },
        ];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].options[1].value");

        layout.Pages[0].Controls[0].Options[1].Value = 1;

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_RangeSliderRequiresBothSlots()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.RangeSlider;
        control.Binding = null;
        control.Channels = [new ControlSurfaceChannel { Label = "Min", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) }];

        var issues = ControlSurfaceLayoutValidator.Validate(layout);
        Assert.Contains(issues, issue => issue.Path == "$.pages[0].controls[0].channels"
                                         && issue.Message.Contains("exactly 2 channel slots"));

        control.Channels.Add(new ControlSurfaceChannel { Label = "Max", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) });

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_VectorInputAcceptsBetweenTwoAndFourSlots()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.VectorInput;
        control.Binding = null;
        control.Channels =
        [
            new ControlSurfaceChannel { Label = "X", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
            new ControlSurfaceChannel { Label = "Y", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
        ];

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));

        control.Channels.Add(new ControlSurfaceChannel { Label = "Z", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) });
        control.Channels.Add(new ControlSurfaceChannel { Label = "W", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) });

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));

        control.Channels.Add(new ControlSurfaceChannel { Label = "V", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) });

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].channels"
                                 && issue.Message.Contains("between 2 and 4 channel slots"));
    }

    [Fact]
    public void Validate_ColorPickerRequiresFourSlots()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.ColorPicker;
        control.Binding = null;
        control.Channels =
        [
            new ControlSurfaceChannel { Label = "R", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
            new ControlSurfaceChannel { Label = "G", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
            new ControlSurfaceChannel { Label = "B", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
        ];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].channels"
                                 && issue.Message.Contains("exactly 4 channel slots"));

        control.Channels.Add(new ControlSurfaceChannel { Label = "A", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) });

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_RejectsNonFiniteOrInvertedBindingRange()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Binding!.Minimum = float.NaN;
        layout.Pages[0].Controls[0].Binding!.Maximum = -1;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].binding");
    }

    [Fact]
    public void Validate_RejectsOscFeedbackAddressWithoutLeadingSlash()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Binding!.OscOutputAddress = "mixer/fader";

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].binding.oscOutputAddress");
    }

    [Fact]
    public void Validate_AcceptsOscFeedbackAddress()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Binding!.OscOutputAddress = "/mixer/fader";

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_RejectsIncompatibleBindingMode()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Binding!.Mode = ControlSurfaceBindingMode.Trigger;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].binding.mode");
    }

    [Fact]
    public void Validate_RequiresBothBindingsForXYPad()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.XYPad;
        control.XBinding = control.Binding;
        control.Binding = null;

        var issues = ControlSurfaceLayoutValidator.Validate(layout);

        Assert.Contains(issues, issue => issue.Path == "$.pages[0].controls[0].yBinding");
    }

    [Fact]
    public void Validate_AcceptsXYPadWithTwoContinuousBindings()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.XYPad;
        control.XBinding = control.Binding;
        control.YBinding = new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Minimum = -1,
            Maximum = 1,
            Mode = ControlSurfaceBindingMode.Continuous,
        };
        control.Binding = null;

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_RejectsUnsupportedResponseCurve()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Binding!.Curve = (ControlSurfaceResponseCurve)999;

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].binding.curve");
    }

    [Fact]
    public void Validate_RejectsDuplicateSelectorValues()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Selector;
        control.Options =
        [
            new ControlSurfaceSelectorOption { Label = "Low", Value = 0 },
            new ControlSurfaceSelectorOption { Label = "High", Value = 0 },
        ];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].options[1].value");
    }

    [Fact]
    public void Validate_RejectsSelectorOptionOutsideBindingRange()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Selector;
        control.Options = [new ControlSurfaceSelectorOption { Label = "Beyond", Value = 2 }];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].options[0].value");
    }

    [Fact]
    public void Validate_AcceptsMultiSliderWithContinuousChannels()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.MultiSlider;
        control.Binding = null;
        control.Channels =
        [
            new ControlSurfaceChannel
            {
                Label = "Red",
                Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous),
            },
            new ControlSurfaceChannel
            {
                Label = "Green",
                Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous),
            },
        ];

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_AcceptsPadsWithMomentaryAndToggleChannels()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Pads;
        control.Binding = null;
        control.Channels =
        [
            new ControlSurfaceChannel { Label = "Cue 1", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Momentary) },
            new ControlSurfaceChannel { Label = "Cue 2", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Toggle) },
        ];

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Fact]
    public void Validate_RejectsCompositeControlWithScalarBinding()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Pads;

        var issues = ControlSurfaceLayoutValidator.Validate(layout);

        Assert.Contains(issues, issue => issue.Path == "$.pages[0].controls[0].binding");
        Assert.Contains(issues, issue => issue.Path == "$.pages[0].controls[0].channels");
    }

    [Fact]
    public void Validate_RejectsIncompatibleChannelMode()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.MultiSlider;
        control.Binding = null;
        control.Channels = [new ControlSurfaceChannel { Label = "Level", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Trigger) }];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].channels[0].binding.mode");
    }

    [Fact]
    public void Validate_RejectsDuplicateChannelLabels()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.MultiSlider;
        control.Binding = null;
        control.Channels =
        [
            new ControlSurfaceChannel { Label = "Level", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
            new ControlSurfaceChannel { Label = "Level", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
        ];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].channels[1].label");
    }

    [Fact]
    public void Validate_RejectsChannelsOnScalarControl()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Channels =
        [
            new ControlSurfaceChannel { Label = "Extra", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Continuous) },
        ];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].channels");
    }

    [Fact]
    public void Validate_RejectsCompositeControlOutsideGrid()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.Type = ControlSurfaceControlType.Pads;
        control.Binding = null;
        control.Width = 13;
        control.Height = 1;
        control.Channels = [new ControlSurfaceChannel { Label = "A", Binding = CreateChannelBinding(ControlSurfaceBindingMode.Momentary) }];

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0]");
    }

    [Fact]
    public void Validate_AcceptsFreePlacementOutsideTheGrid()
    {
        var layout = CreateValidLayout();
        var control = layout.Pages[0].Controls[0];
        control.X = 40;
        control.Y = 30;
        control.Bounds = new ControlSurfaceBounds { X = 0.1f, Y = 0.2f, Width = 0.3f, Height = 0.25f };

        Assert.Empty(ControlSurfaceLayoutValidator.Validate(layout));
    }

    [Theory]
    [InlineData(0.8f, 0.1f, 0.4f, 0.2f)]
    [InlineData(0.1f, 0.9f, 0.2f, 0.3f)]
    [InlineData(-0.1f, 0f, 0.2f, 0.2f)]
    public void Validate_RejectsFreePlacementOutsideThePage(float x, float y, float width, float height)
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Bounds = new ControlSurfaceBounds { X = x, Y = y, Width = width, Height = height };

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].bounds");
    }

    [Theory]
    [InlineData(0f, 0.2f)]
    [InlineData(0.2f, 0f)]
    [InlineData(-0.2f, 0.2f)]
    public void Validate_RejectsFreePlacementWithoutPositiveSize(float width, float height)
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Bounds = new ControlSurfaceBounds { Width = width, Height = height };

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].bounds");
    }

    [Fact]
    public void Validate_RejectsNonFiniteFreePlacement()
    {
        var layout = CreateValidLayout();
        layout.Pages[0].Controls[0].Bounds = new ControlSurfaceBounds { X = float.NaN, Width = 0.2f, Height = 0.2f };

        Assert.Contains(ControlSurfaceLayoutValidator.Validate(layout),
                        issue => issue.Path == "$.pages[0].controls[0].bounds");
    }

    private static ControlSurfaceBinding CreateChannelBinding(ControlSurfaceBindingMode mode)
    {
        return new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Minimum = 0,
            Maximum = 1,
            Mode = mode,
        };
    }

    private static ControlSurfaceLayout CreateValidLayout()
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
                            X = 0,
                            Y = 0,
                            Width = 2,
                            Height = 6,
                            Binding = new ControlSurfaceBinding
                            {
                                CompositionChildId = Guid.NewGuid(),
                                InputId = Guid.NewGuid(),
                                Minimum = 0,
                                Maximum = 1,
                                Mode = ControlSurfaceBindingMode.Continuous,
                            },
                        },
                    ],
                },
            ],
        };
    }
}
