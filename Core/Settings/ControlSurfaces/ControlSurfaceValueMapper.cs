#nullable enable
using System;

namespace T3.Core.Settings.ControlSurfaces;

/// <summary>Maps a normalized dashboard value through a binding curve, range, and optional step.</summary>
public static class ControlSurfaceValueMapper
{
    public static float Map(float value, ControlSurfaceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        value = Math.Clamp(value, binding.Minimum, binding.Maximum);
        var range = binding.Maximum - binding.Minimum;
        if (range <= 0)
            return binding.Minimum;

        var normalized = (value - binding.Minimum) / range;
        normalized = binding.Curve switch
        {
            ControlSurfaceResponseCurve.Linear => normalized,
            ControlSurfaceResponseCurve.EaseIn => normalized * normalized,
            ControlSurfaceResponseCurve.EaseOut => 1 - (1 - normalized) * (1 - normalized),
            ControlSurfaceResponseCurve.SmoothStep => normalized * normalized * (3 - 2 * normalized),
            _ => throw new ArgumentOutOfRangeException(nameof(binding), binding.Curve, "Unsupported response curve."),
        };

        value = binding.Minimum + normalized * range;
        if (binding.Step > 0)
        {
            var steps = MathF.Round((value - binding.Minimum) / binding.Step, MidpointRounding.AwayFromZero);
            value = Math.Clamp(binding.Minimum + steps * binding.Step, binding.Minimum, binding.Maximum);
        }

        return value;
    }

    /// <summary>
    /// Mirrors a value within the binding range (its own inverse): composition writes receive the
    /// mirrored value while widget state and feedback keep the control-space position.
    /// </summary>
    public static float Invert(ControlSurfaceBinding binding, float value)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return binding.Minimum + binding.Maximum - Math.Clamp(value, binding.Minimum, binding.Maximum);
    }

    /// <summary>
    /// Maps a composition value back into widget space by undoing the binding curve (but not the
    /// range clamp), so editor-side feedback shows the widget position that would produce it.
    /// </summary>
    public static float Unmap(float value, ControlSurfaceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        var range = binding.Maximum - binding.Minimum;
        if (range <= 0)
            return binding.Minimum;

        var normalized = Math.Clamp((Math.Clamp(value, binding.Minimum, binding.Maximum) - binding.Minimum) / range, 0, 1);
        normalized = binding.Curve switch
        {
            ControlSurfaceResponseCurve.Linear => normalized,
            ControlSurfaceResponseCurve.EaseIn => MathF.Sqrt(normalized),
            ControlSurfaceResponseCurve.EaseOut => 1 - MathF.Sqrt(1 - normalized),
            ControlSurfaceResponseCurve.SmoothStep => InvertSmoothStep(normalized),
            _ => normalized,
        };

        return binding.Minimum + normalized * range;
    }

    /// <summary>Solves y = x²(3 - 2x) for x via five Newton iterations (y in [0, 1]).</summary>
    private static float InvertSmoothStep(float y)
    {
        var x = y;
        for (var iteration = 0; iteration < 5; iteration++)
        {
            var f = x * x * (3 - 2 * x) - y;
            var derivative = 6 * x * (1 - x);
            if (MathF.Abs(derivative) < 0.00001f)
                break;

            x -= f / derivative;
        }

        return Math.Clamp(x, 0, 1);
    }
}
