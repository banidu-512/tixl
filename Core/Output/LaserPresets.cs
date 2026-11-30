#nullable enable
using System;

namespace T3.Core.Output;

/// <summary>
/// The three scanner profiles the output setup offers instead of eight hand-tuned numbers. A preset
/// writes the whole coherent set (drawing speed, acceleration, settle times, blanking, colour
/// delay), so the knobs cannot be left in a combination that fights itself. The user can still
/// fine-tune afterwards; the preset picker then shows "Custom".
///
/// Names are by intent, not by rate: the rate comes from the plug, so the same preset means the
/// same look on a 20 k and a 30 k scanner.
/// </summary>
public static class LaserPresets
{
    public enum Preset
    {
        Sharp,
        Balanced,
        Fast,
        Custom,
    }

    public static readonly string[] Names = ["Sharp", "Balanced", "Fast", "Custom"];

    public static void Apply(Preset preset, LaserProcessingSettings settings)
    {
        var motion = settings.Motion;
        var optimizer = settings.Optimizer;
        var safety = settings.Safety;

        // Colour delay and soft close are shared by every preset: the delay is a hardware timing
        // compensation, and the soft-close fade darkened seams on closed shapes.
        safety.ColorDelayUs = LaserProcessingSettings.SafetySettings.DefaultColorDelayUs;
        optimizer.SoftClosePoints = 0;

        switch (preset)
        {
            case Preset.Sharp:
                // Slower beam, longer ramps, more blank settle: the corners get the most time.
                motion.DrawingSpeedUs = 110f;
                motion.DrawingAccelerationUs = 600f;
                motion.MotionResponseUs = 250f;
                motion.CornerSettleUs = 250f;
                motion.TransitionUs = 350f;
                optimizer.BlankingDelayPoints = 7;
                optimizer.CornerAnchorCount = 3;
                break;

            case Preset.Fast:
                // Faster beam, shorter ramps, less settle: more frames per second, softer corners.
                motion.DrawingSpeedUs = 75f;
                motion.DrawingAccelerationUs = 250f;
                motion.MotionResponseUs = 100f;
                motion.CornerSettleUs = 150f;
                motion.TransitionUs = 150f;
                optimizer.BlankingDelayPoints = 4;
                optimizer.CornerAnchorCount = 2;
                break;

            case Preset.Balanced:
            case Preset.Custom:
            default:
                motion.DrawingSpeedUs = LaserProcessingSettings.MotionSettings.DefaultDrawingSpeedUs;
                motion.DrawingAccelerationUs = LaserProcessingSettings.MotionSettings.DefaultDrawingAccelerationUs;
                motion.MotionResponseUs = LaserProcessingSettings.MotionSettings.DefaultMotionResponseUs;
                motion.CornerSettleUs = LaserProcessingSettings.MotionSettings.DefaultCornerSettleUs;
                motion.TransitionUs = LaserProcessingSettings.MotionSettings.DefaultTransitionUs;
                optimizer.BlankingDelayPoints = 5;
                optimizer.CornerAnchorCount = 3;
                break;
        }
    }

    /// <summary>The preset the current settings match, or <see cref="Preset.Custom"/> when any of
    /// its knobs has been changed by hand.</summary>
    public static Preset Detect(LaserProcessingSettings settings)
    {
        for (var i = 0; i < 3; i++)
        {
            var candidate = new LaserProcessingSettings();
            Apply((Preset)i, candidate);
            if (Matches(settings, candidate))
                return (Preset)i;
        }

        return Preset.Custom;
    }

    private static bool Matches(LaserProcessingSettings a, LaserProcessingSettings b)
    {
        var m = a.Motion;
        var n = b.Motion;
        return MathF.Abs(m.DrawingSpeedUs - n.DrawingSpeedUs) < 0.01f
               && MathF.Abs(m.DrawingAccelerationUs - n.DrawingAccelerationUs) < 0.01f
               && MathF.Abs(m.MotionResponseUs - n.MotionResponseUs) < 0.01f
               && MathF.Abs(m.CornerSettleUs - n.CornerSettleUs) < 0.01f
               && MathF.Abs(m.TransitionUs - n.TransitionUs) < 0.01f
               && a.Optimizer.BlankingDelayPoints == b.Optimizer.BlankingDelayPoints
               && a.Optimizer.CornerAnchorCount == b.Optimizer.CornerAnchorCount;
    }
}
