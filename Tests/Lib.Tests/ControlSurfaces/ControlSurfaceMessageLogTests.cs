using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceMessageLogTests
{
    [Fact]
    public void SnapshotReturnsEntriesOldestFirst()
    {
        ControlSurfaceMessageLog.Clear();
        ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Osc, "first");
        ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Midi, "second");
        ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Osc, "third");

        var snapshot = ControlSurfaceMessageLog.Snapshot(int.MaxValue);

        Assert.Equal(3, snapshot.Length);
        Assert.Equal("first", snapshot[0].Summary);
        Assert.Equal("second", snapshot[1].Summary);
        Assert.Equal(ControlSurfaceMonitorProtocol.Midi, snapshot[1].Protocol);
        Assert.Equal("third", snapshot[2].Summary);
    }

    [Fact]
    public void SnapshotIsCappedToRequestedMaximum()
    {
        ControlSurfaceMessageLog.Clear();
        for (var index = 0; index < 30; index++)
            ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Osc, $"m{index}");

        var snapshot = ControlSurfaceMessageLog.Snapshot(10);

        Assert.Equal(10, snapshot.Length);
        // Newest take, returned oldest-first: the last 10 entries m20..m29 in order.
        Assert.Equal("m20", snapshot[0].Summary);
        Assert.Equal("m29", snapshot[9].Summary);
    }

    [Fact]
    public void BufferWrapsAtCapacity()
    {
        ControlSurfaceMessageLog.Clear();
        for (var index = 0; index < 300; index++)
            ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Midi, $"m{index}");

        var snapshot = ControlSurfaceMessageLog.Snapshot(int.MaxValue);

        Assert.Equal(250, snapshot.Length);
        Assert.Equal("m50", snapshot[0].Summary);
        Assert.Equal("m299", snapshot[249].Summary);
    }

    [Fact]
    public void ClearEmptiesTheLog()
    {
        ControlSurfaceMessageLog.Clear();
        ControlSurfaceMessageLog.Log(ControlSurfaceMonitorProtocol.Osc, "entry");

        ControlSurfaceMessageLog.Clear();

        Assert.Equal(0, ControlSurfaceMessageLog.Count);
        Assert.Empty(ControlSurfaceMessageLog.Snapshot(int.MaxValue));
    }
}
