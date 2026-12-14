using T3.Core.Settings.ControlSurfaces;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Pure mapping logic for control-surface learn mode ("Map a parameter"): turns the parameter the
/// user touched into the control that represents it. Kept free of editor types so it can be unit
/// tested directly.
/// </summary>
public static class ControlSurfaceLearnMapper
{
    /// <summary>The value kinds learn mode knows how to represent on the dashboard.</summary>
    public enum LearnValueType
    {
        Float,
        Bool,
    }

    /// <summary>Everything needed to create (or retype) a control for a learned parameter.</summary>
    public sealed record LearnPlan(ControlSurfaceControlType Type,
                                   int Width,
                                   int Height,
                                   ControlSurfaceBindingMode Mode,
                                   float Minimum,
                                   float Maximum,
                                   string Label);

    /// <summary>
    /// Plans the control for a learned parameter. Returns null for value kinds that have no
    /// dashboard widget yet, so the caller can report that learn mode cannot map them.
    /// </summary>
    public static LearnPlan? Plan(LearnValueType valueType, float currentValue, string inputName)
    {
        var label = ShortenInputName(inputName);
        return valueType switch
        {
            LearnValueType.Float => new LearnPlan(ControlSurfaceControlType.Fader,
                                                  Width: 3,
                                                  Height: 2,
                                                  ControlSurfaceBindingMode.Continuous,
                                                  Math.Min(0f, currentValue),
                                                  Math.Max(1f, currentValue),
                                                  label),
            LearnValueType.Bool => new LearnPlan(ControlSurfaceControlType.Toggle,
                                                 Width: 2,
                                                 Height: 2,
                                                 ControlSurfaceBindingMode.Toggle,
                                                 0f,
                                                 1f,
                                                 label),
            _ => null,
        };
    }

    /// <summary>Parameter names are hierarchical paths such as "Transform/Scale"; only the leaf is shown.</summary>
    public static string ShortenInputName(string inputName)
    {
        var name = string.IsNullOrWhiteSpace(inputName) ? "Control" : inputName.Trim();
        var separator = name.LastIndexOf('/');
        var leaf = separator >= 0 ? name[(separator + 1)..] : name;
        return leaf.Length == 0 ? "Control" : leaf;
    }
}
