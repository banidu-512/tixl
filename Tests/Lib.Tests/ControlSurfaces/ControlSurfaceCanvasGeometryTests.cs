using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceCanvasGeometryTests
{
    [Fact]
    public void ToNormalizedBounds_GridControlReturnsCellFractions()
    {
        var control = new ControlSurfaceControl { X = 3, Y = 2, Width = 3, Height = 2 };

        var bounds = ControlSurfaceCanvasGeometry.ToNormalizedBounds(control, 12, 8);

        Assert.Equal(0.25f, bounds.X, 4);
        Assert.Equal(0.25f, bounds.Y, 4);
        Assert.Equal(0.25f, bounds.Width, 4);
        Assert.Equal(0.25f, bounds.Height, 4);
    }

    [Fact]
    public void ToNormalizedBounds_FreePlacedControlReturnsACopy()
    {
        var control = new ControlSurfaceControl
                          {
                              Bounds = new ControlSurfaceBounds { X = 0.1f, Y = 0.2f, Width = 0.3f, Height = 0.4f },
                          };

        var bounds = ControlSurfaceCanvasGeometry.ToNormalizedBounds(control, 12, 8);

        Assert.NotSame(control.Bounds, bounds);
        Assert.Equal(0.1f, bounds.X, 4);
        Assert.Equal(0.4f, bounds.Height, 4);
    }

    [Fact]
    public void ApplyNormalizedBounds_GridControlSnapsAndClampsToPageEdges()
    {
        var control = new ControlSurfaceControl();

        ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(
            control,
            new ControlSurfaceBounds { X = 0.99f, Y = 0.99f, Width = 0.25f, Height = 0.25f },
            12,
            8);

        Assert.Equal(9, control.X); // 12 - 3 cells wide
        Assert.Equal(6, control.Y); // 8 - 2 cells high
        Assert.Equal(3, control.Width);
        Assert.Equal(2, control.Height);
    }

    [Fact]
    public void ApplyNormalizedBounds_GridControlKeepsAtLeastOneCell()
    {
        var control = new ControlSurfaceControl();

        ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(
            control,
            new ControlSurfaceBounds { Width = 0.001f, Height = 0.001f },
            12,
            8);

        Assert.Equal(1, control.Width);
        Assert.Equal(1, control.Height);
    }

    [Fact]
    public void ApplyNormalizedBounds_FreePlacedControlClampsInsideThePage()
    {
        var control = new ControlSurfaceControl { Bounds = new ControlSurfaceBounds() };

        ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(
            control,
            new ControlSurfaceBounds { X = -0.5f, Y = 0.9f, Width = 0.4f, Height = 0.3f },
            12,
            8);

        Assert.NotNull(control.Bounds);
        Assert.Equal(0f, control.Bounds.X, 4);
        Assert.Equal(0.7f, control.Bounds.Y, 4);
        Assert.Equal(0.4f, control.Bounds.Width, 4);
        Assert.Equal(0.3f, control.Bounds.Height, 4);
    }

    [Fact]
    public void ApplyNormalizedBounds_FreePlacedControlKeepsAMinimumSize()
    {
        var control = new ControlSurfaceControl { Bounds = new ControlSurfaceBounds() };

        ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(
            control,
            new ControlSurfaceBounds { Width = 0f, Height = -1f },
            12,
            8);

        Assert.NotNull(control.Bounds);
        Assert.Equal(0.01f, control.Bounds.Width, 4);
        Assert.Equal(0.01f, control.Bounds.Height, 4);
    }

    [Fact]
    public void ApplyNormalizedBounds_RoundTripsGridPlacement()
    {
        var control = new ControlSurfaceControl { X = 4, Y = 1, Width = 6, Height = 3 };
        var bounds = ControlSurfaceCanvasGeometry.ToNormalizedBounds(control, 12, 8);

        ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(control, bounds, 12, 8);

        Assert.Equal(4, control.X);
        Assert.Equal(1, control.Y);
        Assert.Equal(6, control.Width);
        Assert.Equal(3, control.Height);
    }
}
