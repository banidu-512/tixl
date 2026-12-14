using System.Collections.Generic;
using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceGridPackingTests
{
    private static ControlSurfaceControl Grid(int x, int y, int width, int height)
    {
        return new ControlSurfaceControl { X = x, Y = y, Width = width, Height = height };
    }

    private static ControlSurfaceControl Group(int x, int y, int width, int height)
    {
        return new ControlSurfaceControl { X = x, Y = y, Width = width, Height = height, Type = ControlSurfaceControlType.Group };
    }

    [Fact]
    public void HasOverlapsDetectsIntersectingWidgets()
    {
        var controls = new List<ControlSurfaceControl>
                       {
                           Grid(0, 0, 3, 2),
                           Grid(2, 1, 3, 2), // overlaps the first by one column and one row
                       };

        Assert.True(ControlSurfaceGridPacking.HasOverlaps(controls));
    }

    [Fact]
    public void HasOverlapsIgnoresTouchingAndSeparateWidgets()
    {
        var controls = new List<ControlSurfaceControl>
                       {
                           Grid(0, 0, 3, 2),
                           Grid(3, 0, 3, 2), // shares an edge only
                           Grid(0, 5, 3, 2), // fully apart
                       };

        Assert.False(ControlSurfaceGridPacking.HasOverlaps(controls));
    }

    [Fact]
    public void HasOverlapsIgnoresGroupPanels()
    {
        var controls = new List<ControlSurfaceControl>
                       {
                           Group(0, 0, 6, 4),
                           Grid(1, 1, 3, 2), // on top of the group by design
                       };

        Assert.False(ControlSurfaceGridPacking.HasOverlaps(controls));
    }

    [Fact]
    public void HasOverlapsIgnoresFreePlacedWidgets()
    {
        var free = Grid(0, 0, 3, 2);
        free.Bounds = new ControlSurfaceBounds();
        var controls = new List<ControlSurfaceControl> { free, Grid(0, 0, 3, 2) };

        Assert.False(ControlSurfaceGridPacking.HasOverlaps(controls));
    }

    [Fact]
    public void HasOverlapsDetectsFreePlacedWidgetsWhenIncluded()
    {
        // The same geometry as the default test, but tidy mode includes free-placed widgets.
        var free = Grid(0, 0, 3, 2);
        free.Bounds = new ControlSurfaceBounds();
        var controls = new List<ControlSurfaceControl> { free, Grid(0, 0, 3, 2) };

        Assert.True(ControlSurfaceGridPacking.HasOverlaps(controls, includeFreePlaced: true));
    }

    [Fact]
    public void HasOverlapsStillIgnoresGroupPanelsWhenFreePlacedIncluded()
    {
        var free = Grid(0, 0, 3, 2);
        free.Bounds = new ControlSurfaceBounds { X = 0.25f, Y = 0.25f, Width = 0.5f, Height = 0.5f };
        var controls = new List<ControlSurfaceControl> { Group(0, 0, 6, 4), free, Grid(0, 0, 3, 2) };

        // The two grid widgets sit on the group by design; only grid-vs-grid matters.
        Assert.False(ControlSurfaceGridPacking.HasOverlaps(controls, includeFreePlaced: true));
    }

    [Fact]
    public void PacksIntoReadingOrderWithoutOverlaps()
    {
        // Fragmented page: a stray fader far right, a tall one below, a small one on top.
        var controls = new List<ControlSurfaceControl>
                       {
                           Grid(9, 0, 3, 2),
                           Grid(0, 4, 3, 4),
                           Grid(0, 0, 3, 2),
                       };

        var rows = ControlSurfaceGridPacking.Arrange(controls, 12, 8, 64);

        Assert.Equal(8, rows);
        Assert.Equal((0, 0), (controls[2].X, controls[2].Y));
        Assert.Equal((3, 0), (controls[0].X, controls[0].Y));
        Assert.Equal((6, 0), (controls[1].X, controls[1].Y));
    }

    [Fact]
    public void GrowsRowsWhenWidgetsDoNotFit()
    {
        var controls = new List<ControlSurfaceControl>
                       {
                           Grid(0, 0, 3, 2),
                           Grid(0, 0, 3, 2),
                       };

        var rows = ControlSurfaceGridPacking.Arrange(controls, 4, 2, 64);

        Assert.Equal(4, rows);
        Assert.Equal((0, 0), (controls[0].X, controls[0].Y));
        Assert.Equal((0, 2), (controls[1].X, controls[1].Y));
    }

    [Fact]
    public void KeepsFreePlacedWidgetsUntouched()
    {
        var freePlaced = new ControlSurfaceControl
                         {
                             X = 2,
                             Y = 3,
                             Width = 3,
                             Height = 2,
                             Bounds = new ControlSurfaceBounds { X = 0.25f, Y = 0.25f, Width = 0.5f, Height = 0.5f },
                         };
        var grid = Grid(6, 0, 3, 2);
        var controls = new List<ControlSurfaceControl> { freePlaced, grid };

        ControlSurfaceGridPacking.Arrange(controls, 12, 8, 64);

        Assert.Equal(0, grid.X);
        Assert.Equal(0, grid.Y);
        Assert.Equal(2, freePlaced.X);
        Assert.Equal(3, freePlaced.Y);
        Assert.Equal(0.25f, freePlaced.Bounds.X);
    }

    [Fact]
    public void PreservesListOrderForWidgetsSharingAPosition()
    {
        var controls = new List<ControlSurfaceControl>
                       {
                           Grid(0, 0, 3, 2),
                           Grid(0, 0, 3, 2),
                           Grid(0, 0, 3, 2),
                       };

        ControlSurfaceGridPacking.Arrange(controls, 12, 8, 64);

        // Stable sort + row-major scan: first in the list claims the first slot.
        Assert.Equal((0, 0), (controls[0].X, controls[0].Y));
        Assert.Equal((3, 0), (controls[1].X, controls[1].Y));
        Assert.Equal((6, 0), (controls[2].X, controls[2].Y));
    }

    [Fact]
    public void ClampsWidgetsWiderThanTheGrid()
    {
        var controls = new List<ControlSurfaceControl> { Grid(0, 0, 99, 2) };

        ControlSurfaceGridPacking.Arrange(controls, 12, 8, 64);

        Assert.Equal(0, controls[0].X);
        Assert.Equal(0, controls[0].Y);
        // Sizes are never modified by the packing pass.
        Assert.Equal(99, controls[0].Width);
    }
}
