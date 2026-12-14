#nullable enable
using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using T3.Core.Operator;
using T3.Core.Settings;
using T3.Core.Settings.ControlSurfaces;

namespace T3.Editor.UiModel.Commands.ControlSurfaces;

/// <summary>
/// Undoable mutation of one composition-owned control-surface layout. The command snapshots the
/// layout as JSON before the caller's mutation runs, captures the mutated result as the redo
/// state on first execution, and restores a snapshot by replacing the layout instance inside
/// CompositionSettings.ControlSurfaces. Views re-resolve their layout reference by id after
/// every undo and redo, so replacement is safe as long as nothing keeps stale control objects.
/// </summary>
public sealed class ChangeControlSurfaceLayoutCommand : ICommand
{
    private readonly Func<CompositionSettings?> _settingsProvider;
    private readonly Guid _layoutId;
    private readonly JToken _before;
    private readonly Action _mutation;
    private JToken? _after;

    public string Name => "Change Control Surface Layout";
    public bool IsUndoable => true;

    public ChangeControlSurfaceLayoutCommand(Instance composition, ControlSurfaceLayout layout, Action mutation)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(layout);
        _mutation = mutation ?? throw new ArgumentNullException(nameof(mutation));
        _layoutId = layout.Id;
        _before = JToken.FromObject(layout);
        _settingsProvider = () => composition.Symbol.CompositionSettings;
    }

    public void Do()
    {
        if (_after != null)
        {
            Apply(_after);
            return;
        }

        _mutation();
        var layout = FindLayout();
        if (layout != null)
            _after = JToken.FromObject(layout);
    }

    public void Undo()
    {
        Apply(_before);
    }

    private void Apply(JToken snapshot)
    {
        var layouts = _settingsProvider()?.ControlSurfaces;
        if (layouts == null)
            return;

        var index = layouts.FindIndex(layout => layout.Id == _layoutId);
        if (index < 0)
            return;

        var restored = snapshot.ToObject<ControlSurfaceLayout>();
        if (restored == null)
            return;

        layouts[index] = restored;
    }

    private ControlSurfaceLayout? FindLayout()
        => _settingsProvider()?.ControlSurfaces?.FirstOrDefault(layout => layout.Id == _layoutId);
}
