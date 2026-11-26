#nullable enable
using System;
using ImGuiNET;
using T3.Core.Output;
using T3.Editor.Gui.Styling;
using Vector2 = System.Numerics.Vector2;

namespace T3.Editor.Gui.Windows.OutputSetup;

/// <summary>
/// The laser seen from the side: the scanner aperture as nested wedges — the model's maximum scan
/// angle and its suggested show angle — reaching a surface edge on the right, with the output's own
/// safe-zone angle drawn between them once it sits apart from the suggestion. Angles are the
/// natural laser quantity (the beam travels; there is no throw distance to measure), so the labels
/// are degrees and the safe-zone fit reads as coverage of the field.
/// </summary>
internal static class LaserSideView
{
    public static void Draw(OutputDefinition output, LaserProjectorPresets.Preset? spec)
    {
        // No model, or one that publishes no maximum: the section's hint line carries the message.
        if (spec is not { MaxScanAngleDeg: > 0 } model)
            return;

        var scale = T3Ui.UiScaleFactor;
        var width = ImGui.GetContentRegionAvail().X;
        var height = MathF.Round(DrawHeight * scale);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        var end = ImGui.GetCursorScreenPos();
        if (width < 200 * scale)
            return;

        var maxHalf = MathF.Min(model.MaxScanAngleDeg, MaxDrawnAngleDeg) * 0.5f * MathF.PI / 180;
        var suggestedHalf = MathF.Min(model.SuggestedScanAngleDeg, model.MaxScanAngleDeg) * 0.5f * MathF.PI / 180;

        // The output's own zone angle, drawn only when it differs visibly from the suggestion.
        float? zoneAngle = null;
        if (output.LaserProcessing is { } processing)
        {
            var fitted = Math.Clamp(model.SuggestedScanAngleDeg / model.MaxScanAngleDeg, 0f, 1f);
            var actual = Math.Clamp(processing.Safety.SafeZoneWidth / 65534f, 0f, 1f);
            if (MathF.Abs(actual - fitted) > 0.01f)
                zoneAngle = actual * model.MaxScanAngleDeg;
        }

        // One scale for both directions so the drawn angles are true. The apex sits left; every
        // wedge edge lands on the surface line at x = screenX with y = centre ± reach·tan(half).
        var left = 26 * scale;
        var right = 64 * scale;
        var reach = MathF.Max(width - left - right, 60 * scale);
        var verticalBudget = height * 0.5f - 8 * scale;
        var metresToPx = MathF.Min(1f, verticalBudget / (reach * MathF.Tan(maxHalf)));
        var apex = new Vector2(MathF.Round(origin.X + left), MathF.Round(origin.Y + height * 0.5f));
        var screenX = MathF.Round(apex.X + reach * metresToPx);
        float EdgeY(float halfAngle) => apex.Y + (screenX - apex.X) * MathF.Tan(halfAngle);

        var dl = ImGui.GetWindowDrawList();
        var muted = UiColors.TextMuted;

        // The surface edge and the optical axis.
        var topY = EdgeY(maxHalf);
        var bottomY = EdgeY(-maxHalf);
        dl.AddLine(new Vector2(screenX, topY), new Vector2(screenX, bottomY), UiColors.ForegroundFull.Fade(0.4f),
                   MathF.Max(1, MathF.Round(2 * scale)));
        dl.AddLine(apex, new Vector2(screenX + 14 * scale, apex.Y), muted.Fade(0.5f));

        // The scanner body.
        var body = new Vector2(MathF.Round(13 * scale), MathF.Round(9 * scale));
        dl.AddRectFilled(new Vector2(apex.X - body.X, apex.Y - body.Y * 0.5f),
                         new Vector2(apex.X, apex.Y + body.Y * 0.5f), muted, 2 * scale);

        // Maximum aperture: faint filled wedge with the field's edges.
        dl.AddTriangleFilled(apex, new Vector2(screenX, topY), new Vector2(screenX, bottomY), UiColors.ForegroundFull.Fade(0.06f));
        dl.AddLine(apex, new Vector2(screenX, topY), UiColors.ForegroundFull.Fade(0.3f));
        dl.AddLine(apex, new Vector2(screenX, bottomY), UiColors.ForegroundFull.Fade(0.3f));

        // Suggested show angle: the green wedge — what a show is meant to use.
        var sugTopY = EdgeY(suggestedHalf);
        var sugBottomY = EdgeY(-suggestedHalf);
        dl.AddTriangleFilled(apex, new Vector2(screenX, sugTopY), new Vector2(screenX, sugBottomY), UiColors.StatusOkay.Fade(0.12f));
        dl.AddLine(apex, new Vector2(screenX, sugTopY), UiColors.StatusOkay.Fade(0.7f), MathF.Max(1, MathF.Round(1.5f * scale)));
        dl.AddLine(apex, new Vector2(screenX, sugBottomY), UiColors.StatusOkay.Fade(0.7f), MathF.Max(1, MathF.Round(1.5f * scale)));

        // The output's own zone, when it sits apart from the suggestion: thin bright edges.
        if (zoneAngle is { } zone)
        {
            var zoneHalf = MathF.Min(zone, model.MaxScanAngleDeg) * 0.5f * MathF.PI / 180;
            dl.AddLine(apex, new Vector2(screenX, EdgeY(zoneHalf)), UiColors.StatusActivated, MathF.Max(1, MathF.Round(1.5f * scale)));
            dl.AddLine(apex, new Vector2(screenX, EdgeY(-zoneHalf)), UiColors.StatusActivated, MathF.Max(1, MathF.Round(1.5f * scale)));
        }

        // Labels: the two spec angles beside the surface edge's ends, the coverage under the axis.
        var font = Fonts.FontSmall;
        var label = $"{model.MaxScanAngleDeg:0.#}\u00b0";
        var labelSize = ImGui.CalcTextSize(label);
        dl.AddText(font, font.FontSize, new Vector2(screenX + 4 * scale, MathF.Min(topY, apex.Y - labelSize.Y * 0.5f)), muted, label);
        label = $"{model.SuggestedScanAngleDeg:0.#}\u00b0";
        dl.AddText(font, font.FontSize, new Vector2(screenX + 4 * scale, Math.Clamp(sugTopY - labelSize.Y * 0.5f, origin.Y, origin.Y + height - labelSize.Y)), UiColors.StatusOkay, label);

        var coverage = MathF.Round(MathF.Min(model.SuggestedScanAngleDeg, model.MaxScanAngleDeg) / model.MaxScanAngleDeg * 100);
        label = $"{coverage:0}% of field";
        labelSize = ImGui.CalcTextSize(label);
        dl.AddText(font, font.FontSize, new Vector2(MathF.Round((apex.X + screenX) * 0.5f - labelSize.X * 0.5f),
                                                    MathF.Round(apex.Y + 6 * scale)), muted, label);

        ImGui.SetCursorScreenPos(end);
        ImGui.Dummy(Vector2.Zero);
    }

    private const float DrawHeight = 96;
    private const float MaxDrawnAngleDeg = 80;
}
