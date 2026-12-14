#nullable enable
using System;

namespace T3.Editor.ControlSurfaces;

public enum ControlSurfaceMonitorProtocol
{
    Osc,
    Midi,
}

/// <summary>
/// Ring buffer of recently received OSC and MIDI messages for the control-surface message
/// monitor. Entries are produced on listener threads and consumed by the UI thread every
/// frame, so every access takes the lock; the buffer is tiny and copies are cheap.
/// </summary>
public static class ControlSurfaceMessageLog
{
    public sealed record Entry(DateTime Timestamp, ControlSurfaceMonitorProtocol Protocol, string Summary);

    private const int Capacity = 250;
    private static readonly object Lock = new();
    private static readonly Entry[] Buffer = new Entry[Capacity];
    private static int _count;
    private static int _head;

    public static int Count
    {
        get
        {
            lock (Lock)
            {
                return _count;
            }
        }
    }

    public static void Log(ControlSurfaceMonitorProtocol protocol, string summary)
    {
        var entry = new Entry(DateTime.Now, protocol, summary);
        lock (Lock)
        {
            Buffer[_head] = entry;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity)
                _count++;
        }
    }

    /// <summary>Returns the newest <paramref name="max"/> entries, oldest first.</summary>
    public static Entry[] Snapshot(int max)
    {
        lock (Lock)
        {
            var take = Math.Min(max, _count);
            var result = new Entry[take];
            for (var index = 0; index < take; index++)
            {
                // Newest entry is at _head - 1; walk backwards, return oldest first.
                var position = (_head - take + index + Capacity) % Capacity;
                result[index] = Buffer[position];
            }

            return result;
        }
    }

    public static void Clear()
    {
        lock (Lock)
        {
            _count = 0;
            _head = 0;
        }
    }
}
