using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using T3.Core.Compilation;
using T3.Core.Model;
using T3.Core.Operator;
using T3.Core.Settings;
using T3.Core.Settings.ControlSurfaces;
using Xunit;

namespace Core.Tests;

public sealed class CompositionSettingsControlSurfaceTests
{
    [Fact]
    public void ControlSurfaces_RoundTripThroughProjectSettings()
    {
        var original = CreateSettings();

        var restored = WriteThenRead(original);

        var layout = Assert.Single(Assert.IsType<CompositionSettings>(restored).ControlSurfaces);
        Assert.Equal("Live Controls", layout.Name);
        var page = Assert.Single(layout.Pages);
        Assert.Equal("Performance", page.Name);
        var control = Assert.Single(page.Controls);
        Assert.Equal(ControlSurfaceControlType.Fader, control.Type);
        Assert.Equal(0.25f, control.Binding!.Minimum);
        Assert.Equal(0.75f, control.Binding.Maximum);
        Assert.Equal(ControlSurfaceResponseCurve.SmoothStep, control.Binding.Curve);
    }

    [Fact]
    public void ControlSurfaces_PersistEvenWhenOtherProjectSettingsAreAtDefaults()
    {
        var settings = CreateSettings();
        settings.Enabled = false;

        var restored = WriteThenRead(settings);

        Assert.NotNull(restored);
        Assert.Single(restored!.ControlSurfaces);
    }

    [Fact]
    public void Clone_PreservesControlSurfaceLayout()
    {
        var clone = CreateSettings().Clone();

        var control = Assert.Single(Assert.Single(clone.ControlSurfaces).Pages).Controls.Single();
        Assert.Equal("Intensity", control.Label);
        Assert.Equal(ControlSurfaceBindingMode.Continuous, control.Binding!.Mode);
        Assert.Equal(ControlSurfaceResponseCurve.SmoothStep, control.Binding.Curve);
    }

    [Fact]
    public void FreePlacement_RoundTripsThroughProjectSettings()
    {
        var settings = CreateSettings();
        settings.ControlSurfaces.Single().Pages.Single().Controls.Single().Bounds = new ControlSurfaceBounds
                                                                                   {
                                                                                       X = 0.15f,
                                                                                       Y = 0.25f,
                                                                                       Width = 0.35f,
                                                                                       Height = 0.45f,
                                                                                   };

        var restored = WriteThenRead(settings);

        var control = Assert.Single(Assert.Single(Assert.Single(restored!.ControlSurfaces).Pages).Controls);
        var bounds = Assert.IsType<ControlSurfaceBounds>(control.Bounds);
        Assert.Equal(0.15f, bounds.X);
        Assert.Equal(0.25f, bounds.Y);
        Assert.Equal(0.35f, bounds.Width);
        Assert.Equal(0.45f, bounds.Height);
    }

    [Fact]
    public void GridPlacement_IsAbsentWhenNoBoundsAreAuthored()
    {
        var restored = WriteThenRead(CreateSettings());

        var control = Assert.Single(Assert.Single(Assert.Single(restored!.ControlSurfaces).Pages).Controls);
        Assert.Null(control.Bounds);
    }

    [Fact]
    public void PinnedOperators_RoundTripThroughProjectSettings()
    {
        var settings = CreateSettings();
        var pinnedId = Guid.NewGuid();
        settings.ControlSurfaces.Single().PinnedOperators.Add(pinnedId);

        var restored = WriteThenRead(settings);

        var layout = Assert.Single(restored!.ControlSurfaces);
        Assert.Equal([pinnedId], layout.PinnedOperators);
    }

    [Fact]
    public void SlotWidgetChannels_RoundTripThroughProjectSettings()
    {
        var settings = CreateSettings();
        var control = settings.ControlSurfaces.Single().Pages.Single().Controls.Single();
        control.Type = ControlSurfaceControlType.ColorPicker;
        control.Binding = null;
        control.Channels =
        [
            new ControlSurfaceChannel { Label = "R", Binding = CreateChannelBinding(0.0f, 1.0f) },
            new ControlSurfaceChannel { Label = "G", Binding = CreateChannelBinding(0.0f, 1.0f) },
            new ControlSurfaceChannel { Label = "B", Binding = CreateChannelBinding(0.0f, 1.0f) },
            new ControlSurfaceChannel { Label = "A", Binding = CreateChannelBinding(0.0f, 1.0f) },
        ];
        control.Channels[0].Binding!.Invert = true;

        var restored = WriteThenRead(settings);

        var restoredControl = Assert.Single(Assert.Single(Assert.Single(restored!.ControlSurfaces).Pages).Controls);
        Assert.Equal(ControlSurfaceControlType.ColorPicker, restoredControl.Type);
        Assert.Null(restoredControl.Binding);
        Assert.Equal(4, restoredControl.Channels.Count);
        Assert.Equal(["R", "G", "B", "A"], restoredControl.Channels.Select(channel => channel.Label));
        Assert.All(restoredControl.Channels, channel => Assert.NotNull(channel.Binding));
        Assert.True(restoredControl.Channels[0].Binding!.Invert);
        Assert.Equal(0.0f, restoredControl.Channels[0].Binding!.Minimum);
        Assert.Equal(1.0f, restoredControl.Channels[0].Binding!.Maximum);
    }

    [Fact]
    public void SelectorOptions_RoundTripThroughProjectSettings()
    {
        var settings = CreateSettings();
        var control = settings.ControlSurfaces.Single().Pages.Single().Controls.Single();
        control.Type = ControlSurfaceControlType.Selector;
        control.Options =
        [
            new ControlSurfaceSelectorOption { Label = "Soft", Value = 0.25f },
            new ControlSurfaceSelectorOption { Label = "Bold", Value = 0.75f },
        ];

        var restored = WriteThenRead(settings);

        var restoredControl = Assert.Single(Assert.Single(Assert.Single(
            Assert.IsType<CompositionSettings>(restored).ControlSurfaces).Pages).Controls);
        Assert.Equal(ControlSurfaceControlType.Selector, restoredControl.Type);
        Assert.Collection(restoredControl.Options,
                          option =>
                          {
                              Assert.Equal("Soft", option.Label);
                              Assert.Equal(0.25f, option.Value);
                          },
                          option =>
                          {
                              Assert.Equal("Bold", option.Label);
                              Assert.Equal(0.75f, option.Value);
                          });
    }

    [Fact]
    public void InputMappings_RoundTripThroughProjectSettings()
    {
        var settings = CreateSettings();
        var layout = settings.ControlSurfaces.Single();
        var gesturalBinding = new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Mode = ControlSurfaceBindingMode.Momentary,
            Curve = ControlSurfaceResponseCurve.EaseOut,
            Minimum = -1,
            Maximum = 1,
            Step = 0.125f,
            OscOutputAddress = "/tixl/feedback",
        };
        layout.InputMappings =
        [
            new ControlSurfaceInputMapping
            {
                Name = "Osc Fader",
                Protocol = ControlSurfaceInputProtocol.Osc,
                OscAddress = "/tixl/fader",
                OscArgumentIndex = 2,
                InputMinimum = 0,
                InputMaximum = 127,
                TargetBinding = gesturalBinding,
            },
            new ControlSurfaceInputMapping
            {
                Name = "Midi Pitch",
                Protocol = ControlSurfaceInputProtocol.Midi,
                MidiMessageType = ControlSurfaceMidiMessageType.PitchBend,
                MidiChannel = 7,
                MidiNumber = 42,
                InputMinimum = -8192,
                InputMaximum = 8191,
                TargetBinding = new ControlSurfaceBinding
                {
                    CompositionChildId = Guid.NewGuid(),
                    InputId = Guid.NewGuid(),
                    Mode = ControlSurfaceBindingMode.Continuous,
                    Curve = ControlSurfaceResponseCurve.Linear,
                    Minimum = 0,
                    Maximum = 1,
                },
            },
        ];

        var restored = Assert.IsType<CompositionSettings>(WriteThenRead(settings));
        var restoredLayout = Assert.Single(restored.ControlSurfaces);

        Assert.Equal(2, restoredLayout.InputMappings.Count);

        var osc = restoredLayout.InputMappings[0];
        Assert.Equal(ControlSurfaceInputProtocol.Osc, osc.Protocol);
        Assert.Equal("/tixl/fader", osc.OscAddress);
        Assert.Equal(2, osc.OscArgumentIndex);
        Assert.Equal(0f, osc.InputMinimum);
        Assert.Equal(127f, osc.InputMaximum);
        Assert.Equal(gesturalBinding.CompositionChildId, osc.TargetBinding.CompositionChildId);
        Assert.Equal(gesturalBinding.InputId, osc.TargetBinding.InputId);
        Assert.Equal(ControlSurfaceBindingMode.Momentary, osc.TargetBinding.Mode);
        Assert.Equal(ControlSurfaceResponseCurve.EaseOut, osc.TargetBinding.Curve);
        Assert.Equal(-1f, osc.TargetBinding.Minimum);
        Assert.Equal(1f, osc.TargetBinding.Maximum);
        Assert.Equal(0.125f, osc.TargetBinding.Step);
        Assert.Equal("/tixl/feedback", osc.TargetBinding.OscOutputAddress);

        var midi = restoredLayout.InputMappings[1];
        Assert.Equal(ControlSurfaceInputProtocol.Midi, midi.Protocol);
        Assert.Equal(ControlSurfaceMidiMessageType.PitchBend, midi.MidiMessageType);
        Assert.Equal(7, midi.MidiChannel);
        Assert.Equal(42, midi.MidiNumber);
        Assert.Equal(-8192f, midi.InputMinimum);
        Assert.Equal(8191f, midi.InputMaximum);
    }

    [Fact]
    public void InputMappingEnums_SerializeAsReadableNames()
    {
        var settings = CreateSettings();
        settings.ControlSurfaces.Single().InputMappings =
        [
            new ControlSurfaceInputMapping
            {
                Protocol = ControlSurfaceInputProtocol.Midi,
                MidiMessageType = ControlSurfaceMidiMessageType.NoteVelocity,
            },
        ];

        var restored = WriteThenRead(settings);
        var mapping = Assert.Single(Assert.Single(restored!.ControlSurfaces).InputMappings);

        Assert.Equal(ControlSurfaceInputProtocol.Midi, mapping.Protocol);
        Assert.Equal(ControlSurfaceMidiMessageType.NoteVelocity, mapping.MidiMessageType);
    }

    [Fact]
    public void Clone_PreservesInputMappings()
    {
        var settings = CreateSettings();
        var childId = Guid.NewGuid();
        settings.ControlSurfaces.Single().InputMappings =
        [
            new ControlSurfaceInputMapping
            {
                Name = "Clone oscillator",
                Protocol = ControlSurfaceInputProtocol.Osc,
                OscAddress = "/clone",
                OscArgumentIndex = 1,
                InputMinimum = 0,
                InputMaximum = 1,
                TargetBinding = new ControlSurfaceBinding
                {
                    CompositionChildId = childId,
                    InputId = Guid.NewGuid(),
                    Mode = ControlSurfaceBindingMode.Toggle,
                    Curve = ControlSurfaceResponseCurve.SmoothStep,
                },
            },
        ];

        var clone = settings.Clone();
        var mapping = Assert.Single(clone.ControlSurfaces.Single().InputMappings);

        Assert.Equal("Clone oscillator", mapping.Name);
        Assert.Equal("/clone", mapping.OscAddress);
        Assert.Equal(1, mapping.OscArgumentIndex);
        Assert.Equal(childId, mapping.TargetBinding.CompositionChildId);
        Assert.Equal(ControlSurfaceBindingMode.Toggle, mapping.TargetBinding.Mode);
        Assert.Equal(ControlSurfaceResponseCurve.SmoothStep, mapping.TargetBinding.Curve);
    }

    [Fact]
    public void CompositeChannels_RoundTripThroughProjectSettings()
    {
        var settings = new CompositionSettings
        {
            ControlSurfaces =
            [
                new ControlSurfaceLayout
                {
                    Name = "Deck",
                    Pages =
                    [
                        new ControlSurfacePage
                        {
                            Name = "Live",
                            Controls =
                            [
                                new ControlSurfaceControl
                                {
                                    Label = "Cues",
                                    Type = ControlSurfaceControlType.Pads,
                                    Columns = 3,
                                    Channels =
                                    [
                                        new ControlSurfaceChannel
                                        {
                                            Label = "Verse",
                                            Binding = new ControlSurfaceBinding
                                            {
                                                CompositionChildId = Guid.NewGuid(),
                                                InputId = Guid.NewGuid(),
                                                Minimum = 0,
                                                Maximum = 1,
                                                Mode = ControlSurfaceBindingMode.Momentary,
                                            },
                                        },
                                        new ControlSurfaceChannel
                                        {
                                            Label = "Chorus",
                                            Binding = new ControlSurfaceBinding
                                            {
                                                CompositionChildId = Guid.NewGuid(),
                                                InputId = Guid.NewGuid(),
                                                Minimum = 0,
                                                Maximum = 1,
                                                Mode = ControlSurfaceBindingMode.Toggle,
                                            },
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            ],
        };

        var read = WriteThenRead(settings);
        var control = Assert.Single(Assert.Single(Assert.Single(read!.ControlSurfaces).Pages).Controls);
        Assert.Equal(ControlSurfaceControlType.Pads, control.Type);
        Assert.Equal(3, control.Columns);
        Assert.Equal(2, control.Channels.Count);
        Assert.Equal("Verse", control.Channels[0].Label);
        Assert.Equal(ControlSurfaceBindingMode.Momentary, control.Channels[0].Binding.Mode);
        Assert.Equal("Chorus", control.Channels[1].Label);
        Assert.Equal(ControlSurfaceBindingMode.Toggle, control.Channels[1].Binding.Mode);
        Assert.Equal(settings.ControlSurfaces[0].Pages[0].Controls[0].Channels[1].Binding.InputId,
                     control.Channels[1].Binding.InputId);
    }

    [Fact]
    public void MissingControlSurfaces_DefaultsToEmpty()
    {
        var token = new JObject
        {
            ["ProjectSettings"] = new JObject
            {
                ["Enabled"] = true,
                ["Playback"] = new JObject { ["Bpm"] = 120f },
            },
        };

        var restored = CompositionSettings.ReadFromJson(token);

        Assert.NotNull(restored);
        Assert.Empty(restored!.ControlSurfaces);
    }

    [Fact]
    public void SymbolJson_SaveIncludesControlSurfaceLayouts()
    {
        var symbol = new Symbol(typeof(object), Guid.NewGuid(), null)
        {
            CompositionSettings = CreateSettings(),
        };
        var json = WriteSymbol(symbol);
        var token = JObject.Parse(json, SymbolJson.LoadSettings);

        using var package = new TestSymbolPackage();
        var readResult = SymbolJson.ReadSymbolRoot(symbol.Id, token, typeof(object), package);

        var control = Assert.Single(Assert.Single(Assert.Single(readResult.Symbol!.CompositionSettings.ControlSurfaces).Pages).Controls);
        Assert.Equal("Intensity", control.Label);
        Assert.Equal(ControlSurfaceBindingMode.Continuous, control.Binding!.Mode);
        Assert.Equal(ControlSurfaceResponseCurve.SmoothStep, control.Binding.Curve);
    }

    private static ControlSurfaceBinding CreateChannelBinding(float minimum, float maximum)
    {
        return new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Minimum = minimum,
            Maximum = maximum,
            Mode = ControlSurfaceBindingMode.Continuous,
        };
    }

    private static CompositionSettings CreateSettings()
    {
        return new CompositionSettings
        {
            ControlSurfaces =
            [
                new ControlSurfaceLayout
                {
                    Name = "Live Controls",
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
                                        Minimum = 0.25f,
                                        Maximum = 0.75f,
                                        Mode = ControlSurfaceBindingMode.Continuous,
                                        Curve = ControlSurfaceResponseCurve.SmoothStep,
                                    },
                                },
                            ],
                        },
                    ],
                },
            ],
        };
    }

    private static CompositionSettings? WriteThenRead(CompositionSettings settings)
    {
        using var stringWriter = new StringWriter();
        using (var jsonWriter = new JsonTextWriter(stringWriter))
        {
            jsonWriter.WriteStartObject();
            settings.WriteToJson(jsonWriter);
            jsonWriter.WriteEndObject();
        }

        return CompositionSettings.ReadFromJson(JObject.Parse(stringWriter.ToString()));
    }

    private static string WriteSymbol(Symbol symbol)
    {
        using var stringWriter = new StringWriter();
        using (var jsonWriter = new JsonTextWriter(stringWriter))
        {
            SymbolJson.WriteSymbol(symbol, jsonWriter);
        }

        return stringWriter.ToString();
    }

    private sealed class TestSymbolPackage()
        : SymbolPackage(AssemblyInformation.CreateUninitialized(), null, initializeResources: false), System.IDisposable
    {
        public override void Dispose()
        {
            // This package has no initialized assets or registered resources.
        }
    }
}
