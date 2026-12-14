using System;
using System.Collections.Generic;
using System.Linq;
using T3.Core.Operator;
using T3.Core.Operator.Slots;
using T3.Core.Settings;
using T3.Core.Settings.ControlSurfaces;
using T3.Core.DataTypes;
using T3.Editor.Gui.Windows;
using T3.Editor.Gui.Windows.Layouts;
using T3.Editor.UiModel;
using T3.Editor.UiModel.Commands;
using T3.Editor.UiModel.Commands.ControlSurfaces;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Pins the selected graph operators to the composition's control-surface dashboard: each operator
/// with a texture or command output gets a Viewer widget showing its live output (like pinning to
/// the output view). Parameter-level "Add to dashboard" (<see cref="AddParameterToDashboard"/>)
/// adds one specific parameter instead. Creates the composition's first layout when none exists
/// yet. The whole change is a single undo step.
/// </summary>
public static class ControlSurfaceQuickAdd
{
    public static bool HasFloatInputs(Instance instance)
    {
        return instance.SymbolChild.Inputs.Values.Any(input => input.Value is InputValue<float> value && float.IsFinite(value.Value));
    }

    public static string AddInstancesToDashboard(Instance composition, IReadOnlyList<Instance> instances)
    {
        if (composition == null || instances.Count == 0)
            return "Select an operator first.";

        var settings = composition.Symbol.CompositionSettings ??= new CompositionSettings();
        settings.ControlSurfaces ??= [];
        var layout = settings.ControlSurfaces.FirstOrDefault();

        if (layout == null)
        {
            layout = new ControlSurfaceLayout
                     {
                         Name = "Control Surface",
                         Pages = [new ControlSurfacePage()],
                     };
            settings.ControlSurfaces.Add(layout);
        }

        var page = layout.Pages.FirstOrDefault() ?? new ControlSurfacePage();

        UndoRedoStack.AddAndExecute(new ChangeControlSurfaceLayoutCommand(composition, layout,
                                                                         () => AddViewers(composition, layout, page, instances)));
        composition.Symbol.GetSymbolUi().FlagAsModified();
        RevealControlSurfacesWindow();
        return $"Added a viewer for the selected operator(s) to \"{layout.Name}\".";
    }

    /// <summary>
    /// Adds a single float parameter to the composition's dashboard as a bound fader.
    /// Backs the parameter editor's right-click "Add to dashboard" action.
    /// </summary>
    public static string AddParameterToDashboard(Instance composition, Instance parameterInstance, Guid inputId)
    {
        if (composition == null || parameterInstance == null)
            return "No parameter selected.";

        var symbolInput = parameterInstance.SymbolChild.Inputs.Values
                             .FirstOrDefault(input => input.Id == inputId);
        if (symbolInput?.Value is not InputValue<float> floatValue || !float.IsFinite(floatValue.Value))
            return "Only float parameters can be added to the dashboard.";

        var settings = composition.Symbol.CompositionSettings ??= new CompositionSettings();
        settings.ControlSurfaces ??= [];
        var layout = settings.ControlSurfaces.FirstOrDefault();

        if (layout == null)
        {
            layout = new ControlSurfaceLayout
                     {
                         Name = "Control Surface",
                         Pages = [new ControlSurfacePage()],
                     };
            settings.ControlSurfaces.Add(layout);
        }

        var page = layout.Pages.FirstOrDefault() ?? new ControlSurfacePage();

        UndoRedoStack.AddAndExecute(new ChangeControlSurfaceLayoutCommand(composition, layout,
                                                                         () => AddFader(composition, layout, page,
                                                                                        parameterInstance.SymbolChildId, inputId,
                                                                                        symbolInput.Name, floatValue.Value)));
        composition.Symbol.GetSymbolUi().FlagAsModified();
        RevealControlSurfacesWindow();
        return $"Added \"{symbolInput.Name}\" to \"{layout.Name}\".";
    }

    /// <summary>
    /// Makes the Control Surfaces window visible after a successful quick-add, so the user sees
    /// where the widget landed instead of a silent log line. When the surface is detached into its
    /// own window, that window is raised (and un-minimized) so the new widget's flash is on screen.
    /// </summary>
    private static void RevealControlSurfacesWindow()
    {
        foreach (var window in WindowManager.GetAllWindows())
        {
            if (window is ControlSurfaceWindow)
                window.Config.Visible = true;
        }

        ControlSurfaceNativeWindow.RaiseDetachedWindow();
    }

    private static void AddFader(Instance composition,
                                 ControlSurfaceLayout layout,
                                 ControlSurfacePage page,
                                 Guid childId,
                                 Guid inputId,
                                 string name,
                                 float value)
    {
        if (!layout.Pages.Contains(page))
            page = layout.Pages.FirstOrDefault() ?? new ControlSurfacePage();

        var alreadyBound = layout.Pages.SelectMany(candidate => candidate.Controls)
                                 .Any(control => control.Binding != null
                                                 && control.Binding.CompositionChildId == childId
                                                 && control.Binding.InputId == inputId);
        if (alreadyBound)
            return;

        var (x, y) = FindFreePosition(page, 3, 2);
        var control = new ControlSurfaceControl
                          {
                              Label = name,
                              Type = ControlSurfaceControlType.Fader,
                              X = x,
                              Y = y,
                              Width = 3,
                              Height = 2,
                              Binding = new ControlSurfaceBinding
                                        {
                                            CompositionChildId = childId,
                                            InputId = inputId,
                                            Mode = ControlSurfaceBindingMode.Continuous,
                                            Minimum = MathF.Min(0, value),
                                            Maximum = MathF.Max(1, value),
                                        },
                          };
        page.Controls.Add(control);
        ControlSurfaceWindow.RecentlyAddedControlIds.Add(control.Id);
    }

    /// <summary>
    /// Adds one Viewer widget per operator that has a texture output, bound to that output —
    /// the dashboard equivalent of pointing the output view at the op (orbit/pan/zoom included).
    /// </summary>
    private static void AddViewers(Instance composition,
                                   ControlSurfaceLayout layout,
                                   ControlSurfacePage page,
                                   IReadOnlyList<Instance> instances)
    {
        if (!layout.Pages.Contains(page))
            page = layout.Pages.FirstOrDefault() ?? new ControlSurfacePage();

        var existingViewers = layout.Pages.SelectMany(candidate => candidate.Controls)
                                  .Where(control => control.Type == ControlSurfaceControlType.Viewer && control.Binding != null)
                                  .Select(control => (control.Binding!.CompositionChildId, control.Binding.InputId))
                                  .ToHashSet();

        foreach (var instance in instances)
        {
            // Render operators (e.g. [DrawMesh]) expose a command list rather than a texture; the
            // viewer renders it through CommandOutputUi either way.
            var output = instance.Outputs.FirstOrDefault(slot => slot is Slot<Texture2D> or Slot<T3.Core.DataTypes.Command>);
            if (output is null)
                continue;

            if (existingViewers.Contains((instance.SymbolChildId, output.Id)))
                continue;

            var (x, y) = FindFreePosition(page, 4, 3);
            var control = new ControlSurfaceControl
                          {
                              Label = instance.SymbolChild.ReadableName,
                              Type = ControlSurfaceControlType.Viewer,
                              X = x,
                              Y = y,
                              Width = 4,
                              Height = 3,
                              Binding = new ControlSurfaceBinding
                                        {
                                            CompositionChildId = instance.SymbolChildId,
                                            InputId = output.Id,
                                            Mode = ControlSurfaceBindingMode.ReadOnly,
                                            Minimum = 0,
                                            Maximum = 1,
                                        },
                          };
            page.Controls.Add(control);
            existingViewers.Add((instance.SymbolChildId, output.Id));
            ControlSurfaceWindow.RecentlyAddedControlIds.Add(control.Id);
        }
    }

    private static (int X, int Y) FindFreePosition(ControlSurfacePage page, int width, int height)
    {
        var columns = Math.Max(1, page.GridColumns);
        var rows = Math.Max(1, page.GridRows);

        for (var y = 0; y + height <= rows; y++)
        for (var x = 0; x + width <= columns; x++)
        {
            var overlaps = page.Controls.Any(control => x < control.X + control.Width
                                                        && control.X < x + width
                                                        && y < control.Y + control.Height
                                                        && control.Y < y + height);
            if (!overlaps)
                return (x, y);
        }

        // No free slot: grow the page (up to the validator's limit) and use the new bottom row.
        var newY = Math.Min(rows, ControlSurfaceLayoutValidator.MaximumGridSize - height);
        page.GridRows = Math.Min(ControlSurfaceLayoutValidator.MaximumGridSize, rows + height);
        return (0, newY);
    }
}
