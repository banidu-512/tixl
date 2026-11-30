#nullable enable
using System;
using ImGuiNET;
using T3.Core.DataTypes;
using T3.Core.Output;
using T3.Editor.Gui.Styling;
using T3.Editor.Gui.UiHelpers;
using Vector2 = System.Numerics.Vector2;
using Color = T3.Core.DataTypes.Vector.Color;

namespace T3.Editor.Gui.Windows.OutputSetup;

/// <summary>
/// Optional diagnostic overlay for a laser output preview: the raw camera pull (what the optimizer
/// received) under the streamed frame, blank samples in red, fast steps in orange, and the frame
/// seam in green. The normal preview is the wall; this draws the bookkeeping behind it - which
/// sample is blank, where the beam jumps, and where the loop closes. Off by default.
/// </summary>
internal static class LaserDebugDraw
{
    public static bool Enabled;

    /// <summary>Reused step-length buffer: the overlay runs every UI frame while enabled.</summary>
    private static float[] _steps = new float[4096];

    public static void Draw(ImDrawListPtr dl, Vector2 min, Vector2 max, OutputDefinition output, LaserFrame frame, float fade)
    {
        var uiScale = T3Ui.UiScaleFactor;
        var inset = 3f * uiScale;
        var side = MathF.Min(max.X - min.X, max.Y - min.Y) - 2f * inset;
        if (side < 40f || fade <= 0.001f)
            return;

        var center = (min + max) * 0.5f;
        var half = side * 0.5f;
        var scale = half / 32767f;
        Vector2 Map(int x, int y) => new(center.X + x * scale, center.Y - y * scale);

        var points = frame.Points;
        if (points == null)
            return;

        var count = Math.Min(frame.Count, points.Length);
        if (count <= 0)
            return;

        dl.PushClipRect(min, max, true);

        DrawRawUnderlay(dl, output, Map, fade);

        // Sample dots: lit as light dots, blanked as red dots. A blank is the only thing that can
        // interrupt the beam, so seeing zero red dots proves the line is continuous.
        var dotStride = 1 + count / 900;
        var blanks = 0;
        var runs = 0;
        var wasLit = false;
        for (var i = 0; i < count; i++)
        {
            if (points[i].I > 0)
            {
                if (!wasLit)
                    runs++;
                wasLit = true;
            }
            else
            {
                blanks++;
                wasLit = false;
            }
        }

        for (var i = 0; i < count; i += dotStride)
        {
            var p = points[i];
            var pos = Map(p.X, p.Y);
            if (p.I > 0)
                dl.AddCircleFilled(pos, MathF.Max(0.8f * uiScale, 1.1f), UiColors.ForegroundFull.Fade(0.55f * fade));
            else
                dl.AddCircleFilled(pos, MathF.Max(1.4f * uiScale, 2f), new Color(1f, 0.22f, 0.18f, 1f).Fade(0.95f * fade));
        }

        // Step lengths: the median sample step is the drawing speed. Steps well above it are the
        // places a galvo lags or overshoots - the candidates for wall artefacts.
        var stepCount = 0;
        var maxStep = 0f;
        var maxStepAt = -1;
        for (var i = 1; i < count; i++)
        {
            if (points[i].I <= 0 || points[i - 1].I <= 0)
                continue;

            var d = Distance(points[i - 1], points[i]);
            if (stepCount < _steps.Length)
                _steps[stepCount++] = d;
            if (d > maxStep)
            {
                maxStep = d;
                maxStepAt = i;
            }
        }

        var median = 0f;
        if (stepCount > 0)
        {
            Array.Sort(_steps, 0, stepCount);
            median = _steps[stepCount / 2];
        }

        for (var i = 1; i < count; i++)
        {
            if (points[i].I <= 0 || points[i - 1].I <= 0)
                continue;

            var d = Distance(points[i - 1], points[i]);
            if (median <= 0f || d < median * 2.5f)
                continue;

            var hot = d > median * 5f;
            var color = hot
                            ? new Color(1f, 0.2f, 0.15f, 1f).Fade(0.95f * fade)
                            : new Color(1f, 0.62f, 0.12f, 1f).Fade(0.9f * fade);
            dl.AddLine(Map(points[i - 1].X, points[i - 1].Y), Map(points[i].X, points[i].Y),
                       color, MathF.Max(1.6f * uiScale, 2f));
        }

        // The loop seam: the last lit sample to the first. On a closed shape this is the one place
        // the beam leaves and re-enters the frame, so it is where a wall gap usually appears.
        var firstLit = -1;
        var lastLit = -1;
        for (var i = 0; i < count; i++)
        {
            if (points[i].I <= 0)
                continue;
            if (firstLit < 0)
                firstLit = i;
            lastLit = i;
        }

        var seam = 0f;
        if (firstLit >= 0 && lastLit >= 0)
        {
            seam = Distance(points[lastLit], points[firstLit]);
            var seamPos = Map(points[firstLit].X, points[firstLit].Y);
            dl.AddCircle(seamPos, MathF.Max(3f * uiScale, 4f), new Color(0.35f, 1f, 0.45f, 1f).Fade(0.95f * fade),
                         0, MathF.Max(1.2f * uiScale, 1.5f));
        }

        if (maxStepAt > 0 && median > 0f && maxStep > median * 2.5f)
        {
            var at = Map(points[maxStepAt].X, points[maxStepAt].Y);
            dl.AddCircle(at, MathF.Max(3.5f * uiScale, 5f), new Color(1f, 0.2f, 0.15f, 1f).Fade(0.95f * fade),
                         0, MathF.Max(1.2f * uiScale, 1.5f));
        }

        if (side > 120f)
        {
            var fontSize = MathF.Max(8f, ImGui.GetFontSize() * 0.7f);
            var p0 = new Vector2(min.X + 5f * uiScale, min.Y + 4f * uiScale);
            var p1 = new Vector2(p0.X, p0.Y + fontSize + 2f * uiScale);
            dl.AddText(ImGui.GetFont(), fontSize, p0, UiColors.ForegroundFull.Fade(0.9f * fade),
                       $"{count} pts · {blanks} blank · {runs} runs");
            dl.AddText(ImGui.GetFont(), fontSize, p1, UiColors.ForegroundFull.Fade(0.9f * fade),
                       $"step {maxStep:0} · seam {seam:0} · med {median:0}");
        }

        dl.PopClipRect();
    }

    private static void DrawRawUnderlay(ImDrawListPtr dl, OutputDefinition output, Func<int, int, Vector2> map, float fade)
    {
        var raw = LaserDriver.GetRawFrame(output);
        if (raw.Length < 2)
            return;

        var stride = 1 + raw.Length / 3000;
        var color = new Color(0.35f, 0.55f, 0.85f, 1f).Fade(0.35f * fade);
        var prev = -1;
        for (var i = 0; i < raw.Length; i += stride)
        {
            if (raw[i].I <= 0)
            {
                prev = -1;
                continue;
            }

            if (prev >= 0)
                dl.AddLine(map(raw[prev].X, raw[prev].Y), map(raw[i].X, raw[i].Y), color, 1f);

            prev = i;
        }
    }

    private static float Distance(in LaserPoint a, in LaserPoint b)
    {
        var dx = (float)b.X - a.X;
        var dy = (float)b.Y - a.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
