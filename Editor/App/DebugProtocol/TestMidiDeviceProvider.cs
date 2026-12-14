#nullable enable
using System;
using System.Collections.Generic;
using T3.IoServices.Midi;

namespace T3.Editor.App.DebugProtocol;

/// <summary>
/// Scripted MIDI backend for the control-surface integration tests. The debug command
/// <c>sendControlSurfaceTestMidi</c> installs it through
/// <see cref="MidiDeviceProvider.UseProviderForTesting"/>, rescans so every consumer is subscribed
/// to its single port, and then fires raw Control Change messages on the debug thread - the same
/// event path a hardware controller would take.
/// </summary>
internal sealed class TestMidiDeviceProvider : MidiDeviceProvider
{
    public override string Name => "test";
    public override bool IsAvailable => true;

    public TestMidiInputDevice Device { get; } = new();

    public override void OpenDevices(Func<string, bool> shouldCapture,
                                     List<MidiInputDevice> inputs,
                                     List<MidiOutputDevice> outputs)
    {
        inputs.Add(Device);
    }

    public override void Shutdown()
    {
    }
}

internal sealed class TestMidiInputDevice : MidiInputDevice
{
    public override MidiDeviceInfo Info { get; } = new("TiXL Test Controller");

    public override void Start()
    {
    }

    public override void Stop()
    {
    }

    public override void Close()
    {
    }

    public override void Dispose()
    {
    }

    /// <summary>Packs a WinMM-style raw Control Change message and raises it on this thread.</summary>
    public void FireControlChange(int controller, int value, int channel)
    {
        RaiseMessageReceived(0xB0 | channel | (controller << 8) | (value << 16), Environment.TickCount);
    }
}
