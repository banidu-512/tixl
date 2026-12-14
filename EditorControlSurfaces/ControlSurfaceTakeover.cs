#nullable enable
using System;
using T3.Core.Settings.ControlSurfaces;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Soft-takeover ("catch") and override rules for bidirectional widget bindings. A bound input
/// can also be driven by animation, OSC/MIDI mappings or other widgets; these rules decide when
/// a widget edit is allowed to write to the input and when it must yield.
/// </summary>
public static class ControlSurfaceTakeover
{
    /// <summary>
    /// Decides whether a widget's new raw value may be written to the bound input.
    /// Returns the value to write, or null when the widget must not write yet.
    /// </summary>
    /// <param name="mode">The binding's takeover mode.</param>
    /// <param name="caught">Whether the widget already caught the input (Catch mode only).</param>
    /// <param name="previousRaw">The widget's previous raw value in parameter space.</param>
    /// <param name="newRaw">The widget's new raw value in parameter space.</param>
    /// <param name="parameterValue">The input's current live value.</param>
    public static float? FilterWrite(ControlSurfaceTakeoverMode mode,
                                     bool caught,
                                     float previousRaw,
                                     float newRaw,
                                     float parameterValue)
    {
        switch (mode)
        {
            case ControlSurfaceTakeoverMode.Catch when !caught:
            {
                // Take control once the movement interval crosses the live value. While the
                // widget is not caught it displays the live value, so a drag that starts on the
                // displayed position catches immediately; a drag that never reaches the live
                // value stays ignored.
                var crosses = MathF.Min(previousRaw, newRaw) <= parameterValue
                              && parameterValue <= MathF.Max(previousRaw, newRaw);
                return crosses ? newRaw : null;
            }

            default:
                // Latest always writes; Override writes while active; caught Catch writes.
                return newRaw;
        }
    }

    /// <summary>
    /// True when the binding's live value should be mirrored into the widget display. While an
    /// Override is active the widget keeps showing its own last written value instead.
    /// </summary>
    public static bool ShouldMirrorLiveValue(ControlSurfaceBinding binding, bool overrideActive)
        => !(binding.TakeoverMode == ControlSurfaceTakeoverMode.Override && overrideActive);
}
