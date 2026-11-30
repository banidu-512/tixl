#nullable enable
using System;
using System.Collections.Generic;
using T3.Core.DataTypes;

namespace T3.Core.Output;

/// <summary>
/// Calibration content that must travel through the FULL output pipeline (optimizer + safety,
/// colour delay included) - unlike <see cref="LaserTestFrame"/>, which is streamed around the
/// safety stage and therefore cannot show a colour-timing effect.
///
/// The colour square exists for one measurement: its four sides are four different colours and the
/// colour changes exactly at each corner. A geometric corner is the one landmark on the wall that
/// does not move when the colour timing is off, so an edge that lands on the corner means the colour
/// is aligned with the position; an edge that runs past it means the colour is early (or late).
/// A pure colour band on a straight line cannot be judged, because nothing there marks where the
/// colour was supposed to change.
/// </summary>
public static class LaserCalibrationPattern
{
    public const string ColorSquare = "ColorSquare";

    /// <summary>Channel level for the colour square. Full power clips the camera (and a saturated
    /// red diode blooms to white), which hides the very hue transition the pattern exists to show.</summary>
    public const int Dim = 20000;

    public static LaserPoint[]? Build(string name, int halfExtent = 20000, int samplesPerSide = 160)
        => string.Equals(name, ColorSquare, StringComparison.OrdinalIgnoreCase)
               ? BuildColorSquare(halfExtent, samplesPerSide)
               : null;

    /// <summary>Closed square, one saturated colour per side, colour changing at the corner samples.
    /// Starts with a short blanked hold so the beam opens on the corner instead of mid-jump.</summary>
    public static LaserPoint[] BuildColorSquare(int halfExtent = 20000, int samplesPerSide = 160)
    {
        var half = Math.Clamp(halfExtent, 2000, 32000);
        var samples = Math.Clamp(samplesPerSide, 24, 2000);

        var points = new List<LaserPoint>(samples * 4 + 16);

        // Blanked approach and settle at the start corner (the pipeline needs something to blank to).
        points.Add(LaserPoint.CreateBlanked(-half, -half));
        points.Add(LaserPoint.CreateBlanked(-half, -half));

        AppendSide(points, -half, -half, half, -half, samples, Dim, 0, 0);            // bottom: red
        AppendSide(points, half, -half, half, half, samples, 0, Dim, 0);              // right: green
        AppendSide(points, half, half, -half, half, samples, 0, 0, Dim);              // top: blue
        AppendSide(points, -half, half, -half, -half, samples, Dim, Dim, Dim);        // left: white

        // The final side ends exactly on the first corner: that sample carries white, while the
        // bottom side starts red - the loop seam is on a corner, where the colour is expected to
        // change anyway.
        return points.ToArray();
    }

    private static void AppendSide(List<LaserPoint> points, int x0, int y0, int x1, int y1, int samples,
                                   int r, int g, int b)
    {
        // Include the start corner, exclude the end corner: the next side owns it, so each corner
        // sample carries exactly one colour and the transition is one sample wide.
        for (var i = 0; i < samples; i++)
        {
            var t = i / (float)samples;
            var x = (int)MathF.Round(x0 + (x1 - x0) * t);
            var y = (int)MathF.Round(y0 + (y1 - y0) * t);
            points.Add(new LaserPoint(x, y, r, g, b));
        }
    }
}
