using T3.Core.Settings.ControlSurfaces;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Converts between a widget's stored placement (grid cells or normalized bounds) and the
/// normalized rectangle the drag-and-drop page canvas works in. Pure math so the canvas
/// snapping and clamping can be unit tested without an editor.
/// </summary>
public static class ControlSurfaceCanvasGeometry
{
    public static ControlSurfaceBounds ToNormalizedBounds(ControlSurfaceControl control, int columns, int rows)
    {
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);
        if (control.Bounds is { } bounds)
            return Copy(bounds);

        return new ControlSurfaceBounds
                   {
                       X = control.X / (float)columns,
                       Y = control.Y / (float)rows,
                       Width = control.Width / (float)columns,
                       Height = control.Height / (float)rows,
                   };
    }

    /// <summary>
    /// Writes a normalized rectangle back to the widget. Free-placed widgets keep normalized
    /// bounds; grid widgets snap to whole cells with at least one cell in each direction.
    /// </summary>
    public static void ApplyNormalizedBounds(ControlSurfaceControl control,
                                             ControlSurfaceBounds bounds,
                                             int columns,
                                             int rows)
    {
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);
        if (control.Bounds != null)
        {
            var clamped = Copy(bounds);
            Clamp(clamped);
            control.Bounds = clamped;
            return;
        }

        var width = Math.Clamp((int)MathF.Round(bounds.Width * columns), 1, columns);
        var height = Math.Clamp((int)MathF.Round(bounds.Height * rows), 1, rows);
        control.Width = width;
        control.Height = height;
        control.X = Math.Clamp((int)MathF.Round(bounds.X * columns), 0, columns - width);
        control.Y = Math.Clamp((int)MathF.Round(bounds.Y * rows), 0, rows - height);
    }

    public static void Clamp(ControlSurfaceBounds bounds)
    {
        bounds.Width = Math.Clamp(bounds.Width, 0.01f, 1f);
        bounds.Height = Math.Clamp(bounds.Height, 0.01f, 1f);
        bounds.X = Math.Clamp(bounds.X, 0f, 1f - bounds.Width);
        bounds.Y = Math.Clamp(bounds.Y, 0f, 1f - bounds.Height);
    }

    public static ControlSurfaceBounds Copy(ControlSurfaceBounds bounds)
    {
        return new ControlSurfaceBounds
                   {
                       X = bounds.X,
                       Y = bounds.Y,
                       Width = bounds.Width,
                       Height = bounds.Height,
                   };
    }
}
