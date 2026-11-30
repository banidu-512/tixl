using System;
using System.Collections.Generic;

namespace T3.Core.DataTypes;

/// <summary>Every place the optimizer writes dark samples: the distance-scaled approach into a
/// shape and the single shutter-close sample at a shape exit. Split out so the blanking policy
/// has one home to change, instead of being scattered through the corner and tour code.</summary>
public static partial class LaserOptimizerTransforms
{
    /// <summary>
    /// Inserts one blank sample at the point a lit run exits before the path jumps away. Generators
    /// often place their blank approach at the *target* of the jump, so the DAC gets a single
    /// sample to travel the whole gap; the diode is still open for the first part of it and the
    /// wall shows a faint line the preview draws only as a jump hint. One dark sample at the exit
    /// gives the shutter time to close before the mirrors move.
    /// </summary>
    private static void EnsureShutterCloses(LaserPoint[] output, ref int outputCount, Scratch scratch)
    {
        if (outputCount < 2)
            return;

        const float minimumJump = 32f;
        var capacity = Math.Max(outputCount * 2, 4096);
        if (scratch.Temp.Length < capacity)
            scratch.Temp = new LaserPoint[capacity];

        var temp = scratch.Temp;
        var write = 0;
        for (var read = 0; read < outputCount && write < temp.Length; read++)
        {
            var point = output[read];
            if (read > 0 && point.I <= 0 && output[read - 1].I > 0)
            {
                var previous = output[read - 1];
                var dx = (float)(point.X - previous.X);
                var dy = (float)(point.Y - previous.Y);
                if (MathF.Sqrt(dx * dx + dy * dy) > minimumJump && write < temp.Length)
                    temp[write++] = LaserPoint.CreateBlanked(previous.X, previous.Y);
            }

            if (write < temp.Length)
                temp[write++] = point;
        }

        if (scratch.Output.Length < write)
            scratch.Output = new LaserPoint[Math.Max(write, 4096)];
        Array.Copy(temp, scratch.Output, write);
        outputCount = write;
    }

    /// <summary>
    /// Blanked approach to a shape start. The beam must always be off while moving between two
    /// shapes - otherwise nearby shapes get connected by a lit line, and dot-like single points
    /// would burn strokes to their neighbours. The blanked samples are distributed along the
    /// travel line so the scanners track a ramp instead of a single-sample step (a step is a
    /// maximal-acceleration demand that rings the galvos - the opposite of longevity), with the
    /// last samples held at the target so the scanners settle before the beam turns on.
    /// Sub-pixel moves are skipped: the beam is already at the target.
    /// </summary>
    private static void InsertBlankingIfNeeded(
        LaserPoint[] output, ref int outputCount,
        int fromX, int fromY, int toX, int toY,
        float maxJumpDistance, int blankingDelayPoints, int transitionPoints)
    {
        if (outputCount == 0)
            return;

        if (!float.IsFinite(maxJumpDistance) || maxJumpDistance <= 0)
            return;

        // Cast to float before squaring: int dx*dx overflows for jumps beyond 46341 units and the
        // negative result silently skipped blanking on exactly the full-field jumps that need it
        // most (same bug as in LaserSafetyTransforms).
        var dx = (float)(toX - fromX);
        var dy = (float)(toY - fromY);
        var distance = MathF.Sqrt(dx * dx + dy * dy);

        if (distance < 0.5f)
            return;

        // A real jump always draws at least ONE dark sample at the target: without it the beam
        // travels lit and separate shapes chain into lines - a dot ring rendered as a connected
        // circle was exactly this at a zero blanking delay. The delay knob scales the settle
        // beyond that minimum, it never gates it.
        if (blankingDelayPoints <= 0)
        {
            if (outputCount < output.Length)
                output[outputCount++] = LaserPoint.CreateBlanked(toX, toY);
            return;
        }

        var blankCount = (int)MathF.Ceiling(distance / maxJumpDistance * blankingDelayPoints);
        blankCount = Math.Clamp(blankCount, 1, blankingDelayPoints);

        // Most samples ramp along the path, the rest settle at the target. One sample alone
        // cannot both ramp and settle - keep it as a pure settle like the classic blanking shift.
        var settleCount = Math.Min(2, blankCount - 1);
        var rampCount = blankCount - settleCount;

        for (var b = 1; b <= rampCount && outputCount < output.Length; b++)
        {
            var t = b / (float)(rampCount + 1);
            output[outputCount++] = LaserPoint.CreateBlanked(
                (int)MathF.Round(fromX + dx * t),
                (int)MathF.Round(fromY + dy * t));
        }

        for (var s = 0; s < settleCount && outputCount < output.Length; s++)
            output[outputCount++] = LaserPoint.CreateBlanked(toX, toY);

        // The transition hold: extra blanked samples parked on the shape's entry point - the
        // time the scanners get for the jump before the beam opens, independent of the
        // distance-scaled ramp above.
        for (var t = 0; t < transitionPoints && outputCount < output.Length; t++)
            output[outputCount++] = LaserPoint.CreateBlanked(toX, toY);
    }
}

