using NAudio.Midi;
using Rug.Osc;
using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

/// <summary>
/// Exercises the OSC/MIDI to composition-input routing without touching real protocol services, so
/// the mapping math and message filters are covered on any machine.
/// </summary>
public sealed class ControlSurfaceInputRouterTests
{
    [Fact]
    public void OscMessage_MapsSourceRangeIntoBoundRange()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Osc, minimum: 0, maximum: 127);
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);

        router.ProcessMessage(new OscMessage("/fader", 63.5f));

        var change = Assert.Single(changes);
        Assert.Equal(mapping.Id, change.ControlId);
        Assert.Equal(mapping.TargetBinding.CompositionChildId, change.CompositionChildId);
        Assert.Equal(mapping.TargetBinding.InputId, change.InputId);
        Assert.Equal(ControlSurfaceAxis.Value, change.Axis);
        Assert.Equal(0.5f, change.Value, 4);
    }

    [Fact]
    public void OscMessage_UsesSelectedArgumentIndexAndIgnoresOtherAddresses()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Osc, minimum: 0, maximum: 1);
        mapping.OscArgumentIndex = 1;
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);

        router.ProcessMessage(new OscMessage("/other", 0f, 0.25f));
        router.ProcessMessage(new OscMessage("/fader", 0f, 0.75f));

        var change = Assert.Single(changes);
        Assert.Equal(0.75f, change.Value, 4);
    }

    [Fact]
    public void OscMessage_AppliesResponseCurveAndStep()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Osc, minimum: 0, maximum: 1);
        mapping.TargetBinding.Curve = ControlSurfaceResponseCurve.EaseIn;
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);
        router.ProcessMessage(new OscMessage("/fader", 0.5f));
        Assert.Equal(0.25f, Assert.Single(changes).Value, 4);

        changes.Clear();
        mapping.TargetBinding.Curve = ControlSurfaceResponseCurve.Linear;
        mapping.TargetBinding.Step = 0.25f;
        using var steppedRouter = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);
        steppedRouter.ProcessMessage(new OscMessage("/fader", 0.6f));
        Assert.Equal(0.5f, Assert.Single(changes).Value, 4);
    }

    [Fact]
    public void OscMessage_InvertsTheTargetValueWhenBindingInvertIsSet()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Osc, minimum: 0, maximum: 1);
        mapping.TargetBinding.Invert = true;
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);

        router.ProcessMessage(new OscMessage("/fader", 0.7f));

        Assert.Equal(0.3f, Assert.Single(changes).Value, 4);
    }

    [Fact]
    public void MidiControlChange_MatchesChannelAndController()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Midi, minimum: 0, maximum: 127);
        mapping.MidiMessageType = ControlSurfaceMidiMessageType.ControlChange;
        mapping.MidiChannel = 5;
        mapping.MidiNumber = 7;
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);

        router.ProcessMidiEvent(new ControlChangeEvent(0, 6, (MidiController)7, 100));
        router.ProcessMidiEvent(new ControlChangeEvent(0, 5, (MidiController)10, 100));
        Assert.Empty(changes);

        router.ProcessMidiEvent(new ControlChangeEvent(0, 5, (MidiController)7, 100));
        var change = Assert.Single(changes);
        Assert.Equal(100f / 127f, change.Value, 4);
    }

    [Fact]
    public void MidiChannelZero_MatchesAnyChannel()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Midi, minimum: 0, maximum: 127);
        mapping.MidiMessageType = ControlSurfaceMidiMessageType.ControlChange;
        mapping.MidiChannel = 0;
        mapping.MidiNumber = 7;
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);

        router.ProcessMidiEvent(new ControlChangeEvent(0, 11, (MidiController)7, 127));

        Assert.Equal(1f, Assert.Single(changes).Value, 4);
    }

    [Fact]
    public void MidiNoteVelocity_NoteOffReleasesToZero()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Midi, minimum: 0, maximum: 127);
        mapping.MidiMessageType = ControlSurfaceMidiMessageType.NoteVelocity;
        mapping.MidiNumber = 60;
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);

        router.ProcessMidiEvent(new NoteEvent(0, 1, MidiCommandCode.NoteOn, 60, 64));
        router.ProcessMidiEvent(new NoteEvent(0, 1, MidiCommandCode.NoteOff, 60, 0));

        Assert.Equal(2, changes.Count);
        Assert.Equal(64f / 127f, changes[0].Value, 4);
        Assert.Equal(0f, changes[1].Value, 4);
    }

    [Fact]
    public void MidiPitchBend_UsesFullFourteenBitRangeAndIgnoresNumber()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Midi, minimum: 0, maximum: 16383);
        mapping.MidiMessageType = ControlSurfaceMidiMessageType.PitchBend;
        var changes = new List<ControlSurfaceValueChange>();
        using var router = new ControlSurfaceInputRouter(CreateLayout(mapping), changes.Add);

        router.ProcessMidiEvent(new PitchWheelChangeEvent(0, 1, 8192));

        Assert.Equal(8192f / 16383f, Assert.Single(changes).Value, 4);
    }

    [Fact]
    public void Validator_RejectsInvalidOscAndMidiRoutes()
    {
        var osc = CreateMapping(ControlSurfaceInputProtocol.Osc, 0, 1);
        osc.OscAddress = "fader";
        Assert.Contains(ControlSurfaceLayoutValidator.Validate(CreateLayout(osc)),
                        issue => issue.Path == "$.inputMappings[0].oscAddress");

        var midi = CreateMapping(ControlSurfaceInputProtocol.Midi, 0, 127);
        midi.MidiChannel = 17;
        Assert.Contains(ControlSurfaceLayoutValidator.Validate(CreateLayout(midi)),
                        issue => issue.Path == "$.inputMappings[0].midiChannel");

        var range = CreateMapping(ControlSurfaceInputProtocol.Osc, 5, 5);
        Assert.Contains(ControlSurfaceLayoutValidator.Validate(CreateLayout(range)),
                        issue => issue.Path == "$.inputMappings[0]");
    }

    [Fact]
    public void Router_RejectsLayoutWithInvalidRoutes()
    {
        var mapping = CreateMapping(ControlSurfaceInputProtocol.Osc, 0, 1);
        mapping.OscAddress = "";
        Assert.Throws<ArgumentException>(() => new ControlSurfaceInputRouter(CreateLayout(mapping), _ => { }));
    }

    private static ControlSurfaceInputMapping CreateMapping(ControlSurfaceInputProtocol protocol,
                                                            float minimum,
                                                            float maximum)
    {
        return new ControlSurfaceInputMapping
        {
            Name = "Route",
            Protocol = protocol,
            OscAddress = "/fader",
            InputMinimum = minimum,
            InputMaximum = maximum,
            TargetBinding = new ControlSurfaceBinding
            {
                CompositionChildId = Guid.NewGuid(),
                InputId = Guid.NewGuid(),
                Mode = ControlSurfaceBindingMode.Continuous,
                Minimum = 0,
                Maximum = 1,
            },
        };
    }

    private static ControlSurfaceLayout CreateLayout(ControlSurfaceInputMapping mapping)
    {
        return new ControlSurfaceLayout
        {
            Pages = [new ControlSurfacePage { Name = "Performance" }],
            InputMappings = [mapping],
        };
    }
}
