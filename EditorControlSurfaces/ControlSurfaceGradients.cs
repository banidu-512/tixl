#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;
using T3.Core.DataTypes;
using T3.Core.Settings.ControlSurfaces;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Compact JSON shape for browser-side gradient editing: steps carry a normalized position and an
/// RGBA float array, interpolation uses the <see cref="Gradient.Interpolations"/> names. One
/// serializer serves the layout payload annotation, browser writes, and the editor-to-browser mirror.
/// </summary>
public static class ControlSurfaceGradients
{
    /// <summary>Upper bound for browser-sent steps; the editor's own gradients have no such limit.</summary>
    public const int MaximumSteps = 64;

    /// <summary>Teal ramp shown before the bound input holds a gradient (mirrors the UI accent).</summary>
    public static Gradient CreateDefault() => new()
                                                  {
                                                      Interpolation = Gradient.Interpolations.Linear,
                                                      Steps =
                                                      [
                                                          new() { NormalizedPosition = 0, Color = new(0.07f, 0.07f, 0.09f, 1) },
                                                          new() { NormalizedPosition = 0.5f, Color = new(0, 0.62f, 0.72f, 1) },
                                                          new() { NormalizedPosition = 1, Color = new(0.94f, 0.97f, 0.96f, 1) },
                                                      ],
                                                  };

    public static string ToJson(Gradient? gradient)
    {
        if (gradient == null || gradient.Steps == null || gradient.Steps.Count == 0)
            gradient = CreateDefault();

        var steps = new List<Gradient.Step>(gradient!.Steps);
        steps.Sort((a, b) => a.NormalizedPosition.CompareTo(b.NormalizedPosition));

        var builder = new StringBuilder(256);
        builder.Append("{\"interpolation\":\"").Append(gradient.Interpolation).Append("\",\"steps\":[");
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            if (index > 0)
                builder.Append(',');

            builder.Append("{\"p\":").Append(Number(step.NormalizedPosition)).Append(",\"c\":[");
            builder.Append(Number(step.Color.X)).Append(',');
            builder.Append(Number(step.Color.Y)).Append(',');
            builder.Append(Number(step.Color.Z)).Append(',');
            builder.Append(Number(step.Color.W)).Append("]}");
        }

        builder.Append("]}");
        return builder.ToString();
    }

    /// <summary>Tolerant parse: interpolation falls back to Linear, positions clamp to 0-1, empty or
    /// malformed input yields the default ramp instead of a failure.</summary>
    public static Gradient TryParse(string? json)
    {
        var gradient = CreateDefault();
        if (string.IsNullOrWhiteSpace(json))
            return gradient;

        try
        {
            var root = JObject.Parse(json);
            if (root["interpolation"]?.Value<string>() is { } interpolationName
                && Enum.TryParse(interpolationName, ignoreCase: true, out Gradient.Interpolations interpolation))
            {
                gradient.Interpolation = interpolation;
            }

            if (root["steps"] is not JArray steps)
                return gradient;

            gradient.Steps.Clear();
            foreach (var stepToken in steps)
            {
                if (gradient.Steps.Count >= MaximumSteps)
                    break;

                var position = Math.Clamp(stepToken.Value<float?>("p") ?? 0, 0, 1);
                var colorArray = stepToken["c"] as JArray;
                var color = colorArray is { Count: >= 3 }
                                ? new System.Numerics.Vector4(
                                    Clamp01(colorArray[0].Value<float?>() ?? 0),
                                    Clamp01(colorArray[1].Value<float?>() ?? 0),
                                    Clamp01(colorArray[2].Value<float?>() ?? 0),
                                    Clamp01(colorArray.Count > 3 ? colorArray[3].Value<float?>() ?? 1 : 1))
                                : System.Numerics.Vector4.Zero;
                gradient.Steps.Add(new Gradient.Step { NormalizedPosition = position, Color = color, Id = Guid.NewGuid() });
            }

            if (gradient.Steps.Count == 0)
            {
                gradient.Steps.Clear();
                foreach (var step in CreateDefault().Steps)
                    gradient.Steps.Add(new Gradient.Step
                                           {
                                               NormalizedPosition = step.NormalizedPosition,
                                               Color = step.Color,
                                               Id = Guid.NewGuid(),
                                           });
            }

            gradient.SortHandles();
            return gradient;
        }
        catch
        {
            return CreateDefault();
        }
    }

    private static float Clamp01(float value) => Math.Clamp(value, 0, 1);

    private static string Number(float value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
