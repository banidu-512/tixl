#nullable enable
using System;
using System.Collections.Generic;
using ImGuiNET;
using T3.Core.Output;
using T3.Core.Settings;
using T3.Editor.UiModel.ProjectHandling;
using T3.Editor.Gui.Styling;
using T3.Serialization;
using T3.Core.Logging;

namespace T3.Editor.Gui.Windows.OutputSetup;

/// <summary>
/// Laser projector models with the device values a setup needs: scan rate, scan-angle limits, modulation type
/// and the rest of the spec sheet. The same thinking as <see cref="ProjectorPresets"/>: picking a model fills the
/// plug's device settings from the hardware's own numbers (a 30° suggested angle on a 40° scanner is the middle
/// 75% of the field), so a plug reads as the projector it drives instead of loose values. The researched list
/// ships with the editor, read-only; the user's own models live in their settings, shared by every project.
/// </summary>
internal static class LaserProjectorPresets
{
    public sealed class Preset
    {
        public string Manufacturer = string.Empty;
        public string Model = string.Empty;

        /** Guaranteed output after optics. */
        public int TotalPowerMw;

        public int PowerRedMw = 0;
        public int PowerGreenMw = 0;
        public int PowerBlueMw = 0;

        public int WavelengthRedNm = 0;
        public int WavelengthGreenNm = 0;
        public int WavelengthBlueNm = 0;

        public string ScannerModel = string.Empty;

        /** The scanner's rated points per second, and the deflection that rating is measured at. */
        public int ScanSpeedPps;
        public float ScanSpeedRatingAngleDeg;

        /** The largest deflection the scanners may take; the field's edge is this angle. */
        public float MaxScanAngleDeg;

        /** What the sequence on the content and the safe zone should be run at. */
        public int SuggestedPps;
        public float SuggestedScanAngleDeg;

        /** "Analog" or "TTL": how the diodes react to level changes. */
        public string ModulationType = string.Empty;

        public int ModulationBandwidthHz = 0;

        public string BeamDiameterMm = string.Empty;
        public float BeamDivergenceMradFull = 0f;

        public List<string> Interfaces = [];

        public string ControlInterface = string.Empty;
        public string LaserClass = string.Empty;
        public string Compliance = string.Empty;
        public string InputVoltage = string.Empty;
        public int PowerConsumptionW = 0;
        public float WeightKg = 0f;
        public string DimensionsMm = string.Empty;
        public string IpRating = string.Empty;

        /** Where the values come from: a spec sheet, manual or product page. */
        public string Source = string.Empty;

        /** What to know when using it: caveats, conflicting sources, what was smoothed over. */
        public string Note = string.Empty;

        [Newtonsoft.Json.JsonIgnore]
        public string Title => string.IsNullOrWhiteSpace(Manufacturer) ? Model : $"{Manufacturer} {Model}";

        [Newtonsoft.Json.JsonIgnore]
        public bool IsTtl => string.Equals(ModulationType?.Trim(), "TTL", StringComparison.OrdinalIgnoreCase);

        /** The rate the plug should stream at: the suggested one, else the scanner rating. */
        [Newtonsoft.Json.JsonIgnore]
        public int EffectivePps => SuggestedPps > 0 ? SuggestedPps : ScanSpeedPps;

        /** Shown beside the name in the dropdown; built once, as the menu is drawn every frame it's open. */
        [Newtonsoft.Json.JsonIgnore]
        public string SpecLabel => _specLabel ??= BuildSpecLabel();

        private string? _specLabel;

        private string BuildSpecLabel()
        {
            var power = TotalPowerMw > 0 ? $"{TotalPowerMw / 1000f:0.#} W" : string.Empty;
            var pps = EffectivePps > 0 ? $"{EffectivePps / 1000f:0.#} kpps" : string.Empty;
            if (power.Length == 0)
                return pps;

            return pps.Length == 0 ? power : $"{power} · {pps}";
        }

        /// <summary>The spec sheet as the card shows it, one line per aspect; empty entries are skipped.</summary>
        public IEnumerable<string> SpecLines()
        {
            if (TotalPowerMw > 0)
            {
                var line = $"Power {TotalPowerMw / 1000f:0.#} W";
                if (PowerRedMw > 0 || PowerGreenMw > 0 || PowerBlueMw > 0)
                    line += $" (R{PowerRedMw / 1000f:0.##} G{PowerGreenMw / 1000f:0.##} B{PowerBlueMw / 1000f:0.##} W)";
                if (WavelengthRedNm > 0)
                    line += $" @ {WavelengthRedNm}/{WavelengthGreenNm}/{WavelengthBlueNm} nm";

                yield return line;
            }

            var scanner = string.IsNullOrWhiteSpace(ScannerModel) ? "scanner" : ScannerModel;
            if (ScanSpeedPps > 0)
                yield return $"{scanner}: {ScanSpeedPps / 1000f:0.#} kpps"
                             + (ScanSpeedRatingAngleDeg > 0 ? $" @ {ScanSpeedRatingAngleDeg:0.#}°" : string.Empty)
                             + (MaxScanAngleDeg > 0 ? $", max {MaxScanAngleDeg:0.#}°" : string.Empty);
            else if (MaxScanAngleDeg > 0)
                yield return $"{scanner}: max {MaxScanAngleDeg:0.#}°";

            if (SuggestedScanAngleDeg > 0 && MaxScanAngleDeg > 0)
                yield return $"Suggested {SuggestedScanAngleDeg:0.#}° of {MaxScanAngleDeg:0.#}° ({SuggestedScanAngleDeg / MaxScanAngleDeg * 100:0}% of field)";

            var modulation = string.IsNullOrWhiteSpace(ModulationType) ? string.Empty : $"{ModulationType} modulation";
            if (ModulationBandwidthHz > 0)
                modulation += $" {ModulationBandwidthHz / 1000f:0.#} kHz";
            if (BeamDivergenceMradFull > 0f)
                modulation = Join(modulation, $"beam {BeamDiameterMm} {BeamDivergenceMradFull:0.##} mrad");
            if (modulation.Length > 0)
                yield return modulation;

            if (Interfaces.Count > 0)
                yield return $"Interfaces: {string.Join(", ", Interfaces)}"
                             + (string.IsNullOrWhiteSpace(ControlInterface) ? string.Empty : $" ({ControlInterface})");

            if (!string.IsNullOrWhiteSpace(LaserClass))
                yield return $"Class {LaserClass} · {PowerConsumptionW} W"
                             + (WeightKg > 0f ? $" · {WeightKg:0.#} kg" : string.Empty)
                             + (string.IsNullOrWhiteSpace(DimensionsMm) ? string.Empty : $" · {DimensionsMm}")
                             + (string.IsNullOrWhiteSpace(IpRating) ? string.Empty : $" · {IpRating}");
        }

        private static string Join(string left, string right) =>
            left.Length == 0 ? right : right.Length == 0 ? left : $"{left} · {right}";
    }

    /// <summary>The user's own models, kept in their settings and shared by every project.</summary>
    public static List<Preset> All => _presets ??= JsonUtils.TryLoadingJson<List<Preset>>(_filePath) ?? [];

    /// <summary>The researched list that ships with the editor, sorted by manufacturer; never written.</summary>
    public static List<Preset> BuiltIn => _builtIn ??= LoadBuiltIn();

    /// <summary>The model a plug names, or null when the name is empty or the preset was removed.</summary>
    public static Preset? Find(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        foreach (var preset in All)
        {
            if (preset.Title == title)
                return preset;
        }

        foreach (var preset in BuiltIn)
        {
            if (preset.Title == title)
                return preset;
        }

        return null;
    }

    /// <summary>
    /// The model dropdown of a laser OUTPUT's Projection section — the same thinking as the projector card's
    /// Model row: the hardware's spec fills the device values of every bound plug. Call every frame the card is shown.
    /// </summary>
    public static void DrawOutputSelector(Setup setup, OutputDefinition output)
    {
        _saveDialog.Draw(setup, output);

        var modelName = output.LaserModelName;
        var current = string.IsNullOrEmpty(modelName) ? "Unknown" : modelName;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 30 * T3Ui.UiScaleFactor);
        if (!ImGui.BeginCombo("##laserModelOutput", current, ImGuiComboFlags.HeightLargest))
            return;

        if (CustomComponents.DrawMenuItem(SavePresetId, "Save as Preset...", reserveIconColumn: false))
            _saveDialog.Show(setup, output);

        if (All.Count > 0 || BuiltIn.Count > 0)
            CustomComponents.SeparatorLine();

        for (var index = 0; index < All.Count; index++)
        {
            var preset = All[index];
            ImGui.PushID(index);
            if (CustomComponents.DrawMenuItem(index, preset.Title, preset.SpecLabel, isChecked: preset.Title == modelName,
                                              reserveIconColumn: false))
                ApplyToOutput(setup, output, preset);

            CustomComponents.ContextMenuForItem(() =>
                                                {
                                                    if (CustomComponents.DrawMenuItem(RemovePresetId, "Remove", reserveIconColumn: false))
                                                    {
                                                        All.Remove(preset);
                                                        Save();
                                                    }
                                                },
                                                "##laserPresetMenu");
            ImGui.PopID();
        }

        DrawBuiltInMenus(setup, output);
        ImGui.EndCombo();
    }

    /** One submenu per manufacturer for the shipped presets, each model with its source in a tooltip. */
    private static void DrawBuiltInMenus(Setup setup, OutputDefinition output)
    {
        if (BuiltIn.Count == 0)
            return;

        if (All.Count > 0)
            CustomComponents.SeparatorLine();

        var index = 0;
        while (index < BuiltIn.Count)
        {
            var manufacturer = BuiltIn[index].Manufacturer;
            var isOpen = CustomComponents.DrawSubMenu(BuiltInMenuId + index, manufacturer, reserveCheckmarkColumn: false);
            for (; index < BuiltIn.Count && BuiltIn[index].Manufacturer == manufacturer; index++)
            {
                if (!isOpen)
                    continue;

                var preset = BuiltIn[index];
                if (CustomComponents.DrawMenuItem(BuiltInMenuId + 1000 + index, preset.Model, preset.SpecLabel,
                                                  isChecked: preset.Title == output.LaserModelName, reserveIconColumn: false))
                    ApplyToOutput(setup, output, preset);

                if (ImGui.IsItemHovered() && (preset.Note.Length > 0 || preset.Source.Length > 0))
                    CustomComponents.TooltipForLastItem(preset.Note.Length > 0 ? preset.Note : preset.Title, preset.Source);
            }

            if (isOpen)
                ImGui.EndMenu();
        }
    }

    private static List<Preset> LoadBuiltIn()
    {
        var presets = JsonUtils.TryLoadingJson<List<Preset>>(_builtInFilePath) ?? [];
        presets.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
        return presets;
    }

    /// <summary>
    /// Applies a model to the OUTPUT — the projector-side thinking: the name lands on the output and travels with
    /// the setup, the bound laser plugs' device settings fill from the spec (streaming rate, TTL mode, each plug's
    /// own model name), and the safe zone can follow the scan angles from the Projection section. One undo step
    /// for the setup side; the machine-side plug edits save separately.
    /// </summary>
    public static void ApplyToOutput(Setup setup, OutputDefinition output, Preset preset)
    {
        SetupUndo.RunUndoable($"Use laser model {preset.Title}", setup, () =>
                                                                {
                                                                    output.LaserModelName = preset.Title;
                                                                    if (output.LaserProcessing is { } processing && !string.IsNullOrWhiteSpace(preset.ModulationType))
                                                                        processing.Safety.TtlMode = preset.IsTtl;
                                                                });

        var machine = ActiveSetup.Machine;
        if (machine != null)
        {
            var rate = Math.Clamp(preset.EffectivePps, 0, 100000);
            foreach (var binding in machine.FindLaserBindings(output.Id))
            {
                if (machine.FindLaserPlug(binding.PlugId) is not { } plug)
                    continue;

                plug.ModelName = preset.Title;
                if (rate > 0)
                    SetScanRate(plug, rate);
            }

            OutputSetupHandling.SaveActive();
        }

        Log.Debug($"Laser model '{preset.Title}' applied to output '{output.Name}'"
                  + (preset.EffectivePps > 0 ? $" - plugs stream at {preset.EffectivePps} pps" : string.Empty)
                  + (preset.SuggestedScanAngleDeg > 0 && preset.MaxScanAngleDeg > 0
                         ? $", suggested {preset.SuggestedScanAngleDeg:0.#}° of {preset.MaxScanAngleDeg:0.#}°"
                         : string.Empty));
    }

    /// <summary>The plug's rate setting, in the block its transport uses (PONK and CITP stream at the receiver's rate).</summary>
    public static void SetScanRate(LaserPlug plug, int rate)
    {
        switch (plug.Kind)
        {
            case LaserPlug.Kinds.EtherDream:
                plug.EtherDreamSettings.ScanRate = rate;
                break;
            case LaserPlug.Kinds.ShowNet:
                plug.ShowNetSettings.ScanRate = rate;
                break;
            case LaserPlug.Kinds.Helios:
                plug.HeliosSettings.ScanRate = rate;
                break;
            case LaserPlug.Kinds.Idn:
                plug.IdnSettings.ScanRate = rate;
                break;
            case LaserPlug.Kinds.LaserCube:
                plug.LaserCubeSettings.ScanRate = rate;
                break;
        }
    }

    public static void Save() => JsonUtils.TrySaveJson(All, _filePath);

    private static List<Preset>? _presets;
    private static List<Preset>? _builtIn;
    private static readonly string _builtInFilePath = System.IO.Path.Combine(T3.Core.Resource.SharedResources.EditorResourcesDirectory, "laser-projector-presets.json");
    private static readonly int BuiltInMenuId = nameof(BuiltInMenuId).GetHashCode();
    private static readonly string _filePath = System.IO.Path.Combine(FileLocations.SettingsDirectory, "laser-projector-presets.json");
    private static readonly SaveLaserPresetDialog _saveDialog = new();
    private static readonly int SavePresetId = nameof(SavePresetId).GetHashCode();
    private static readonly int RemovePresetId = nameof(RemovePresetId).GetHashCode();
}
