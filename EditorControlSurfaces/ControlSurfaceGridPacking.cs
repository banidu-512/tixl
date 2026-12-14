using T3.Core.Settings.ControlSurfaces;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Packs a page's grid widgets into a tight row-major layout: widgets keep their size and
/// reading order (top-to-bottom, left-to-right) while overlaps and stray gaps are removed.
/// Pure list math so the editor's Arrange action and its row growth can be unit tested without
/// an editor. Free-placed widgets (normalized bounds) are left untouched.
/// </summary>
public static class ControlSurfaceGridPacking
{
    /// <summary>
    /// True when two widgets overlap. Group panels are excluded: widgets are placed on top of
    /// them by design. With <paramref name="includeFreePlaced"/> the free-placed widgets join
    /// the check too - their normalized bounds are approximated as grid cells - so a stray
    /// free-placed card overlapping a grid card still triggers the auto-tidy.
    /// </summary>
    public static bool HasOverlaps(IList<ControlSurfaceControl> controls, bool includeFreePlaced = false)
    {
        if (controls == null || controls.Count < 2)
            return false;

        for (var i = 0; i < controls.Count; i++)
        {
            var a = controls[i];
            if (a.Type == ControlSurfaceControlType.Group || !IsGridControl(a, includeFreePlaced))
                continue;

            for (var j = i + 1; j < controls.Count; j++)
            {
                var b = controls[j];
                if (b.Type == ControlSurfaceControlType.Group || !IsGridControl(b, includeFreePlaced))
                    continue;

                var (aX, aY, aW, aH) = RectOf(a, includeFreePlaced);
                var (bX, bY, bW, bH) = RectOf(b, includeFreePlaced);
                var overlaps = aX < bX + bW && bX < aX + aW
                               && aY < bY + bH && bY < aY + aH;
                if (overlaps)
                    return true;
            }
        }

        return false;
    }

    private static bool IsGridControl(ControlSurfaceControl control, bool includeFreePlaced)
        => includeFreePlaced || control.Bounds == null;

    private static (int X, int Y, int Width, int Height) RectOf(ControlSurfaceControl control, bool includeFreePlaced)
    {
        if (includeFreePlaced && control.Bounds != null)
        {
            // Approximate the normalized bounds as grid cells for the intersection test.
            var x = (int)MathF.Round(control.Bounds.X * 12f);
            var y = (int)MathF.Round(control.Bounds.Y * 8f);
            var width = Math.Max(1, (int)MathF.Round(control.Bounds.Width * 12f));
            var height = Math.Max(1, (int)MathF.Round(control.Bounds.Height * 8f));
            return (x, y, width, height);
        }

        return (control.X, control.Y, control.Width, control.Height);
    }

    /// <summary>Reflows <paramref name="controls"/> in place and returns the row count the result needs.</summary>
    public static int Arrange(IList<ControlSurfaceControl> controls, int columns, int rows, int maximumRows)
    {
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);
        maximumRows = Math.Max(rows, maximumRows);
        if (controls.Count == 0)
            return rows;

        var occupied = new HashSet<(int X, int Y)>();

        // Reading order makes the result predictable: top-to-bottom, then left-to-right.
        // OrderBy is stable, so widgets sharing a position keep their list order.
        var ordered = controls.OrderBy(control => control.Y)
                              .ThenBy(control => control.X)
                              .ToList();

        foreach (var control in ordered)
        {
            if (control.Bounds != null)
                continue;

            var width = Math.Clamp(control.Width, 1, columns);
            var height = Math.Max(1, control.Height);
            var placed = false;

            // Row-major first fit over the occupancy map; scanning past the page's row count
            // grows the page instead of dropping the widget.
            for (var candidateY = 0; candidateY + height <= maximumRows && !placed; candidateY++)
            {
                for (var candidateX = 0; candidateX + width <= columns; candidateX++)
                {
                    if (IsOccupied(occupied, candidateX, candidateY, width, height))
                        continue;

                    control.X = candidateX;
                    control.Y = candidateY;
                    Claim(occupied, candidateX, candidateY, width, height);
                    if (candidateY + height > rows)
                        rows = candidateY + height;

                    placed = true;
                    break;
                }
            }

            if (!placed)
            {
                // The hard row limit is reached: stack the widget at the bottom edge.
                control.X = 0;
                control.Y = maximumRows - height;
                Claim(occupied, 0, control.Y, width, height);
                rows = maximumRows;
            }
        }

        return rows;
    }

    private static bool IsOccupied(HashSet<(int X, int Y)> occupied, int x, int y, int width, int height)
    {
        for (var cellY = y; cellY < y + height; cellY++)
        {
            for (var cellX = x; cellX < x + width; cellX++)
            {
                if (occupied.Contains((cellX, cellY)))
                    return true;
            }
        }

        return false;
    }

    private static void Claim(HashSet<(int X, int Y)> occupied, int x, int y, int width, int height)
    {
        for (var cellY = y; cellY < y + height; cellY++)
        {
            for (var cellX = x; cellX < x + width; cellX++)
            {
                occupied.Add((cellX, cellY));
            }
        }
    }
}
