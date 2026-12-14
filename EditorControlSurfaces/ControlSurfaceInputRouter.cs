#nullable enable
using System;
using System.Linq;
using NAudio.Midi;
using Rug.Osc;
using T3.Core.Settings.ControlSurfaces;
using T3.IoServices;
using T3.IoServices.Midi;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Routes OSC and MIDI input into stable composition-input mappings. Incoming callbacks run on
/// protocol threads; the provided callback must enqueue changes for the editor thread.
/// </summary>
public sealed class ControlSurfaceInputRouter : IDisposable,
                                               OscConnectionManager.IOscConsumer,
                                               MidiConnectionManager.IMidiConsumer
{
    private readonly ControlSurfaceInputMapping[] _mappings;
    private readonly Action<ControlSurfaceValueChange> _onValueChanged;
    private bool _oscRegistered;
    private bool _midiRegistered;

    public ControlSurfaceInputRouter(ControlSurfaceLayout layout,
                                     Action<ControlSurfaceValueChange> onValueChanged)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _onValueChanged = onValueChanged ?? throw new ArgumentNullException(nameof(onValueChanged));
        var issues = ControlSurfaceLayoutValidator.Validate(layout);
        if (issues.Count > 0)
        {
            throw new ArgumentException("Invalid control surface mappings: "
                                        + string.Join("; ", issues.Select(issue => $"{issue.Path}: {issue.Message}")),
                                        nameof(layout));
        }

        _mappings = layout.InputMappings.ToArray();
    }

    public void Start(int oscPort)
    {
        if (_oscRegistered || _midiRegistered)
            throw new InvalidOperationException("The control-surface input router is already running.");
        if (oscPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(oscPort));

        try
        {
            if (_mappings.Any(mapping => mapping.Protocol == ControlSurfaceInputProtocol.Osc))
            {
                OscConnectionManager.RegisterConsumer(this, oscPort);
                _oscRegistered = true;
            }

            if (_mappings.Any(mapping => mapping.Protocol == ControlSurfaceInputProtocol.Midi))
            {
                MidiConnectionManager.RegisterConsumer(this);
                _midiRegistered = true;
            }
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        if (_oscRegistered)
        {
            OscConnectionManager.UnregisterConsumer(this);
            _oscRegistered = false;
        }

        if (_midiRegistered)
        {
            MidiConnectionManager.UnregisterConsumer(this);
            _midiRegistered = false;
        }
    }

    public void ProcessMessage(OscMessage msg)
    {
        var arguments = string.Join(", ", msg.Take(4).Select(part => OscConnectionManager.TryGetFloatFromMessagePart(part, out var value) ? value.ToString("0.###") : part?.ToString() ?? "?"));
        ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Osc, $"{msg.Address}  {arguments}");

        foreach (var mapping in _mappings)
        {
            if (mapping.Protocol != ControlSurfaceInputProtocol.Osc
                || !string.Equals(mapping.OscAddress, msg.Address, StringComparison.Ordinal)
                || mapping.OscArgumentIndex >= msg.Count
                || !OscConnectionManager.TryGetFloatFromMessagePart(msg[mapping.OscArgumentIndex], out var value)
                || !float.IsFinite(value))
            {
                continue;
            }

            Publish(mapping, value);
        }
    }

    public void ProcessMidiEvent(MidiEvent midiEvent)
    {
        var messageType = midiEvent switch
        {
            ControlChangeEvent => ControlSurfaceMidiMessageType.ControlChange,
            NoteEvent => ControlSurfaceMidiMessageType.NoteVelocity,
            PitchWheelChangeEvent => ControlSurfaceMidiMessageType.PitchBend,
            _ => (ControlSurfaceMidiMessageType?)null,
        };
        if (messageType is null)
            return;

        var numberAndValue = midiEvent switch
        {
            ControlChangeEvent controlChange => ((int)controlChange.Controller, (float)controlChange.ControllerValue),
            NoteEvent note => (note.NoteNumber,
                               note.CommandCode == MidiCommandCode.NoteOff ? 0f : note.Velocity),
            PitchWheelChangeEvent pitchBend => (0, (float)pitchBend.Pitch),
            _ => (-1, float.NaN),
        };
        if (!float.IsFinite(numberAndValue.Item2))
            return;

        var protocolLabel = messageType switch
                                {
                                    ControlSurfaceMidiMessageType.ControlChange => "CC",
                                    ControlSurfaceMidiMessageType.NoteVelocity => midiEvent.CommandCode == MidiCommandCode.NoteOff ? "NoteOff" : "NoteOn",
                                    ControlSurfaceMidiMessageType.PitchBend => "PitchBend",
                                    _ => "MIDI",
                                };
        ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Midi,
                                     $"{protocolLabel}  ch {midiEvent.Channel}  #{numberAndValue.Item1}  {numberAndValue.Item2:0.###}");

        foreach (var mapping in _mappings)
        {
            if (mapping.Protocol != ControlSurfaceInputProtocol.Midi
                || mapping.MidiMessageType != messageType
                || (mapping.MidiChannel != 0 && mapping.MidiChannel != midiEvent.Channel)
                || (mapping.MidiMessageType != ControlSurfaceMidiMessageType.PitchBend
                    && mapping.MidiNumber != numberAndValue.Item1))
            {
                continue;
            }

            Publish(mapping, numberAndValue.Item2);
        }
    }

    public void MessageReceivedHandler(object sender, MidiInMessageEventArgs msg)
    {
        if (msg.MidiEvent != null)
            ProcessMidiEvent(msg.MidiEvent);
    }

    public void ErrorReceivedHandler(object sender, MidiInMessageEventArgs msg) { }
    public void OnSettingsChanged() { }

    public void Dispose() => Stop();

    private void Publish(ControlSurfaceInputMapping mapping, float sourceValue)
    {
        var binding = mapping.TargetBinding;
        var normalized = Math.Clamp((sourceValue - mapping.InputMinimum)
                                    / (mapping.InputMaximum - mapping.InputMinimum),
                                    0,
                                    1);
        var targetValue = binding.Minimum + normalized * (binding.Maximum - binding.Minimum);
        targetValue = ControlSurfaceValueMapper.Map(targetValue, binding);
        if (binding.Invert)
            targetValue = ControlSurfaceValueMapper.Invert(binding, targetValue);
        _onValueChanged(new ControlSurfaceValueChange(mapping.Id,
                                                       binding.CompositionChildId,
                                                       binding.InputId,
                                                       binding.Mode,
                                                       targetValue));
    }
}
