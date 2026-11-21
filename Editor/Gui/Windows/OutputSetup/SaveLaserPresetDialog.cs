#nullable enable
using ImGuiNET;
using T3.Core.Output;
using T3.Editor.UiModel.ProjectHandling;
using T3.Editor.Gui.Input;
using T3.Editor.Gui.Styling;
using T3.Editor.Gui.UiHelpers;

namespace T3.Editor.Gui.Windows.OutputSetup;

/// <summary>
/// Saves a laser plug's device values as a model preset, under a manufacturer and a model name. The same dialog
/// the projector models use: a rig often meets a projector nobody has catalogued, and typing its spec once makes
/// it a model for every later show.
/// </summary>
internal sealed class SaveLaserPresetDialog : ModalDialog
{
    /// <summary>Opens the dialog next frame, prefilled from the plug's current device settings.</summary>
    public void Show(LaserPlug plug)
    {
        var rate = LaserDriver.ResolvePlugScanRate(plug);
        _preset = new LaserProjectorPresets.Preset
                      {
                          Manufacturer = string.Empty,
                          Model = plug.Name,
                          SuggestedPps = rate,
                          ScanSpeedPps = rate,
                      };
        _plug = plug;
        _isFocusPending = true;
        ShowNextFrame();
    }

    public void Draw(LaserPlug plug)
    {
        if (_plug != plug)
            return;

        if (BeginDialog("Save Laser Projector Preset"))
        {
            // Focused once as the dialog opens: auto-focus holds the keyboard every frame it's asked, so no other field could be clicked.
            FormInputs.AddStringInput("Manufacturer", ref _preset.Manufacturer, placeHolder: "Kvant", autoFocus: _isFocusPending);
            _isFocusPending = false;
            FormInputs.AddStringInput("Model", ref _preset.Model, placeHolder: "ATOM XR 30 2.0");
            FormInputs.AddInt("Suggested pps", ref _preset.SuggestedPps, 0, 100000,
                              tooltip: "The rate the sequence and the safe zone should run at: what the projector's spec suggests, not its scanner's absolute rating.");
            FormInputs.AddInt("Scanner pps", ref _preset.ScanSpeedPps, 0, 100000,
                              tooltip: "The scanner's rated points per second, as the spec sheet states it.");
            FormInputs.AddFloat("Rated at angle (°)", ref _preset.ScanSpeedRatingAngleDeg, 0, 90, 0.5f,
                                tooltip: "The deflection the pps rating is measured at - 8° on nearly every spec sheet.");
            FormInputs.AddFloat("Max scan angle (°)", ref _preset.MaxScanAngleDeg, 0, 180, 1f,
                                tooltip: "The largest deflection the scanners may take; the field's edge is this angle.");
            FormInputs.AddFloat("Suggested angle (°)", ref _preset.SuggestedScanAngleDeg, 0, 180, 1f,
                                tooltip: "The deflection to run a show at: the model's fraction of max fills the safe zone.");
            FormInputs.AddStringInput("Modulation", ref _preset.ModulationType, placeHolder: "Analog");
            FormInputs.AddInt("Total power (mW)", ref _preset.TotalPowerMw, 0, 200000);

            var isValid = !string.IsNullOrWhiteSpace(_preset.Model);
            AlignCtaButtons("Cancel", "Save");
            if (CustomComponents.DrawCtaButton("Cancel", Icon.None, CustomComponents.ButtonStates.Emphasized))
                ImGui.CloseCurrentPopup();

            ImGui.SameLine();
            if (CustomComponents.DrawCtaButton("Save", isValid))
            {
                LaserProjectorPresets.All.Add(_preset);
                LaserProjectorPresets.Save();

                // Name the plug after it, the way picking a shipped model does.
                plug.ModelName = _preset.Title;
                LaserProjectorPresets.SetScanRate(plug, _preset.EffectivePps);
                OutputSetupHandling.SaveActive();
                ImGui.CloseCurrentPopup();
            }

            EndDialogContent();
        }

        EndDialog();
    }

    private LaserProjectorPresets.Preset _preset = new();
    private LaserPlug? _plug;
    private bool _isFocusPending;
}
