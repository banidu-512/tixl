#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using T3.Core.DataTypes.Vector;
using T3.Core.Operator;
using T3.Core.Operator.Interfaces;
using T3.Core.Operator.Slots;
using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using T3.Editor.Gui.Input;
using T3.Editor.Gui.Interaction;
using T3.Editor.Gui.Interaction.TransformGizmos;
using T3.Editor.Gui.Styling;
using T3.Editor.UiModel.Commands;
using T3.Editor.UiModel.Commands.Graph;
using T3.Editor.UiModel.InputsAndTypes;
using T3.Editor.Gui.UiHelpers;

namespace T3.Editor.Gui.Windows;

/// <summary>
/// The in-app dashboard: renders the selected page as live controls at their designed positions.
/// The browser dashboard mirrors this surface but is secondary; this view works with or without
/// the web server running and writes through the same undoable command path.
/// </summary>
internal sealed partial class ControlSurfaceWindow
{
    private bool _operateMode = true;

    /// <summary>Layout-edit submode inside Operate: widgets stop taking input and cards can be moved or removed in place.</summary>
    private bool _operateLayoutEdit;
    private readonly Dictionary<(Guid ControlId, ControlSurfaceAxis Axis, int Channel), ChangeInputValueCommand> _operateCommands = [];
    private readonly Dictionary<Guid, List<float>> _operateHistory = [];
    private readonly Dictionary<(Guid ControlId, ControlSurfaceAxis Axis, int Channel), ControlSurfaceSlotState> _slotStates = [];

    /// <summary>Latched stop index (0 = A, 1 = B) for the gradient widget currently dragged, so
    /// dragging stop A past stop B never swaps handles mid-drag. -1 = no drag.</summary>
    private int _activeGradientStop = -1;

    /// <summary>Undo command accumulating the gradient gesture currently being dragged on a
    /// gradient widget (mirrors the gradient operator UIs). Null while no drag is active.</summary>
    private ChangeInputValueCommand? _gradientCommandInFlight;

    private readonly Dictionary<Guid, string> _filePickerDrafts = [];

    /// <summary>Double-tap value editor: which card's typed-value popup is open and the value being typed.</summary>
    private Guid _valueEditControlId;
    private float _valueEditValue;

    // Probe hook bookkeeping: exactly one editable card may claim the forced popup per frame.
    private static int _valueEditHookFrame = -1;
    private static Guid _valueEditHookControl;

    /// <summary>Set when a detach toggle waits: the typed-value popup closes itself first.</summary>
    private bool _closeValueEditForDetach;

    /// <summary>Tracks the detached state so the popup can be dropped across attach/detach transitions.</summary>
    private static bool _valueEditWasDetached;

    /// <summary>Per-slot takeover runtime state (Catch/Override), keyed like _operateCommands.</summary>
    private sealed class ControlSurfaceSlotState
    {
        public bool Caught;
        public bool OverrideActive;
        public float LastWidgetValue;
    }

    private Guid _layoutDragControlId;
    private Vector2 _layoutDragStartMouse;
    private int _layoutDragOriginX;
    private int _layoutDragOriginY;
    private bool _layoutDragMoved;
    private int _layoutResizeCorner = -1; // -1 = dragging moves; 0 TL, 1 TR, 2 BL, 3 BR = dragging resizes
    private int _layoutResizeOriginX;
    private int _layoutResizeOriginY;
    private int _layoutResizeOriginW;
    private int _layoutResizeOriginH;
    private bool _layoutResizeMoved;

    private void DrawOperateSurface(Instance composition, ControlSurfaceLayout layout)
    {
        if (layout.Pages.Count == 0)
        {
            ImGui.TextDisabled("This surface has no pages yet. Switch to Edit to add one.");
            return;
        }

        if (!layout.Pages.Any(page => page.Id == _selectedPageId))
            _selectedPageId = layout.Pages[0].Id;

        var page = layout.Pages.First(candidate => candidate.Id == _selectedPageId);
        if (layout.Pages.Count > 1)
            DrawOperatePageTabs(layout, page);

        if (page.Controls.Count == 0)
        {
            ImGui.TextDisabled("This page is empty.");
            if (ImGui.Button("Switch to Edit and add widgets"))
                _operateMode = false;
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var columns = Math.Max(1, page.GridColumns);
        var rows = Math.Max(1, page.GridRows);

        // Fixed widget size: one grid unit maps to a constant cell that never scales with the
        // window. Pages larger than the viewport scroll; pages smaller leave spare space at the
        // bottom/right.
        var cell = new Vector2(64f * scale * Math.Clamp(page.CellSize, 0.4f, 4f),
                               64f * scale * Math.Clamp(page.CellSize, 0.4f, 4f));

        ImGui.BeginChild("##operateSurfaceScroll", ImGui.GetContentRegionAvail(), ImGuiChildFlags.None,
                         ImGuiWindowFlags.HorizontalScrollbar);
        ControlSurfaceNativeWindow.RegisterCurrentList();
        // The debug-server scroll command targets this scrolling surface; the outer canvas
        // child never overflows, so the request must be consumed on the real scroller.
        if (ControlSurfaceWindow.PendingScrollY >= 0)
        {
            ImGui.SetScrollY(ControlSurfaceWindow.PendingScrollY);
            ControlSurfaceWindow.PendingSidebarScrollY = ControlSurfaceWindow.PendingScrollY;
            ControlSurfaceWindow.PendingScrollY = -1;
        }
        var childMin = ImGui.GetWindowPos();
        var childSize = ImGui.GetWindowSize();

        // Paint the whole scroll area with the page color first, so space around a smaller grid
        // reads as the surface (dark) rather than the window's grey clear.
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(childMin, childMin + childSize, CanvasColor(0.039f, 0.039f, 0.047f));

        var width = columns * cell.X;
        var height = rows * cell.Y;

        // Anchor the grid at the top-left corner: resizing the window keeps the surface's
        // origin (0,0) fixed instead of re-centering it. Spare space collects at the
        // bottom/right; only oversized pages scroll.
        var margin = 6 * scale;
        var fits = width + margin * 2 <= childSize.X && height + margin * 2 <= childSize.Y;
        var origin = fits
                         ? childMin + new Vector2(margin, margin)
                         : ImGui.GetCursorScreenPos();
        var size = new Vector2(width, height);

        // The surface itself is painted with the draw list only - no InvisibleButton here. A
        // full-surface button would claim hover first and block every widget's own buttons
        // (overlapping items lose hover to the first-submitted item), leaving widgets dead.
        drawList.AddRectFilled(origin, origin + size, CanvasColor(0.039f, 0.039f, 0.047f), 11 * scale);
        DrawOperateGrid(drawList, origin, size, page, scale);
        drawList.AddRect(origin, origin + size, Faded(UiColors.WidgetLine, 0.25f), 11 * scale);

        foreach (var control in page.Controls)
        {
            if (!control.Visible)
                continue;

            var bounds = ControlSurfaceCanvasGeometry.ToNormalizedBounds(control, page.GridColumns, page.GridRows);
            var padding = 4 * scale;
            var min = origin + new Vector2(bounds.X * width, bounds.Y * height) + new Vector2(padding, padding);
            var max = origin + new Vector2((bounds.X + bounds.Width) * width, (bounds.Y + bounds.Height) * height)
                             - new Vector2(padding, padding);
            if (max.X - min.X < 12 * scale || max.Y - min.Y < 12 * scale)
                continue;

            DrawOperateWidget(composition, layout, page, control, min, max);
            if (_operateLayoutEdit)
                DrawOperateLayoutOverlay(composition, page, control, cell, min, max, scale);
        }

        // Widget drawing moves the cursor to each card; flush an item past the surface so the
        // child's scroll extent covers it completely. A fitted (centered) grid needs no flush -
        // it would push a phantom scrollbar past the child's edge.
        if (!fits)
        {
            ImGui.SetCursorScreenPos(origin + new Vector2(0, height + ImGui.GetStyle().ItemSpacing.Y));
            ImGui.Dummy(new Vector2(4, 4));
        }

        // Layout-edit context menu. The popups are top-level ImGui windows, so they need their
        // own registration to show up on the detached surface.
        if (_operateLayoutEdit && ImGui.BeginPopup("##csOperateCardMenu"))
        {
            ControlSurfaceNativeWindow.RegisterCurrentList();
            var menuControl = page.Controls.FirstOrDefault(candidate => candidate.Id == _selectedControlId);
            if (menuControl != null)
            {
                if (ImGui.Selectable("Duplicate (Ctrl+D)"))
                    DuplicateSelectedControl(composition, page);
                if (ImGui.Selectable("Delete (Del)"))
                    DeleteSelectedControl(composition, page);
            }

            ImGui.EndPopup();
        }

        if (_operateLayoutEdit && ImGui.IsWindowHovered() && !ImGui.GetIO().WantTextInput)
        {
            var io = ImGui.GetIO();
            if (ImGui.IsKeyPressed(ImGuiKey.Delete) && _selectedControlId != Guid.Empty)
                DeleteSelectedControl(composition, page);
            else if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.D) && _selectedControlId != Guid.Empty)
                DuplicateSelectedControl(composition, page);
            else if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.C) && _selectedControlId != Guid.Empty)
                CopySelectedControl(page);
            else if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.V))
                PasteClipboardControl(composition, page);
        }

        ImGui.EndChild();
    }

    /// <summary>
    /// Layout-edit overlay for one card on the live surface: an invisible button above the widget
    /// that takes over its input (pressing a corner resizes, pressing the body moves) while the
    /// widgets themselves stay untouched underneath.
    /// </summary>
    private void DrawOperateLayoutOverlay(Instance composition, ControlSurfacePage page, ControlSurfaceControl control,
                                          Vector2 cell, Vector2 min, Vector2 max, float scale)
    {
        var drawList = ImGui.GetWindowDrawList();
        var selected = control.Id == _selectedControlId;

        ImGui.SetCursorScreenPos(min - new Vector2(2, 2) * scale);
        ImGui.InvisibleButton($"##operateLayout{control.Id:N}", max - min + new Vector2(4, 4) * scale);

        if (ImGui.IsItemActivated())
        {
            _selectedControlId = control.Id;
            _layoutDragStartMouse = ImGui.GetIO().MousePos;

            // A press near a corner grabs that corner for resizing; a press on the body moves.
            var mouse = ImGui.GetIO().MousePos;
            var grab = 12 * scale;
            var corner = -1;
            for (var i = 0; i < 4; i++)
            {
                var cx = (i & 1) == 0 ? min.X : max.X;
                var cy = (i & 2) == 0 ? min.Y : max.Y;
                if (MathF.Abs(mouse.X - cx) <= grab && MathF.Abs(mouse.Y - cy) <= grab)
                {
                    corner = i;
                    break;
                }
            }

            if (corner >= 0)
            {
                _layoutResizeCorner = corner;
                _layoutResizeOriginX = control.X;
                _layoutResizeOriginY = control.Y;
                _layoutResizeOriginW = control.Width;
                _layoutResizeOriginH = control.Height;
                _layoutResizeMoved = false;
            }
            else
            {
                _layoutDragControlId = control.Id;
                _layoutDragOriginX = control.X;
                _layoutDragOriginY = control.Y;
                _layoutDragMoved = false;
            }
        }

        if (ImGui.IsItemActive() && _layoutResizeCorner >= 0)
        {
            // Corner drag resizes: the grabbed edges follow the cursor, snapped to whole cells.
            var delta = ImGui.GetIO().MousePos - _layoutDragStartMouse;
            var corner = _layoutResizeCorner;
            var left = (corner & 1) == 0;
            var top = (corner & 2) == 0;
            var dCellsX = (int)MathF.Round(delta.X / cell.X);
            var dCellsY = (int)MathF.Round(delta.Y / cell.Y);
            var x = left ? _layoutResizeOriginX + dCellsX : _layoutResizeOriginX;
            var y = top ? _layoutResizeOriginY + dCellsY : _layoutResizeOriginY;
            var w = _layoutResizeOriginW + (left ? _layoutResizeOriginX - x : dCellsX);
            var h = _layoutResizeOriginH + (top ? _layoutResizeOriginY - y : dCellsY);
            x = Math.Clamp(x, 0, page.GridColumns - 1);
            y = Math.Clamp(y, 0, page.GridRows - 1);
            w = Math.Clamp(w, 1, page.GridColumns - x);
            h = Math.Clamp(h, 1, page.GridRows - y);
            if (w != control.Width || h != control.Height || x != control.X || y != control.Y)
            {
                // A resize snaps onto the grid, so free placement folds back in.
                control.Bounds = null;
                control.X = x;
                control.Y = y;
                control.Width = w;
                control.Height = h;
                _layoutResizeMoved = true;
            }
        }
        else if (ImGui.IsItemActive() && _layoutDragControlId == control.Id)
        {
            var delta = ImGui.GetIO().MousePos - _layoutDragStartMouse;
            var deltaX = (int)MathF.Round(delta.X / cell.X);
            var deltaY = (int)MathF.Round(delta.Y / cell.Y);
            if (deltaX != 0 || deltaY != 0)
            {
                // Dropping snaps the card onto the grid, so free placement folds back in.
                control.Bounds = null;
                control.X = Math.Clamp(_layoutDragOriginX + deltaX, 0, Math.Max(0, page.GridColumns - control.Width));
                control.Y = Math.Clamp(_layoutDragOriginY + deltaY, 0, Math.Max(0, page.GridRows - control.Height));
                _layoutDragMoved = true;
            }
        }

        if (ImGui.IsItemDeactivated())
        {
            if (_layoutDragControlId == control.Id)
            {
                if (_layoutDragMoved)
                    MarkCompositionModified(composition);
                _layoutDragControlId = Guid.Empty;
            }

            if (_layoutResizeCorner >= 0)
            {
                if (_layoutResizeMoved)
                    MarkCompositionModified(composition);
                _layoutResizeCorner = -1;
            }
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _selectedControlId = control.Id;
            ImGui.OpenPopup("##csOperateCardMenu");
        }

        if (selected)
        {
            var outlineMin = min - new Vector2(2, 2) * scale;
            var outlineMax = max + new Vector2(2, 2) * scale;
            drawList.AddRect(outlineMin, outlineMax, Faded(Accent4(control), 0.9f), 6 * scale, ImDrawFlags.None, 2 * scale);

            // Corner resize points: filled squares centered on each corner of the selection.
            for (var i = 0; i < 4; i++)
            {
                var cx = (i & 1) == 0 ? min.X : max.X;
                var cy = (i & 2) == 0 ? min.Y : max.Y;
                var half = 5.5f * scale;
                var cornerMin = new Vector2(cx - half, cy - half);
                var cornerMax = new Vector2(cx + half, cy + half);
                drawList.AddRectFilled(cornerMin, cornerMax, Faded(Accent4(control), 0.9f), 2 * scale);
                drawList.AddRect(cornerMin, cornerMax, CanvasColor(1, 1, 1, 0.9f), 2 * scale, ImDrawFlags.None, 1.5f * scale);
            }
        }
    }

    private void DrawOperatePageTabs(ControlSurfaceLayout layout, ControlSurfacePage page)
    {
        foreach (var candidate in layout.Pages)
        {
            var isSelected = candidate.Id == page.Id;
            if (DrawModeTab(candidate.Name, $"Switch to page {candidate.Name}", isSelected, Vector2.Zero))
                _selectedPageId = candidate.Id;

            ImGui.SameLine();
        }

        if (_server is { IsRunning: true })
            ImGui.TextColored(new Vector4(0.45f, 0.9f, 0.55f, 1), $"Live on port {_port}");
        else
            ImGui.TextDisabled("Local preview - start the web dashboard to mirror this page.");

        ImGui.Spacing();
    }

    private static void DrawOperateGrid(ImDrawListPtr drawList, Vector2 origin, Vector2 size, ControlSurfacePage page, float scale)
    {
        var columns = Math.Max(1, page.GridColumns);
        var rows = Math.Max(1, page.GridRows);
        // Night-proof: faint dots at cell intersections instead of lines - the grid stays
        // legible in a dark venue without striping the whole surface.
        var dot = Faded(UiColors.WidgetHighlight, 0.10f);
        for (var column = 1; column < columns; column++)
        {
            var x = origin.X + size.X * column / columns;
            for (var row = 1; row < rows; row++)
            {
                var y = origin.Y + size.Y * row / rows;
                drawList.AddCircleFilled(new Vector2(x, y), 1.4f * scale, dot);
            }
        }
    }

    /// <summary>
    /// Shrinks a label to the given pixel width with a trailing ellipsis. Strips the ellipsis
    /// before removing a character so every pass shortens the real text - a naive
    /// "remove one, append ellipsis" loop never terminates because it only removes the
    /// ellipsis it just added (this froze the editor when restoring saved layouts).
    /// </summary>
    internal static string FitLabelWithEllipsis(string label, float maxWidth)
    {
        while (label.Length > 1 && ImGui.CalcTextSize(label).X > maxWidth)
        {
            var body = label.TrimEnd('…');
            if (body.Length <= 1)
                return body;

            label = body[..^1] + "…";
        }

        return label;
    }

    private void DrawOperateWidget(Instance composition,
                                   ControlSurfaceLayout layout,
                                   ControlSurfacePage page,
                                   ControlSurfaceControl control,
                                   Vector2 min,
                                   Vector2 max)
    {
        var scale = T3Ui.UiScaleFactor;
        switch (control.Type)
        {
            case ControlSurfaceControlType.Label:
                DrawOperateText(min, max, control.Label, false);
                return;
            case ControlSurfaceControlType.Header:
                DrawOperateHeaderBox(composition, control, min, max, control.Label);
                return;
            case ControlSurfaceControlType.Separator:
                ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, (min.Y + max.Y) * 0.5f),
                                                  new Vector2(max.X, (min.Y + max.Y) * 0.5f),
                                                  Faded(UiColors.WidgetLine, 0.5f));
                return;
        }

        var drawList = ImGui.GetWindowDrawList();
        // Web-parity card chrome: dark rounded panel with a subtle border and a small
        // uppercase title, matching the browser dashboard's card design.
        drawList.AddRectFilled(min, max, CanvasColor(0.075f, 0.075f, 0.09f), 11 * scale);
        // Night-proof depth: a faint top highlight lifts the card off the page, a soft
        // inner shadow at the bottom grounds it - depth without any bright surfaces.
        drawList.AddLine(new Vector2(min.X + 2 * scale, min.Y + 1.5f * scale),
                         new Vector2(max.X - 2 * scale, min.Y + 1.5f * scale), Faded(UiColors.WidgetHighlight, 0.08f), scale);
        var shadowTop = min.Y + (max.Y - min.Y) - 10 * scale;
        drawList.AddRectFilledMultiColor(new Vector2(min.X + 2 * scale, shadowTop), new Vector2(max.X - 2 * scale, max.Y - 1.5f * scale),
                                         0, 0, CanvasColor(0f, 0f, 0f, 0.5f), CanvasColor(0f, 0f, 0f, 0.5f));
        drawList.AddRect(min, max, Faded(UiColors.WidgetLine, 0.35f), 11 * scale);

        var padding = 9 * scale;
        // One card template: the title sits in its own header row and wraps to a second
        // line instead of truncating, so widget names stay readable on narrow cards.
        var textLine = ImGui.GetTextLineHeight();
        var titleLines = WrapCardTitle(control.Label, max.X - min.X - 2 * padding,
                                       (max.Y - min.Y) < 100 * scale ? 1 : 2);
        for (var index = 0; index < titleLines.Count; index++)
            drawList.AddText(min + new Vector2(padding, 5 * scale + index * textLine), UiColors.WidgetTitle, titleLines[index]);
        var contentMin = new Vector2(min.X + padding, min.Y + 5 * scale + titleLines.Count * textLine + 4 * scale);
        var contentMax = new Vector2(max.X - padding, max.Y - padding);
        if (contentMax.X - contentMin.X < 4 || contentMax.Y - contentMin.Y < 4)
            return;

        ImGui.PushID(control.Id.GetHashCode());
        // Nothing a widget draws may spill onto its neighbors: clip all content to the card.
        ImGui.PushClipRect(min + new Vector2(1, 1), max - new Vector2(0, 1), true);
        try
        {
            // Locked widgets stay visible but no longer accept edits - show operation stays safe.
            if (control.Locked)
                ImGui.BeginDisabled();

            // Theme parity: wells use the themed input-field colors, grabs and meter bars the
            // themed accent - the surface follows the editor theme instead of a hard-coded palette.
            ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.055f, 0.055f, 0.066f, 0.92f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(0.065f, 0.065f, 0.078f, 0.95f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgActive, new Vector4(0.08f, 0.08f, 0.095f, 1f));
            ImGui.PushStyleColor(ImGuiCol.SliderGrab, Faded4(Accent4(control), 0.95f));
            ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, Faded4(UiColors.WidgetHighlight, 1f));
            ImGui.PushStyleColor(ImGuiCol.PlotHistogram, Faded4(Accent4(control), 1f));

            switch (control.Type)
            {
                case ControlSurfaceControlType.Fader:
                    DrawOperateFader(composition, control, contentMin, contentMax, 0.44f);
                    break;
                case ControlSurfaceControlType.Crossfader:
                    DrawOperateCrossfader(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Knob:
                    DrawOperateKnob(composition, control, min, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Button:
                case ControlSurfaceControlType.Toggle:
                    DrawOperateButton(composition, control, min, max);
                    break;
                case ControlSurfaceControlType.XYPad:
                    DrawOperateXYPad(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.PolarPad:
                    DrawOperatePolarPad(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.NavigationLink:
                    DrawOperateNavigationLink(control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Group:
                    DrawOperateGroup(control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Selector:
                case ControlSurfaceControlType.RadioGroup:
                    DrawOperateSelector(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.NumberField:
                    DrawOperateNumberField(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Timeline:
                    DrawOperateTimeline(composition, control, min, max, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Graph:
                    DrawOperateGraph(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Meter:
                    DrawOperateMeter(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Pads:
                    DrawOperatePads(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.MultiSlider:
                    DrawOperateChannelFaders(composition, control, contentMin, contentMax, showSteps: false);
                    break;
                case ControlSurfaceControlType.StepSequencer:
                    DrawOperateStepSequencer(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.RangeSlider:
                    DrawOperateRangeSlider(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.VectorInput:
                    DrawOperateFixedSlots(composition, control, contentMin, contentMax, Math.Max(1, control.Channels.Count));
                    break;
                case ControlSurfaceControlType.Gradient:
                    DrawOperateGradient(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.ColorPicker:
                    DrawOperateColorPicker(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.EndlessEncoder:
                    DrawOperateEndlessEncoder(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.LedMatrix:
                    DrawOperateLedMatrix(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Envelope:
                    DrawOperateEnvelope(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.FilePicker:
                    DrawOperateFilePicker(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.VideoTexture:
                    DrawOperateVideoTexture(composition, control, contentMin, contentMax);
                    break;
                case ControlSurfaceControlType.Viewer:
                    DrawOperateViewer(composition, control, contentMin, contentMax);
                    break;
                default:
                    ImGui.SetCursorScreenPos(contentMin);
                    ImGui.TextDisabled(control.Type.ToString());
                    break;
            }

            ImGui.PopStyleColor(6);

            if (control.Locked)
                ImGui.EndDisabled();

            if (IsValueEditableType(control.Type) && !control.Locked)
                DrawOperateValueEditPopup(composition, control, min, max);
        }
        finally
        {
            ImGui.PopID();
        }

        ImGui.PopClipRect();

        DrawAddPulse(control.Id, min, max);

        if (control.Locked)
        {
            const string lockedText = "locked";
            var badgeList = ImGui.GetForegroundDrawList();
            var textSize = ImGui.CalcTextSize(lockedText);
            var textPos = max - new Vector2(textSize.X + 6 * scale, 4 * scale);
            badgeList.AddRectFilled(textPos - new Vector2(3 * scale, 1 * scale),
                                    textPos + new Vector2(textSize.X + 3 * scale, textSize.Y + 1 * scale),
                                    CanvasColor(0.05f, 0.05f, 0.07f, 0.85f), 3 * scale);
            badgeList.AddText(textPos, CanvasColor(1f, 0.42f, 0.42f, 0.9f), lockedText);
            if (ImGui.IsMouseHoveringRect(min, max))
                ControlSurfaceNativeWindow.SurfaceTooltip("Locked in Edit mode - unlock this widget there to change its value.");
        }

        if (IsOperateOverrideActive(control))
        {
            var badgeScale = T3Ui.UiScaleFactor;
            var badgeList = ImGui.GetForegroundDrawList();
            var dotCenter = max - new Vector2(9 * badgeScale, 9 * badgeScale);
            badgeList.AddCircleFilled(dotCenter, 3.5f * badgeScale, CanvasColor(1f, 0.72f, 0.1f), 12);
            if (ImGui.IsMouseHoveringRect(min, max))
                ControlSurfaceNativeWindow.SurfaceTooltip("Override active: this widget keeps controlling the parameter. Right-click to release.");
        }

        DrawOperateCardContextMenu(composition, layout, page, control, min, max);
    }

    private bool IsOperateOverrideActive(ControlSurfaceControl control)
    {
        if (control.Binding is { } && GetSlotState((control.Id, ControlSurfaceAxis.Value, -1)).OverrideActive)
            return true;
        if (control.XBinding is { } && GetSlotState((control.Id, ControlSurfaceAxis.X, -1)).OverrideActive)
            return true;
        if (control.YBinding is { } && GetSlotState((control.Id, ControlSurfaceAxis.Y, -1)).OverrideActive)
            return true;

        for (var index = 0; index < control.Channels.Count; index++)
        {
            if (control.Channels[index]?.Binding != null
                && GetSlotState((control.Id, ControlSurfaceAxis.Value, index)).OverrideActive)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Right-click quick actions on an operate card so operators never need to hunt for the
    /// inspector for common tasks.
    /// </summary>
    private void DrawOperateCardContextMenu(Instance composition,
                                            ControlSurfaceLayout layout,
                                            ControlSurfacePage page,
                                            ControlSurfaceControl control,
                                            Vector2 min,
                                            Vector2 max)
    {
        if (!ImGui.IsWindowHovered() || !ImGui.IsMouseHoveringRect(min, max))
            return;

        var menuId = $"##operateMenu{control.Id:N}";
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            ImGui.OpenPopup(menuId);

        if (!ImGui.BeginPopup(menuId))
            return;

        if (ImGui.MenuItem("Edit widget"))
        {
            _operateMode = false;
            _selectedControlId = control.Id;
            ImGui.CloseCurrentPopup();
        }

        // Reset every bound slot to its range midpoint.
        var bindings = new List<(ControlSurfaceBinding Binding, ControlSurfaceAxis Axis, int Channel)>();
        if (control.Binding is { } scalarBinding)
            bindings.Add((scalarBinding, ControlSurfaceAxis.Value, -1));
        if (control.XBinding is { } xBinding)
            bindings.Add((xBinding, ControlSurfaceAxis.X, -1));
        if (control.YBinding is { } yBinding)
            bindings.Add((yBinding, ControlSurfaceAxis.Y, -1));
        for (var channelIndex = 0; channelIndex < control.Channels.Count; channelIndex++)
        {
            if (control.Channels[channelIndex]?.Binding is { } channelBinding)
                bindings.Add((channelBinding, ControlSurfaceAxis.Value, channelIndex));
        }

        if (bindings.Count > 0 && ImGui.BeginMenu("Reset"))
        {
            if (ImGui.MenuItem("To midpoint"))
            {
                foreach (var (binding, axis, channel) in bindings)
                {
                    var midpoint = (binding.Minimum + binding.Maximum) * 0.5f;
                    CommitOperateValue(composition, control, binding, axis, channel, midpoint);
                }

                ImGui.CloseCurrentPopup();
            }

            if (ImGui.MenuItem("To minimum"))
            {
                foreach (var (binding, axis, channel) in bindings)
                    CommitOperateValue(composition, control, binding, axis, channel, binding.Minimum);

                ImGui.CloseCurrentPopup();
            }

            if (ImGui.MenuItem("To maximum"))
            {
                foreach (var (binding, axis, channel) in bindings)
                    CommitOperateValue(composition, control, binding, axis, channel, binding.Maximum);

                ImGui.CloseCurrentPopup();
            }

            ImGui.EndMenu();
        }

        if (bindings.Any(entry => GetSlotState((control.Id, entry.Axis, entry.Channel)).OverrideActive)
            && ImGui.MenuItem("Release override"))
        {
            foreach (var (binding, axis, channel) in bindings)
                ReleaseSlotOverride(control, axis, channel);

            _status = $"Released override on {control.Label}; it mirrors the parameter again.";
            ImGui.CloseCurrentPopup();
        }

        if (bindings.Count > 0 && ImGui.MenuItem("Invert"))
        {
            foreach (var (binding, _, _) in bindings)
                binding.Invert = !binding.Invert;

            MarkCompositionModified(composition);
            _status = $"Inverted {control.Label}.";
            ImGui.CloseCurrentPopup();
        }

        ImGui.Separator();
        if (ImGui.MenuItem("Delete widget"))
        {
            ExecuteLayoutChange(composition, layout, () => page.Controls.Remove(control));
            _selectedControlId = page.Controls.FirstOrDefault()?.Id ?? Guid.Empty;
            MarkCompositionModified(composition);
            _status = $"Deleted {control.Label}.";
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    /// <summary>Header widgets render as an input-box look (mockup): rounded field with the title inside.</summary>
    private void DrawOperateHeaderBox(Instance composition, ControlSurfaceControl control, Vector2 min, Vector2 max, string text)
    {
        var drawList = ImGui.GetWindowDrawList();
        var scale = T3Ui.UiScaleFactor;
        // Borderless typography: the header is a title with a quiet rule, not an input box.
        var isEmpty = string.IsNullOrWhiteSpace(text);
        var label = isEmpty ? "Tap to edit..." : ShortenCanvasLabel(text, 40);
        var textSize = ImGui.CalcTextSize(label);
        // Collapsed headers fold to a slim title strip at the top of their slot; expanded
        // ones center the title in the slot with the rule pinned to the bottom edge.
        var textPos = control.Collapsed
                          ? new Vector2(min.X + 2 * scale, min.Y + 2 * scale)
                          : new Vector2(min.X + 2 * scale, (min.Y + max.Y - textSize.Y) * 0.5f);
        drawList.AddText(textPos, isEmpty ? CanvasColor(0.427f, 0.463f, 0.533f, 0.9f) : CanvasColor(0.914f, 0.929f, 0.961f, 0.95f), label);
        var ruleY = control.Collapsed ? textPos.Y + textSize.Y + 4 * scale : max.Y - 3 * scale;
        drawList.AddRectFilled(new Vector2(min.X, ruleY), new Vector2(max.X, ruleY + 1), Faded(UiColors.WidgetLine, 0.5f));

        DrawOperateCollapseChevron(composition, control, min, max);
    }

    /// <summary>
    /// The chevron button that folds/unfolds collapsible card types (Header, Timeline).
    /// Lives in the card's top-right corner; clicking it persists the collapsed state.
    /// </summary>
    private void DrawOperateCollapseChevron(Instance composition, ControlSurfaceControl control, Vector2 min, Vector2 max)
    {
        if (_operateLayoutEdit)
            return; // layout-edit overlay claims clicks

        var scale = T3Ui.UiScaleFactor;
        var size = new Vector2(16, 16) * scale;
        var buttonMin = new Vector2(max.X - size.X - 3 * scale, min.Y + 2 * scale);
        ImGui.SetCursorScreenPos(buttonMin);
        ImGui.PushID($"##csCollapse{control.Id:N}");
        if (ImGui.InvisibleButton("chevron", size))
        {
            control.Collapsed = !control.Collapsed;
            MarkCompositionModified(composition);
        }

        var drawList = ImGui.GetWindowDrawList();
        if (ImGui.IsItemHovered())
            drawList.AddRectFilled(buttonMin, buttonMin + size, CanvasColor(1f, 1f, 1f, 0.06f), 3 * scale);

        // Triangle glyph: points down when expanded, right when folded.
        var center = buttonMin + size * 0.5f;
        var r = 4.5f * scale;
        var color = Faded(UiColors.WidgetHighlight, 0.6f);
        if (control.Collapsed)
        {
            drawList.AddTriangleFilled(center + new Vector2(-r * 0.5f, -r), center + new Vector2(-r * 0.5f, r), center + new Vector2(r, 0), color);
        }
        else
        {
            drawList.AddTriangleFilled(center + new Vector2(-r, -r * 0.5f), center + new Vector2(r, -r * 0.5f), center + new Vector2(0, r), color);
        }

        ImGui.PopID();
    }

    private static void DrawOperateText(Vector2 min, Vector2 max, string text, bool isHeader)    {
        var drawList = ImGui.GetWindowDrawList();
        if (isHeader)
        {
            drawList.AddText(min, Faded(UiColors.WidgetHighlight, 0.9f), ShortenCanvasLabel(text, 40));
            drawList.AddLine(new Vector2(min.X, max.Y - 2), new Vector2(max.X, max.Y - 2), Faded(UiColors.WidgetLine, 0.4f));
            return;
        }

        drawList.AddText(min + new Vector2(2, 2), Faded(UiColors.WidgetHighlight, 0.85f), ShortenCanvasLabel(text, 44));
    }

    private void DrawOperateFader(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax, float widthRatio)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, -1);

        // Touch-style fader (web mockup): the value dominates, a chunky horizontal track sits
        // under it, and the binding range captions the bottom.
        var drawList = ImGui.GetWindowDrawList();
        var textLine = ImGui.GetTextLineHeight();
        // Value chip: the readout sits in its own dim chip so it dominates the card
        // without a bright text blob floating on the panel.
        DrawValueChip(drawList, new Vector2(contentMax.X, contentMin.Y + textLine + 6 * scale), value.ToString("0.###"));

        var trackMin = new Vector2(contentMin.X, contentMin.Y + textLine + 6 * scale);
        // The track fills the card between the chip row and the range caption (capped so a
        // tall card keeps a tasteful slab): a thin strip reads as decoration, a tall slab
        // reads as a fader you can grab.
        var trackMax = new Vector2(contentMax.X, MathF.Min(contentMax.Y - textLine - 6 * scale, trackMin.Y + 120 * scale));
        // Tight cards: drop the range caption (it hides itself when it no longer fits) and
        // give its space to the track so even a 1x1 fader gets a grabbable slab.
        if (trackMax.Y - trackMin.Y < 44 * scale)
            trackMax.Y = contentMax.Y - 4 * scale;
        if (trackMax.Y - trackMin.Y < 14 * scale)
        {
            // Too short for the stacked layout: the vertical slider still fits and works.
            ImGui.SetCursorScreenPos(new Vector2((contentMin.X + contentMax.X) * 0.5f - 22 * scale, contentMin.Y));
            var vChanged = ImGui.VSliderFloat("##fader", new Vector2(44 * scale, contentMax.Y - contentMin.Y), ref value,
                                              binding.Minimum, binding.Maximum, "", ImGuiSliderFlags.None);
            HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, ref value, vChanged);
            return;
        }

        ImGui.SetCursorScreenPos(trackMin);
        // The ImGui item height is textLine + 2*FramePadding.Y, so size the padding to make
        // the slab actually fill the track bounds instead of staying a shallow strip.
        var fillPadding = MathF.Max(7 * scale, (trackMax.Y - trackMin.Y - textLine) * 0.5f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0, TouchMode ? MathF.Max(fillPadding, 13f * scale) : fillPadding));
        // Mockup: a chunky thumb you can actually see and grab.
        ImGui.PushStyleVar(ImGuiStyleVar.GrabMinSize, 26 * scale);
        ImGui.SetNextItemWidth(trackMax.X - trackMin.X);
        var changed = ImGui.SliderFloat("##fader", ref value, binding.Minimum, binding.Maximum,
                                        "", ImGuiSliderFlags.None);
        ImGui.PopStyleVar(2);
        HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, ref value, changed);

        var captionY = trackMax.Y + 5 * scale;
        if (captionY + textLine <= contentMax.Y)
        {
            var rangeText = $"{binding.Minimum:0.##} – {binding.Maximum:0.##}";
            var rangeSize = ImGui.CalcTextSize(rangeText);
            drawList.AddText(new Vector2((contentMin.X + contentMax.X - rangeSize.X) * 0.5f, captionY),
                             CanvasColor(1, 1, 1, 0.42f), rangeText);
        }
    }

    private void DrawOperateCrossfader(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            // Empty affordance: draw the slot and thumb so the card still reads as a crossfader.
            var affordanceScale = T3Ui.UiScaleFactor;
            var slotHeight = MathF.Max(18 * affordanceScale, MathF.Min(28 * affordanceScale, contentMax.Y - contentMin.Y));
            var slotTop = (contentMin.Y + contentMax.Y - slotHeight) * 0.5f;
            var affordanceList = ImGui.GetWindowDrawList();
            affordanceList.AddRectFilled(new Vector2(contentMin.X, slotTop), new Vector2(contentMax.X, slotTop + slotHeight),
                                         CanvasColor(0f, 0f, 0f, 0.6f), slotHeight * 0.5f);
            affordanceList.AddRectFilled(new Vector2((contentMin.X + contentMax.X) * 0.5f - 13 * affordanceScale, slotTop - 2 * affordanceScale),
                                         new Vector2((contentMin.X + contentMax.X) * 0.5f + 13 * affordanceScale, slotTop + slotHeight + 2 * affordanceScale),
                                         Faded(UiColors.WidgetLine, 0.55f), 3 * affordanceScale);
            return;
        }

        var height = Math.Clamp(contentMax.Y - contentMin.Y - ImGui.GetTextLineHeight() - 8 * T3Ui.UiScaleFactor,
                                 28 * T3Ui.UiScaleFactor, 44 * T3Ui.UiScaleFactor);
        // Top-align the taller track so the A/B captions still fit underneath.
        var top = contentMin.Y + 2 * T3Ui.UiScaleFactor;
        ImGui.SetCursorScreenPos(new Vector2(contentMin.X, top));
        var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, -1);
        ImGui.SetNextItemWidth(contentMax.X - contentMin.X);
        // Mockup: chunky thumb here too, matching the fader.
        ImGui.PushStyleVar(ImGuiStyleVar.GrabMinSize, 26 * T3Ui.UiScaleFactor);
        var changed = ImGui.SliderFloat("##crossfader", ref value, binding.Minimum, binding.Maximum,
                                        "", ImGuiSliderFlags.None);
        ImGui.PopStyleVar();
        HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, ref value, changed);
        var drawList = ImGui.GetWindowDrawList();
        // A/B captions go under the track - above it they collide with the card header label.
        var captionY = top + height + 2 * T3Ui.UiScaleFactor;
        if (captionY + ImGui.GetTextLineHeight() <= contentMax.Y)
        {
            drawList.AddText(new Vector2(contentMin.X, captionY), CanvasColor(1, 1, 1, 0.4f), "A");
            drawList.AddText(new Vector2(contentMax.X - 8 * T3Ui.UiScaleFactor, captionY),
                             CanvasColor(1, 1, 1, 0.4f), "B");
        }
    }

    private void DrawOperateKnob(Instance composition, ControlSurfaceControl control, Vector2 cardMin, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var area = new Vector2(contentMax.X - contentMin.X, contentMax.Y - contentMin.Y);
        var radius = MathF.Max(8, MathF.Min(area.X, area.Y) * 0.42f);
        var center = new Vector2((contentMin.X + contentMax.X) * 0.5f, (contentMin.Y + contentMax.Y) * 0.5f);

        ImGui.SetCursorScreenPos(center - new Vector2(radius, radius));
        ImGui.InvisibleButton("##knob", new Vector2(radius * 2, radius * 2));
        var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, -1);
        var normalized = Math.Clamp((value - binding.Minimum) / MathF.Max(0.00001f, binding.Maximum - binding.Minimum), 0, 1);
        var changed = false;
        if (ImGui.IsItemActive())
        {
            var delta = ImGui.GetIO().MouseDelta.Y;
            if (MathF.Abs(delta) > 0.001f && binding.Mode != ControlSurfaceBindingMode.ReadOnly)
            {
                value = Math.Clamp(value - delta * (binding.Maximum - binding.Minimum) / (180 * scale),
                                   binding.Minimum, binding.Maximum);
                normalized = Math.Clamp((value - binding.Minimum) / MathF.Max(0.00001f, binding.Maximum - binding.Minimum), 0, 1);
                changed = true;
            }
        }

        HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, ref value, changed);

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddCircleFilled(center, radius, CanvasColor(0.050f, 0.058f, 0.075f));
        const int segments = 28;
        var startAngle = MathF.PI * 0.75f;
        var sweep = MathF.PI * 1.5f;
        var arcRadius = radius - 3;
        var previous = center + new Vector2(MathF.Cos(startAngle), MathF.Sin(startAngle)) * arcRadius;
        for (var i = 1; i <= segments; i++)
        {
            var t = i / (float)segments;
            var angle = startAngle + sweep * t;
            var point = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * arcRadius;
            drawList.AddLine(previous, point,
                             t <= normalized ? Accent(control) : CanvasColor(1, 1, 1, 0.10f),
                             MathF.Max(3, radius * 0.20f));
            previous = point;
        }

        // Bright handle dot riding the arc tip, with a soft glow - the pointer line read as clutter.
        var pointerAngle = startAngle + sweep * normalized;
        var tip = center + new Vector2(MathF.Cos(pointerAngle), MathF.Sin(pointerAngle)) * arcRadius;
        var handleRadius = MathF.Max(3.5f, radius * 0.11f);
        drawList.AddCircleFilled(tip, handleRadius * 2.1f, Faded(Accent4(control), 0.18f));
        drawList.AddCircleFilled(tip, handleRadius, CanvasColor(0.95f, 0.98f, 0.97f));

        var text = FormatBindingValue(binding, FromWidgetValue(binding, value));
        // Unified card anatomy: the value rides top-right as a chip, clear of the arc.
        DrawValueChip(drawList, new Vector2(contentMax.X, contentMin.Y + ImGui.CalcTextSize(text).Y + 8 * scale), text);
    }

    private void DrawOperateButton(Instance composition, ControlSurfaceControl control, Vector2 min, Vector2 max)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, min + new Vector2(7 * T3Ui.UiScaleFactor, 20 * T3Ui.UiScaleFactor));
            // Still draw the card silhouette so the widget does not vanish.
            ImGui.GetWindowDrawList().AddRect(min, max, Faded(Accent4(control), 0.2f), 6 * T3Ui.UiScaleFactor);
            return;
        }

        ImGui.SetCursorScreenPos(min);
        var size = new Vector2(MathF.Max(4, max.X - min.X), MathF.Max(4, max.Y - min.Y));
        ImGui.InvisibleButton("##button", size);
        var isActive = ImGui.IsItemActive();
        var clicked = ImGui.IsItemClicked();
        var readOnly = binding.Mode == ControlSurfaceBindingMode.ReadOnly;
        var raw = ReadBoundValue(composition, binding);
        var on = isOnValue(binding, raw);
        var drawList = ImGui.GetWindowDrawList();
        // Flat touch style with a glow when engaged: a solid teal slab plus a soft halo, a
        // readable dark slab when not.
        var scale = T3Ui.UiScaleFactor;
        if (on)
        {
            // Cheap bloom: two inflated translucent slabs behind the fill.
            drawList.AddRectFilled(min - new Vector2(7, 7) * scale, max + new Vector2(7, 7) * scale, Faded(Accent4(control), 0.10f), 14 * scale);
            drawList.AddRectFilled(min - new Vector2(3, 3) * scale, max + new Vector2(3, 3) * scale, Faded(Accent4(control), 0.20f), 11 * scale);
        }

        drawList.AddRectFilled(min, max, on ? Faded(Accent4(control), 0.25f) : CanvasColor(0.085f, 0.09f, 0.105f, 0.9f), 9 * scale);
        drawList.AddRect(min, max, on ? Faded(Accent4(control), 0.9f) : CanvasColor(1, 1, 1, isActive ? 0.5f : 0.28f), 9 * scale);
        var labelText = on ? (control.Channels.Count > 0 ? control.Channels[0].Label : control.Label)
                           : control.Type == ControlSurfaceControlType.Toggle ? "Off" : control.Label;
        // The card header already carries the label; skip the slab copy when it would
        // duplicate it (a toggle's "Off" state text is not the label and still shows).
        if (!string.IsNullOrWhiteSpace(labelText) && labelText != control.Label)
        {
            var labelSize = ImGui.CalcTextSize(labelText);
            var labelPos = min + (max - min - labelSize) * 0.5f;
            drawList.AddText(labelPos, CanvasColor(1, 1, 1, on ? 0.95f : 0.55f), labelText);
        }

        if (readOnly)
            return;

        switch (binding.Mode)
        {
            case ControlSurfaceBindingMode.Toggle:
                if (clicked)
                    CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1,
                                       on ? binding.Minimum : binding.Maximum);
                break;
            case ControlSurfaceBindingMode.Momentary:
                if (ImGui.IsItemActivated())
                    CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1, binding.Maximum);
                else if (ImGui.IsItemDeactivated())
                    CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1, binding.Minimum);
                break;
            case ControlSurfaceBindingMode.Trigger:
                if (clicked)
                    CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1, binding.Maximum);
                break;
            default:
                if (clicked)
                    CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1, binding.Maximum);
                break;
        }
    }

    private void DrawOperateXYPad(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var xBinding = control.XBinding;
        var yBinding = control.YBinding;
        if (xBinding is null || yBinding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var size = new Vector2(MathF.Max(8, contentMax.X - contentMin.X), MathF.Max(8, contentMax.Y - contentMin.Y));
        ImGui.SetCursorScreenPos(contentMin);
        ImGui.InvisibleButton("##xypad", size);

        var x = OperateDisplayValue(composition, control, xBinding, ControlSurfaceAxis.X, -1);
        var y = OperateDisplayValue(composition, control, yBinding, ControlSurfaceAxis.Y, -1);
        var normalizedX = NormalizeBinding(xBinding, x);
        var normalizedY = NormalizeBinding(yBinding, y);

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(contentMin, contentMin + size, CanvasColor(0.06f, 0.065f, 0.075f), 4 * T3Ui.UiScaleFactor);
        drawList.AddLine(new Vector2(contentMin.X + size.X * 0.5f, contentMin.Y),
                         new Vector2(contentMin.X + size.X * 0.5f, contentMin.Y + size.Y), CanvasColor(1, 1, 1, 0.06f));
        drawList.AddLine(new Vector2(contentMin.X, contentMin.Y + size.Y * 0.5f),
                         new Vector2(contentMin.X + size.X, contentMin.Y + size.Y * 0.5f), CanvasColor(1, 1, 1, 0.06f));
        var point = new Vector2(contentMin.X + normalizedX * size.X, contentMin.Y + (1 - normalizedY) * size.Y);
        drawList.AddCircleFilled(point, HandleRadius(T3Ui.UiScaleFactor), Accent(control));
        drawList.AddCircle(point, HandleRadius(T3Ui.UiScaleFactor), CanvasColor(1, 1, 1, 0.6f));

        if (xBinding.Mode == ControlSurfaceBindingMode.ReadOnly || yBinding.Mode == ControlSurfaceBindingMode.ReadOnly)
            return;

        if (ImGui.IsItemActivated())
        {
            BeginOperateEdit(composition, control, xBinding, ControlSurfaceAxis.X, -1, x);
            BeginOperateEdit(composition, control, yBinding, ControlSurfaceAxis.Y, -1, y);
        }

        if (ImGui.IsItemActive())
        {
            var mouse = ImGui.GetIO().MousePos;
            var px = Math.Clamp((mouse.X - contentMin.X) / size.X, 0, 1);
            var py = 1 - Math.Clamp((mouse.Y - contentMin.Y) / size.Y, 0, 1);
            UpdateOperateEdit(composition, control, xBinding, ControlSurfaceAxis.X, -1, DenormalizeBinding(xBinding, px));
            UpdateOperateEdit(composition, control, yBinding, ControlSurfaceAxis.Y, -1, DenormalizeBinding(yBinding, py));
        }

        if (ImGui.IsItemDeactivated())
        {
            EndOperateEdit(control, ControlSurfaceAxis.X, -1);
            EndOperateEdit(control, ControlSurfaceAxis.Y, -1);
        }
    }

    private void DrawOperatePolarPad(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var xBinding = control.XBinding;
        var yBinding = control.YBinding;
        if (xBinding is null || yBinding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var size = new Vector2(MathF.Max(8, contentMax.X - contentMin.X), MathF.Max(8, contentMax.Y - contentMin.Y));
        ImGui.SetCursorScreenPos(contentMin);
        ImGui.InvisibleButton("##polarpad", size);

        var r = OperateDisplayValue(composition, control, xBinding, ControlSurfaceAxis.X, -1);
        var a = OperateDisplayValue(composition, control, yBinding, ControlSurfaceAxis.Y, -1);
        var radius = NormalizeBinding(xBinding, r);
        var angle = NormalizeBinding(yBinding, a);

        var scale = T3Ui.UiScaleFactor;
        var drawList = ImGui.GetWindowDrawList();
        var center = contentMin + size * 0.5f;
        var ringRadius = MathF.Min(size.X, size.Y) * 0.5f - 6 * scale;
        drawList.AddRectFilled(contentMin, contentMin + size, CanvasColor(0.06f, 0.065f, 0.075f), 4 * scale);
        drawList.AddCircle(center, ringRadius, CanvasColor(1, 1, 1, 0.14f), 48, 2 * scale);
        drawList.AddCircleFilled(center, 2.5f * scale, CanvasColor(1, 1, 1, 0.4f));

        var radians = angle * MathF.Tau - MathF.PI * 0.5f;
        var point = center + new Vector2(MathF.Cos(radians), MathF.Sin(radians)) * (radius * ringRadius);
        drawList.AddLine(center, point, Faded(Accent4(control), 0.7f), 1.5f * scale);
        drawList.AddCircleFilled(point, HandleRadius(scale), Accent(control));
        drawList.AddCircle(point, HandleRadius(scale), CanvasColor(1, 1, 1, 0.6f));

        if (xBinding.Mode == ControlSurfaceBindingMode.ReadOnly || yBinding.Mode == ControlSurfaceBindingMode.ReadOnly)
            return;

        if (ImGui.IsItemActivated())
        {
            BeginOperateEdit(composition, control, xBinding, ControlSurfaceAxis.X, -1, r);
            BeginOperateEdit(composition, control, yBinding, ControlSurfaceAxis.Y, -1, a);
        }

        if (ImGui.IsItemActive())
        {
            var mouse = ImGui.GetIO().MousePos;
            var offset = mouse - center;
            var normalizedRadius = Math.Clamp(offset.Length() / MathF.Max(1, ringRadius), 0, 1);
            var normalizedAngle = (offset.Y == 0 && offset.X == 0) ? angle : (MathF.Atan2(offset.Y, offset.X) + MathF.PI * 0.5f) / MathF.Tau;
            normalizedAngle = (normalizedAngle % 1f + 1f) % 1f;
            UpdateOperateEdit(composition, control, xBinding, ControlSurfaceAxis.X, -1, DenormalizeBinding(xBinding, normalizedRadius));
            UpdateOperateEdit(composition, control, yBinding, ControlSurfaceAxis.Y, -1, DenormalizeBinding(yBinding, normalizedAngle));
        }

        if (ImGui.IsItemDeactivated())
        {
            EndOperateEdit(control, ControlSurfaceAxis.X, -1);
            EndOperateEdit(control, ControlSurfaceAxis.Y, -1);
        }
    }

    private void DrawOperateNavigationLink(ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var size = new Vector2(MathF.Max(8, contentMax.X - contentMin.X), MathF.Max(8, contentMax.Y - contentMin.Y));
        ImGui.SetCursorScreenPos(contentMin);
        if (ImGui.Button($"##nav{control.Id}", size))
            NavigateLink(control);

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip(string.IsNullOrWhiteSpace(control.Link) ? "Set a page name or http(s) URL in the widget settings." : control.Link);
    }

    private void DrawOperateGroup(ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var scale = T3Ui.UiScaleFactor;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(contentMin, contentMax, CanvasColor(1, 1, 1, 0.03f), 6 * scale);
        drawList.AddRect(contentMin, contentMax, CanvasColor(1, 1, 1, 0.14f), 6 * scale, ImDrawFlags.None, 1.5f * scale);
        // The card header already shows the label; the panel stays a clean dashed area.
        var hint = "Empty group - add widgets in Edit mode";
        var hintSize = ImGui.CalcTextSize(hint);
        if (contentMax.X - contentMin.X > hintSize.X + 16 * scale && contentMax.Y - contentMin.Y > hintSize.Y + 12 * scale)
            drawList.AddText(new Vector2((contentMin.X + contentMax.X - hintSize.X) * 0.5f,
                                         (contentMin.Y + contentMax.Y - hintSize.Y) * 0.5f),
                             CanvasColor(1, 1, 1, 0.28f), hint);
    }

    private void DrawOperateSelector(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        if (control.Options.Count == 0)
        {
            ImGui.SetCursorScreenPos(contentMin);
            ImGui.TextDisabled("No options");
            return;
        }

        var current = ReadBoundValue(composition, binding);
        var scale = T3Ui.UiScaleFactor;
        var drawList = ImGui.GetWindowDrawList();
        if (control.Type == ControlSurfaceControlType.RadioGroup)
        {
            // Radio rows: a ring per option with a filled dot on the selected one, label beside.
            // Rows squeeze to the card height instead of a fixed floor so the last option is
            // never clipped mid-glyph by the card border.
            var radioRowHeight = MathF.Max(10 * scale, (contentMax.Y - contentMin.Y) / control.Options.Count);
            var ringRadius = MathF.Min(9 * scale, radioRowHeight * 0.30f);
            var dotRadius = MathF.Max(3, ringRadius * 0.44f);
            for (var index = 0; index < control.Options.Count; index++)
            {
                var option = control.Options[index];
                var rowMin = new Vector2(contentMin.X, contentMin.Y + index * radioRowHeight);
                if (rowMin.Y + radioRowHeight > contentMax.Y + 0.5f)
                    break;
                var center = new Vector2(rowMin.X + ringRadius + 3 * scale, rowMin.Y + radioRowHeight * 0.5f);
                var isSelected = MathF.Abs(option.Value - current) < 0.0001f;
                ImGui.SetCursorScreenPos(rowMin);
                ImGui.InvisibleButton($"##radio{control.Id:N}{index}", new Vector2(contentMax.X - contentMin.X, radioRowHeight));
                if (ImGui.IsItemClicked() && binding.Mode != ControlSurfaceBindingMode.ReadOnly)
                    CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1, option.Value);

                if (isSelected)
                {
                    drawList.AddCircleFilled(center, ringRadius * 1.9f, Faded(Accent4(control), 0.14f));
                    drawList.AddCircleFilled(center, dotRadius, Accent(control));
                }

                drawList.AddCircle(center, ringRadius,
                                   CanvasColor(isSelected ? 0.4f : 1f, isSelected ? 1f : 1f, isSelected ? 0.93f : 1f, isSelected ? 0.9f : 0.35f),
                                   24, 1.6f * scale);
                drawList.AddText(new Vector2(center.X + ringRadius + 7 * scale, center.Y - ImGui.GetTextLineHeight() * 0.5f),
                                 CanvasColor(isSelected ? 0.914f : 0.75f, isSelected ? 0.929f : 0.77f, isSelected ? 0.961f : 0.8f, 1f),
                                 ShortenCanvasLabel(option.Label, 24));
            }

            return;
        }

        ImGui.SetCursorScreenPos(contentMin);
        var usedWidth = 0f;
        var rowHeight = MathF.Max(22 * scale, (contentMax.Y - contentMin.Y) / control.Options.Count);
        foreach (var option in control.Options)
        {
            var isSelected = MathF.Abs(option.Value - current) < 0.0001f;
            if (isSelected)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, Faded4(Accent4(control), 0.5f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Faded4(Accent4(control), 0.7f));
            }

            ImGui.SetCursorScreenPos(new Vector2(contentMin.X, contentMin.Y + usedWidth));
            ImGui.Button($"{option.Label}##{control.Id:N}", new Vector2(MathF.Max(40, contentMax.X - contentMin.X), rowHeight));
            if (isSelected)
                ImGui.PopStyleColor(2);

            if (ImGui.IsItemClicked() && binding.Mode != ControlSurfaceBindingMode.ReadOnly)
                CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1, option.Value);

            usedWidth += rowHeight + 2 * scale;
            if (contentMin.Y + usedWidth > contentMax.Y)
                break;
        }
    }

    private void DrawOperateNumberField(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, -1);
        var scale = T3Ui.UiScaleFactor;

        // Stepper row: [-] drag-field [+], per the mockup - clicks commit one step, the field drags.
        var rowHeight = MathF.Min(contentMax.Y - contentMin.Y, 26 * scale);
        var rowY = contentMin.Y + MathF.Max(0, (contentMax.Y - contentMin.Y - rowHeight) * 0.5f);
        var buttonWidth = Math.Clamp((contentMax.X - contentMin.X) * 0.26f, 22 * scale, 38 * scale);
        var step = binding.Step > 0 ? binding.Step : (binding.Maximum - binding.Minimum) / 100f;

        ImGui.SetCursorScreenPos(new Vector2(contentMin.X, rowY));
        if (ImGui.Button($"-##num{control.Id:N}", new Vector2(buttonWidth, rowHeight)) &&
            binding.Mode != ControlSurfaceBindingMode.ReadOnly)
        {
            var live = ReadBoundValue(composition, binding);
            CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1,
                               Math.Clamp(live - step, binding.Minimum, binding.Maximum));
        }

        ImGui.SameLine(0, 5 * scale);
        var dragWidth = contentMax.X - contentMin.X - 2 * (buttonWidth + 5 * scale);
        ImGui.SetNextItemWidth(MathF.Max(10, dragWidth));
        var changed = ImGui.DragFloat($"##num{control.Id:N}", ref value,
                                      MathF.Max(0.001f, (binding.Maximum - binding.Minimum) / 200f),
                                      binding.Minimum, binding.Maximum, FormatBinding(binding));
        HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, ref value, changed);

        ImGui.SameLine(0, 5 * scale);
        if (ImGui.Button($"+##num{control.Id:N}", new Vector2(buttonWidth, rowHeight)) &&
            binding.Mode != ControlSurfaceBindingMode.ReadOnly)
        {
            var live = ReadBoundValue(composition, binding);
            CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1,
                               Math.Clamp(live + step, binding.Minimum, binding.Maximum));
        }
    }

    private void DrawOperateFilePicker(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var readOnly = binding.Mode == ControlSurfaceBindingMode.ReadOnly;
        var scale = T3Ui.UiScaleFactor;
        var currentPath = FindInputString(composition, binding) ?? string.Empty;
        var lineHeight = ImGui.GetTextLineHeight();

        // Current path, clipped to the card so long paths do not bleed out.
        ImGui.SetCursorScreenPos(contentMin);
        ImGui.PushClipRect(contentMin, new Vector2(contentMax.X, contentMin.Y + lineHeight), true);
        ImGui.TextDisabled(string.IsNullOrEmpty(currentPath) ? "(no file)" : currentPath);
        ImGui.PopClipRect();

        if (readOnly)
            return;

        var rowY = contentMin.Y + lineHeight + 5 * scale;
        var width = MathF.Max(30, contentMax.X - contentMin.X);

        ImGui.SetCursorScreenPos(new Vector2(contentMin.X, rowY));
        if (ImGui.SmallButton($"Browse...##fp{control.Id:N}"))
        {
            var picked = FileOperations.PickResourceFilePath(currentPath);
            if (!string.IsNullOrEmpty(picked))
                ApplyStringToBinding(binding, picked);
        }

        // Typing a path works too - applied on Enter or focus loss.
        ImGui.SameLine(0, 6 * scale);
        var textWidth = MathF.Max(20, width - (ImGui.GetItemRectSize().X + 6 * scale));
        ImGui.SetNextItemWidth(textWidth);
        var draft = _filePickerDrafts.TryGetValue(control.Id, out var stored) ? stored : currentPath;
        ImGui.InputText($"##fp{control.Id:N}", ref draft, 1024);
        _filePickerDrafts[control.Id] = draft;
        if (ImGui.IsItemDeactivatedAfterEdit() && draft.Length > 0)
            ApplyStringToBinding(binding, draft);
    }

    private void DrawOperateVideoTexture(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        T3.Core.DataTypes.Texture2D? texture = null;
        if (composition.Children.TryGetChildInstance(binding.CompositionChildId, out var childInstance, allowCreate: false)
            && childInstance.GetInput(binding.InputId) is InputSlot<T3.Core.DataTypes.Texture2D> textureSlot)
        {
            texture = textureSlot.Value;
        }

        if (texture is null || texture.IsDisposed)
        {
            ImGui.SetCursorScreenPos(contentMin);
            ImGui.TextDisabled("No image - bind a texture input with a connected source");
            return;
        }

        var srv = T3.Core.Resource.SrvManager.GetSrvForTexture(texture);
        if (srv is null)
            return;

        // Letterbox the texture into the card, centered.
        var scale = T3Ui.UiScaleFactor;
        var available = new Vector2(contentMax.X - contentMin.X, contentMax.Y - contentMin.Y);
        var texSize = new Vector2(texture.Description.Width, texture.Description.Height);
        if (texSize.X < 1 || texSize.Y < 1)
            return;

        var fit = MathF.Min(available.X / texSize.X, available.Y / texSize.Y);
        var sizeOnScreen = texSize * fit;
        var drawPos = contentMin + (available - sizeOnScreen) * 0.5f;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(contentMin, contentMax, CanvasColor(0, 0, 0, 0.35f), 6 * scale);
        ImGui.SetCursorScreenPos(drawPos);
        T3.Editor.UiContentDrawing.WindowsUiContentDrawer.BeginPixelSampling(drawList);
        ImGui.Image((IntPtr)srv.ImGuiTextureId, sizeOnScreen);
        T3.Editor.UiContentDrawing.WindowsUiContentDrawer.EndPixelSampling(drawList);
    }

    private readonly Dictionary<Guid, (float Zoom, Vector2 Pan)> _viewerViews = [];
    private readonly EvaluationContext _viewerContext = new();
    private readonly ViewCamera _viewerViewCamera = new();
    private readonly T3.Editor.Gui.Interaction.Camera.CameraInteraction _viewerCamInteraction = new();
    private bool _viewerBypassCameras;
    private T3.Editor.Gui.OutputUi.CommandOutputUi? _viewerCommandUi;

    /// <summary>
    /// Shows an operator's texture output like the output view does: the op renders for this card,
    /// wheel zooms, right-drag pans, and left-drag is forwarded to the op's own camera so orbiting
    /// works the same way it does in the output window.
    /// </summary>
    private void DrawOperateViewer(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        ISlot? outputSlot = null;
        if (composition.Children.TryGetChildInstance(binding.CompositionChildId, out var childInstance, allowCreate: false))
            outputSlot = childInstance.Outputs.FirstOrDefault(output => output.Id == binding.InputId);

        if (outputSlot is not (Slot<T3.Core.DataTypes.Texture2D> or Slot<T3.Core.DataTypes.Command>))
        {
            var hint = "No image yet - bind an operator that renders a texture";
            var hintSize = ImGui.CalcTextSize(hint);
            ImGui.SetCursorScreenPos(new Vector2((contentMin.X + contentMax.X - hintSize.X) * 0.5f,
                                                 (contentMin.Y + contentMax.Y - hintSize.Y) * 0.5f));
            ImGui.TextDisabled(hint);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var available = new Vector2(contentMax.X - contentMin.X, contentMax.Y - contentMin.Y);
        var texSize = Vector2.Zero;
        // Last known texture (before this frame's render) drives the letterbox and interaction.
        var lastTexture = outputSlot switch
                          {
                              Slot<T3.Core.DataTypes.Texture2D> textureSlot => textureSlot.Value,
                              Slot<T3.Core.DataTypes.Command> when _viewerCommandUi is not null => _viewerCommandUi.RenderedTexture,
                              _ => null,
                          };
        if (lastTexture is { IsDisposed: false })
            texSize = new Vector2(lastTexture.Description.Width, lastTexture.Description.Height);

        var view = _viewerViews.TryGetValue(control.Id, out var stored) ? stored : (Zoom: 1f, Pan: Vector2.Zero);

        // Output-view style view controls live in the card's top-right corner; hovering them
        // must not drive the operator's camera or zoom the view.
        var textLine = ImGui.GetTextLineHeight();
        var viewButtonHeight = textLine + 6 * scale;
        var fitWidth = ImGui.CalcTextSize("Fit").X + 10 * scale;
        var oneToOneWidth = ImGui.CalcTextSize("1:1").X + 10 * scale;
        var usableWidth = available.X - 8 * scale;
        if (fitWidth + oneToOneWidth + 4 * scale > usableWidth)
        {
            fitWidth = MathF.Max(20 * scale, (usableWidth - 4 * scale) * 0.5f);
            oneToOneWidth = fitWidth;
        }

        var buttonsWidth = fitWidth + oneToOneWidth + 4 * scale;
        var buttonsMin = new Vector2(contentMax.X - buttonsWidth - 6 * scale, contentMin.Y + 2 * scale);
        var buttonsMax = buttonsMin + new Vector2(buttonsWidth, viewButtonHeight);
        var overViewButtons = ImGui.IsMouseHoveringRect(buttonsMin, buttonsMax);

        // Letterbox rect for the current view; interaction runs before evaluation so a drag reaches
        // the operator's camera in the same frame.
        var fit = texSize.X >= 1 && texSize.Y >= 1 ? MathF.Min(available.X / texSize.X, available.Y / texSize.Y) : 0f;
        var sizeOnScreen = texSize * fit * view.Zoom;
        var drawPos = contentMin + (available - sizeOnScreen) * 0.5f + view.Pan;

        // Camera interaction like the output view: for command outputs (the render-operator case),
        // find a camera operator next to the bound op (same graph, evaluated this frame) and steer
        // it with drags. Without one, orbit our own view camera via BypassCameras. The update runs
        // only while the card is hovered so several viewer cards never fight over one interaction.
        var isCommandOutput = outputSlot is Slot<T3.Core.DataTypes.Command>;
        var cardHovered = fit > 0 && ImGui.IsMouseHoveringRect(contentMin, contentMax);
        var steerableCamera = FindSteerableCamera(composition, binding.CompositionChildId, isCommandOutput);
        _viewerBypassCameras = isCommandOutput && steerableCamera == null;
        if (isCommandOutput && cardHovered)
        {
            var steerTarget = steerableCamera ?? (ICamera)_viewerViewCamera;
            var steerAllowed = cardHovered && !overViewButtons && !_operateLayoutEdit && !ImGui.GetIO().WantTextInput;
            _viewerCamInteraction.Update(steerTarget, steerAllowed);
        }

        if (cardHovered)
        {
            var wheel = ImGui.GetIO().MouseWheel;
            // Command outputs steer the camera instead: the wheel dollies (inside the camera
            // interaction), so don't also zoom the 2D image.
            if (wheel != 0 && !overViewButtons && !isCommandOutput)
                view.Zoom = MathF.Min(8f, MathF.Max(0.1f, view.Zoom * MathF.Pow(1.15f, wheel)));

            // Right-drag pans the camera for command outputs; the 2D pan stays for plain textures.
            if (ImGui.IsMouseDragging(ImGuiMouseButton.Right) && !isCommandOutput)
                view.Pan += ImGui.GetIO().MouseDelta;

            if (!overViewButtons)
            {
                if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
                    T3.SystemUi.MouseInput.Set((ImGui.GetMousePos() - drawPos) / sizeOnScreen, true);
                else if (ImGui.IsItemHovered(ImGuiHoveredFlags.None) || ImGui.IsWindowHovered())
                    T3.SystemUi.MouseInput.Set((ImGui.GetMousePos() - drawPos) / sizeOnScreen, false);
            }

            _viewerViews[control.Id] = view;
        }

        if (!TryRenderViewerOutput(outputSlot, out var texture) || texture is null)
        {
            ImGui.SetCursorScreenPos(contentMin);
            ImGui.TextDisabled("No image yet");
            return;
        }

        if (texSize.X < 1 || texSize.Y < 1)
        {
            texSize = new Vector2(texture.Description.Width, texture.Description.Height);
            if (texSize.X < 1 || texSize.Y < 1)
                return;
            fit = MathF.Min(available.X / texSize.X, available.Y / texSize.Y);
            sizeOnScreen = texSize * fit * view.Zoom;
            drawPos = contentMin + (available - sizeOnScreen) * 0.5f + view.Pan;
        }

        var srv = T3.Core.Resource.SrvManager.GetSrvForTexture(texture);
        if (srv is null)
            return;

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(contentMin, contentMax, CanvasColor(0, 0, 0, 0.35f), 6 * scale);
        drawList.PushClipRect(contentMin, contentMax, true);
        ImGui.SetCursorScreenPos(drawPos);
        T3.Editor.UiContentDrawing.WindowsUiContentDrawer.BeginPixelSampling(drawList);
        ImGui.Image((IntPtr)srv.ImGuiTextureId, sizeOnScreen);
        T3.Editor.UiContentDrawing.WindowsUiContentDrawer.EndPixelSampling(drawList);
        drawList.PopClipRect();

        // Output-view style caption: size, format, zoom.
        var caption = $"{(int)texSize.X}x{(int)texSize.Y}  ×{view.Zoom:G2}";
        var captionSize = ImGui.CalcTextSize(caption);
        drawList.AddText(contentMax - captionSize - new Vector2(8, 6) * scale, CanvasColor(1, 1, 1, 0.65f), caption);

        // Output-view style controls: Fit returns to the letterboxed default, 1:1 shows one
        // texture pixel per screen pixel.
        DrawViewerViewButtons(control, buttonsMin, buttonsMax, fitWidth, oneToOneWidth, fit);
    }

    /// <summary>Fit / 1:1 buttons in the viewer card's top-right corner, matching the output view.</summary>
    private void DrawViewerViewButtons(ControlSurfaceControl control, Vector2 buttonsMin, Vector2 buttonsMax,
                                       float fitWidth, float oneToOneWidth, float fit)
    {
        if (fit <= 0)
            return;

        var scale = T3Ui.UiScaleFactor;
        var drawList = ImGui.GetWindowDrawList();
        var buttonHeight = buttonsMax.Y - buttonsMin.Y;

        void ViewerButton(string label, float width, Vector2 min, string id, Action onClick)
        {
            ImGui.SetCursorScreenPos(min);
            if (ImGui.InvisibleButton(id, new Vector2(width, buttonHeight)))
                onClick();

            var hovered = ImGui.IsItemHovered();
            var held = ImGui.IsItemActive();
            var size = new Vector2(width, buttonHeight);
            drawList.AddRectFilled(min, min + size,
                                   held ? CanvasColor(1, 1, 1, 0.18f)
                                   : hovered ? CanvasColor(1, 1, 1, 0.10f)
                                   : CanvasColor(0, 0, 0, 0.55f),
                                   4 * scale);
            drawList.AddRect(min, min + size, CanvasColor(1, 1, 1, hovered ? 0.35f : 0.14f), 4 * scale);
            var labelSize = ImGui.CalcTextSize(label);
            drawList.AddText(min + (size - labelSize) * 0.5f, CanvasColor(1, 1, 1, hovered ? 0.95f : 0.7f), label);
        }

        ViewerButton("Fit", fitWidth, buttonsMin, $"##viewerFit{control.Id:N}",
                     () => _viewerViews[control.Id] = (Zoom: 1f, Pan: Vector2.Zero));

        ViewerButton("1:1", oneToOneWidth, buttonsMin + new Vector2(fitWidth + 4 * scale, 0), $"##viewerPixel{control.Id:N}",
                     () => _viewerViews[control.Id] = (Zoom: Math.Clamp(1f / fit, 0.1f, 8f), Pan: Vector2.Zero));
    }

    /// <summary>
    /// Renders the bound operator's output for the viewer card and returns the texture to display.
    /// Direct texture outputs are read from the slot; command outputs (the common render-operator
    /// case, e.g. [DrawMesh]) are executed into a private render target via the output view's
    /// <see cref="T3.Editor.Gui.OutputUi.CommandOutputUi"/>, so the result is identical to what
    /// the output window would show.
    /// </summary>
    private bool TryRenderViewerOutput(ISlot outputSlot, out T3.Core.DataTypes.Texture2D? texture)
    {
        texture = null;

        // The output view's reuse rule: an evaluation that already happened this frame is shown
        // as-is; otherwise the chain renders again for this card.
        var alreadyEvaluated = !outputSlot.DirtyFlag.IsDirty && outputSlot.DirtyFlag.WasUpdatedThisFrame;

        switch (outputSlot)
        {
            case Slot<T3.Core.DataTypes.Texture2D> textureSlot:
            {
                if (!alreadyEvaluated)
                {
                    // Gizmo callbacks during evaluation expect a draw list (same rule as the
                    // output view's DrawValue); without one they warn on every transformable op.
                    TransformGizmoHandling.SetDrawList(ImGui.GetWindowDrawList());
                    PrepareViewerContext();
                    textureSlot.InvalidateGraph();
                    textureSlot.Update(_viewerContext);
                    TransformGizmoHandling.RestoreDrawList();
                }

                texture = textureSlot.Value;
                break;
            }
            case Slot<T3.Core.DataTypes.Command> commandSlot:
            {
                _viewerCommandUi ??= new T3.Editor.Gui.OutputUi.CommandOutputUi();
                if (!alreadyEvaluated)
                {
                    TransformGizmoHandling.SetDrawList(ImGui.GetWindowDrawList());
                    PrepareViewerContext();
                    commandSlot.InvalidateGraph();
                    _viewerCommandUi.RenderForeignOutput(commandSlot, _viewerContext);
                    TransformGizmoHandling.RestoreDrawList();
                }

                texture = _viewerCommandUi.RenderedTexture;
                break;
            }
        }

        return texture is { IsDisposed: false };
    }

    private void PrepareViewerContext()
    {
        _viewerContext.Reset();
        _viewerContext.RequestedResolution = new T3.Core.DataTypes.Vector.Int2(640, 360);
        // Gizmos on: the reference grid is what makes the card read as a 3D view. (Transform
        // handles are output-window overlays and stay out of the dashboard by design.)
        _viewerContext.ShowGizmos = GizmoVisibility.On;
        if (_viewerBypassCameras)
        {
            // No camera operator next to the bound op: drive the render with our own orbitable
            // view camera so the card can be steered anyway.
            _viewerContext.BypassCameras = true;
            _viewerContext.SetViewFromCamera(_viewerViewCamera);
        }

        _viewerContext.NotifyPullResolution();
        DirtyFlag.GlobalInvalidationTick++;
    }

    /// <summary>
    /// The camera the viewer card steers: a camera operator in the same graph as the bound op
    /// whose output was evaluated this frame (same freshness rule as the output view's camera
    /// list). Returns null when the output is not a command or no live camera exists.
    /// </summary>
    private static ICamera? FindSteerableCamera(Instance composition, Guid compositionChildId, bool isCommandOutput)
    {
        if (!isCommandOutput)
            return null;

        if (!composition.Children.TryGetChildInstance(compositionChildId, out var boundChild, allowCreate: false))
            return null;

        var parent = boundChild.Parent;
        if (parent == null)
            return null;

        return parent.Children.Values
                      .OfType<ICamera>()
                      .FirstOrDefault(cam => cam is Instance { Outputs.Count: > 0 } camInstance
                                             && camInstance.Outputs[0].DirtyFlag.FramesSinceLastUpdate <= 1);
    }

    private void DrawOperateTimeline(Instance composition, ControlSurfaceControl control, Vector2 cardMin, Vector2 cardMax, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, -1);
        var scale = T3Ui.UiScaleFactor;

        // Collapsed: fold to the title + value chip; the track disappears until unfolded.
        if (!control.Collapsed)
        {
            // Track starts below the value-chip row so the readout never covers the thumb.
            var top = contentMin.Y + ImGui.GetTextLineHeight() + 4 * scale;
            ImGui.SetCursorScreenPos(new Vector2(contentMin.X, top));
            ImGui.SetNextItemWidth(contentMax.X - contentMin.X);
            var changed = ImGui.SliderFloat($"##timeline{control.Id:N}", ref value, binding.Minimum, binding.Maximum,
                                            "", ImGuiSliderFlags.None);
            HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, ref value, changed);
        }

        // Mockup: a dedicated time readout instead of text inside the thin track. Its right
        // edge stops short of the collapse chevron so the two never overlap.
        var readout = value >= 60
                          ? $"{(int)(value / 60):0}:{value % 60:00.0}"
                          : $"{value:0.0#} s";
        DrawValueChip(ImGui.GetWindowDrawList(), new Vector2(contentMax.X - 14 * scale, contentMin.Y), readout);

        DrawOperateCollapseChevron(composition, control, cardMin, cardMax);
    }

    private void DrawOperateGraph(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        if (!_operateHistory.TryGetValue(control.Id, out var history))
        {
            history = [];
            _operateHistory[control.Id] = history;
        }

        history.Add(NormalizeBinding(binding, ReadBoundValue(composition, binding)));
        if (history.Count > 160)
            history.RemoveAt(0);

        var drawList = ImGui.GetWindowDrawList();
        var size = new Vector2(contentMax.X - contentMin.X, contentMax.Y - contentMin.Y);
        drawList.AddRectFilled(contentMin, contentMin + size, CanvasColor(0.06f, 0.065f, 0.075f), 3);
        if (history.Count < 2)
            return;

        var previous = contentMin + new Vector2(0, (1 - history[0]) * size.Y);
        for (var i = 1; i < history.Count; i++)
        {
            var point = contentMin + new Vector2(size.X * i / (history.Count - 1f), (1 - history[i]) * size.Y);
            drawList.AddLine(previous, point, Accent(control), 1.5f);
            previous = point;
        }
    }

    private void DrawOperateMeter(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var normalized = NormalizeBinding(binding, ReadBoundValue(composition, binding));
        // Unified card anatomy: percentage as a chip top-right, the bar clear of any text.
        var text = $"{normalized:P0}";
        var chipHeight = ImGui.CalcTextSize(text).Y + 6 * T3Ui.UiScaleFactor;
        var top = contentMin.Y + chipHeight + 6 * T3Ui.UiScaleFactor;
        var height = MathF.Max(14 * T3Ui.UiScaleFactor,
                                MathF.Min(26 * T3Ui.UiScaleFactor, contentMax.Y - top));
        DrawValueChip(ImGui.GetWindowDrawList(), new Vector2(contentMax.X, contentMin.Y + chipHeight), text);
        ImGui.SetCursorScreenPos(new Vector2(contentMin.X, top));
        ImGui.ProgressBar(normalized, new Vector2(contentMax.X - contentMin.X, height), "");
    }

    private void DrawOperatePads(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var channels = control.Channels;
        if (channels.Count == 0)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var columns = Math.Clamp(control.Columns, 1, channels.Count);
        var rows = (channels.Count + columns - 1) / columns;
        var spacing = 3 * scale;
        var cellWidth = (contentMax.X - contentMin.X - spacing * (columns - 1)) / columns;
        var cellHeight = (contentMax.Y - contentMin.Y - spacing * (rows - 1)) / rows;

        for (var index = 0; index < channels.Count; index++)
        {
            var channel = channels[index];
            var binding = channel.Binding;
            if (binding is null)
                continue;

            var column = index % columns;
            var row = index / columns;
            var min = contentMin + new Vector2(column * (cellWidth + spacing), row * (cellHeight + spacing));
            var max = min + new Vector2(cellWidth, cellHeight);
            if (cellHeight < 6)
                continue;

            ImGui.SetCursorScreenPos(min);
            ImGui.InvisibleButton($"##pad{index}", new Vector2(cellWidth, cellHeight));
            var on = isOnValue(binding, ReadBoundValue(composition, binding));
            var active = ImGui.IsItemActive();
            var drawList = ImGui.GetWindowDrawList();
            drawList.AddRectFilled(min, max,
                                   Faded(Accent4(control), active ? 0.65f : on ? 0.45f : 0.1f), 6 * scale);
            if (on || active)
            {
                // Engaged pads get the teal halo so the active state reads across the room.
                drawList.AddRect(min - new Vector2(3, 3) * scale, max + new Vector2(3, 3) * scale,
                                 Faded(Accent4(control), 0.16f), 9 * scale, ImDrawFlags.None, 2.5f * scale);
                drawList.AddRect(min, max, CanvasColor(0.4f, 1f, 0.93f, 0.9f), 6 * scale, ImDrawFlags.None, 2 * scale);
            }
            else
            {
                drawList.AddRect(min, max, CanvasColor(1, 1, 1, 0.12f), 6 * scale);
            }
            // A truncated "Chann..." tells the operator nothing - fall back to the pad number.
            var text = channel.Label.Length > 8 ? (index + 1).ToString() : ShortenCanvasLabel(channel.Label, 8);
            var textSize = ImGui.CalcTextSize(text);
            drawList.AddText(min + (new Vector2(cellWidth, cellHeight) - textSize) * 0.5f,
                             CanvasColor(1, 1, 1, 0.85f), text);

            if (binding.Mode == ControlSurfaceBindingMode.ReadOnly || binding.Mode == ControlSurfaceBindingMode.Continuous)
                continue;

            var channelKey = index;
            switch (binding.Mode)
            {
                case ControlSurfaceBindingMode.Toggle:
                    if (ImGui.IsItemClicked())
                        CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, channelKey,
                                           on ? binding.Minimum : binding.Maximum);
                    break;
                case ControlSurfaceBindingMode.Momentary:
                    if (ImGui.IsItemActivated())
                        CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, channelKey, binding.Maximum);
                    else if (ImGui.IsItemDeactivated())
                        CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, channelKey, binding.Minimum);
                    break;
                default:
                    if (ImGui.IsItemClicked())
                        CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, channelKey, binding.Maximum);
                    break;
            }
        }
    }

    private void DrawOperateChannelFaders(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax, bool showSteps)
    {
        var channels = control.Channels;
        if (channels.Count == 0)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var spacing = 4 * scale;
        var cellWidth = (contentMax.X - contentMin.X - spacing * (channels.Count - 1)) / channels.Count;
        var sliderHeight = contentMax.Y - contentMin.Y - (showSteps ? 15 * scale : 0);
        for (var index = 0; index < channels.Count; index++)
        {
            var binding = channels[index].Binding;
            if (binding is null)
                continue;

            var cellMin = contentMin + new Vector2(index * (cellWidth + spacing), 0);
            var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, index);
            var grabber = Math.Clamp(cellWidth * 0.55f, 10 * scale, 28 * scale);
            ImGui.SetCursorScreenPos(new Vector2(cellMin.X + (cellWidth - grabber) * 0.5f, cellMin.Y));
            var changed = ImGui.VSliderFloat($"##step{index}", new Vector2(grabber, MathF.Max(12, sliderHeight)),
                                             ref value, binding.Minimum, binding.Maximum, "", ImGuiSliderFlags.None);
            HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, index, ref value, changed);

            var drawList = ImGui.GetWindowDrawList();
            // Long captions overlap neighbouring bars - fall back to the channel number.
            var rawCaption = showSteps ? (index + 1).ToString() : channels[index].Label;
            var caption = ImGui.CalcTextSize(rawCaption).X > cellWidth ? (index + 1).ToString() : rawCaption;
            var captionSize = ImGui.CalcTextSize(caption);
            drawList.AddText(new Vector2(cellMin.X + (cellWidth - captionSize.X) * 0.5f, contentMax.Y - captionSize.Y),
                             CanvasColor(1, 1, 1, showSteps ? 0.55f : 0.35f), caption);
        }
    }

    /// <summary>
    /// Step sequencer: one bar column per channel. Pressing and dragging horizontally paints across
    /// steps in a single stroke; each touched step gets its own undoable value command.
    /// </summary>
    private void DrawOperateStepSequencer(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var channels = control.Channels;
        if (channels.Count == 0)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var spacing = 3 * scale;
        var cellWidth = MathF.Max(6 * scale, (contentMax.X - contentMin.X - spacing * (channels.Count - 1)) / channels.Count);
        var trackHeight = MathF.Max(10 * scale, contentMax.Y - contentMin.Y - 15 * scale);

        ImGui.SetCursorScreenPos(contentMin);
        ImGui.InvisibleButton("##stepSequencer", new Vector2(contentMax.X - contentMin.X, trackHeight + 13 * scale));
        var drawList = ImGui.GetWindowDrawList();

        var touched = new List<int>();
        if (ImGui.IsItemActivated())
        {
            if (ChannelAtPointer(channels, cellWidth, spacing, trackHeight, out var startChannel, out var startValue, out _))
            {
                touched.Add(startChannel.Index);
                BeginOperateEdit(composition, control, startChannel.Binding, ControlSurfaceAxis.Value, startChannel.Index, startValue);
                UpdateOperateEdit(composition, control, startChannel.Binding, ControlSurfaceAxis.Value, startChannel.Index, startValue);
            }
        }
        else if (ImGui.IsItemActive() && _operateCommands.Count > 0)
        {
            if (ChannelAtPointer(channels, cellWidth, spacing, trackHeight, out var channel, out var value, out var cellMin))
            {
                if (!touched.Contains(channel.Index))
                {
                    touched.Add(channel.Index);
                    BeginOperateEdit(composition, control, channel.Binding, ControlSurfaceAxis.Value, channel.Index, value);
                }

                UpdateOperateEdit(composition, control, channel.Binding, ControlSurfaceAxis.Value, channel.Index, value);
                DrawStepCell(drawList, cellMin, trackHeight, cellWidth, channel.Binding, value, true, Accent4(control));
            }
        }

        if (ImGui.IsItemDeactivated())
        {
            foreach (var index in touched)
                EndOperateEdit(control, ControlSurfaceAxis.Value, index);
        }

        // Paint every step from live bound values; unbound steps stay visible as a dim skeleton.
        for (var slot = 0; slot < channels.Count; slot++)
        {
            var cellMin = contentMin + new Vector2(slot * (cellWidth + spacing), 0);
            var caption = (slot + 1).ToString();
            var captionSize = ImGui.CalcTextSize(caption);
            if (channels[slot]?.Binding is not { } binding)
            {
                drawList.AddRectFilled(cellMin, cellMin + new Vector2(cellWidth, trackHeight), CanvasColor(0.08f, 0.085f, 0.1f, 0.5f), 3);
                drawList.AddRect(cellMin, cellMin + new Vector2(cellWidth, trackHeight), CanvasColor(1, 1, 1, 0.06f), 3);
                drawList.AddText(new Vector2(cellMin.X + (cellWidth - captionSize.X) * 0.5f, contentMax.Y - captionSize.Y),
                                 CanvasColor(1, 1, 1, 0.25f), caption);
                continue;
            }

            var raw = ReadBoundValue(composition, binding);
            DrawStepCell(drawList, cellMin, trackHeight, cellWidth, binding, ToWidgetValue(binding, raw),
                         binding.Mode != ControlSurfaceBindingMode.ReadOnly, Accent4(control));
            drawList.AddText(new Vector2(cellMin.X + (cellWidth - captionSize.X) * 0.5f, contentMax.Y - captionSize.Y),
                             CanvasColor(1, 1, 1, 0.55f), caption);
        }

        // Beat grouping: a divider after every Nth step so the bar structure reads at a glance.
        if (control.StepsPerBeat is > 1)
        {
            for (var slot = control.StepsPerBeat; slot < channels.Count; slot += control.StepsPerBeat)
            {
                var x = contentMin.X + slot * (cellWidth + spacing) - spacing * 0.5f;
                drawList.AddLine(new Vector2(x, contentMin.Y - 2 * scale),
                                 new Vector2(x, contentMin.Y + trackHeight + 2 * scale),
                                 CanvasColor(1, 1, 1, 0.22f), 1);
            }
        }

        // Transport playhead: highlight the step the TiXL transport is currently in.
        if (control.SyncToTransport)
        {
            var playback = T3.Core.Animation.Playback.Current;
            if (playback != null)
            {
                var stepsPerBeat = Math.Max(1, control.StepsPerBeat);
                var beatPosition = playback.TimeInBars * 4.0;
                var currentStep = (int)Math.Floor(beatPosition * stepsPerBeat);
                currentStep = ((currentStep % channels.Count) + channels.Count) % channels.Count;
                var playheadMin = new Vector2(contentMin.X + currentStep * (cellWidth + spacing), contentMin.Y - 2 * scale);
                var playheadMax = new Vector2(playheadMin.X + cellWidth, contentMin.Y + trackHeight + 2 * scale);
                drawList.AddRectFilled(playheadMin, playheadMax, Faded(Accent4(control), 0.14f), 3);
                drawList.AddRect(playheadMin, playheadMax, Faded(Accent4(control), 0.9f), 3, ImDrawFlags.None, 2 * scale);
            }
        }
    }

    private bool ChannelAtPointer(IReadOnlyList<ControlSurfaceChannel> channels,
                                  float cellWidth,
                                  float spacing,
                                  float trackHeight,
                                  out (int Index, ControlSurfaceBinding Binding) channel,
                                  out float value,
                                  out Vector2 cellMin)
    {
        channel = default;
        value = 0;
        cellMin = default;
        var areaMin = ImGui.GetItemRectMin();
        var mouse = ImGui.GetIO().MousePos;
        var slot = (int)((mouse.X - areaMin.X) / (cellWidth + spacing));
        if (slot < 0 || slot >= channels.Count)
            return false;

        // Unbound steps are part of the grid skeleton but never interactive.
        if (channels[slot]?.Binding is not { } binding)
            return false;

        var normalized = Math.Clamp(1 - (mouse.Y - areaMin.Y) / trackHeight, 0, 1);
        channel = (slot, binding);
        cellMin = areaMin + new Vector2(slot * (cellWidth + spacing), 0);
        value = binding.Minimum + normalized * (binding.Maximum - binding.Minimum);
        return true;
    }

    private static void DrawStepCell(ImDrawListPtr drawList,
                                     Vector2 cellMin,
                                     float trackHeight,
                                     float cellWidth,
                                     ControlSurfaceBinding binding,
                                     float widgetValue,
                                     bool editable,
                                     Vector4 accent4)
    {
        var normalized = Math.Clamp((widgetValue - binding.Minimum) / MathF.Max(0.00001f, binding.Maximum - binding.Minimum), 0, 1);
        var cellMax = cellMin + new Vector2(cellWidth, trackHeight);
        drawList.AddRectFilled(cellMin, cellMax, CanvasColor(0.050f, 0.058f, 0.075f), 3);
        var fillMin = new Vector2(cellMin.X, cellMax.Y - normalized * trackHeight);
        drawList.AddRectFilled(fillMin, cellMax, Faded(accent4, editable ? 1 : 0.4f), 3);
        drawList.AddRect(cellMin, cellMax, CanvasColor(1, 1, 1, 0.1f), 3);
    }

    private void DrawOperateFixedSlots(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax, int slotCount)
    {
        var channels = control.Channels;
        if (channels.Count == 0)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var count = Math.Clamp(slotCount, 1, channels.Count);
        var spacing = 6 * scale;
        var cellWidth = (contentMax.X - contentMin.X - spacing * (count - 1)) / count;
        for (var index = 0; index < count; index++)
        {
            var binding = channels[index].Binding;
            if (binding is null)
                continue;

            var cellMin = contentMin + new Vector2(index * (cellWidth + spacing), 0);
            var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, index);
            var grabber = Math.Clamp(cellWidth * 0.6f, 14 * scale, 32 * scale);
            ImGui.SetCursorScreenPos(new Vector2(cellMin.X + (cellWidth - grabber) * 0.5f, cellMin.Y));
            var changed = ImGui.VSliderFloat($"##slot{index}", new Vector2(grabber, contentMax.Y - contentMin.Y - 14 * scale),
                                             ref value, binding.Minimum, binding.Maximum, "", ImGuiSliderFlags.None);
            HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, index, ref value, changed);
            var drawList = ImGui.GetWindowDrawList();
            // A truncated "C..." caption tells the operator nothing - fall back to the slot number.
            var caption = channels[index].Label.Length > 4
                              ? (index + 1).ToString()
                              : ShortenCanvasLabel(channels[index].Label, 4);
            var captionSize = ImGui.CalcTextSize(caption);
            drawList.AddText(new Vector2(cellMin.X + (cellWidth - captionSize.X) * 0.5f, contentMax.Y - captionSize.Y),
                             CanvasColor(1, 1, 1, 0.4f), caption);
        }
    }

    /// <summary>Teal ramp matching the web dashboard's gradient track: #1f8f84 → #2ec4b6 → #e0f7f4.</summary>
    private static Vector4 GradientStopColor(float t)
    {
        const float alpha = 0.85f;
        Vector4 Lerp(Vector4 a, Vector4 b, float k) => new(a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k, a.Z + (b.Z - a.Z) * k, alpha);
        var dark = new Vector4(0.122f, 0.561f, 0.518f, alpha);
        var accent = Faded4(OledAccent4, alpha);
        var light = new Vector4(0.878f, 0.969f, 0.957f, alpha);
        return t < 0.5f ? Lerp(dark, accent, t * 2f) : Lerp(accent, light, (t - 0.5f) * 2f);
    }

       private void DrawOperateGradient(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        // Two channels without a binding is the legacy two-thumb widget; anything else edits the
        // bound gradient parameter with the same editor the parameter inspector uses.
        if (control.Channels.Count < 2 || control.Binding != null)
        {
            DrawOperateGradientEditor(composition, control, contentMin, contentMax);
            return;
        }

        var channels = control.Channels;
        if (channels[0].Binding is null || channels[1].Binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var first = channels[0].Binding;
        var second = channels[1].Binding;
        var normalizedFirst = NormalizeBinding(first, ReadBoundValue(composition, first));
        var normalizedSecond = NormalizeBinding(second, ReadBoundValue(composition, second));
        var barHeight = MathF.Max(16 * scale, MathF.Min(30 * scale, contentMax.Y - contentMin.Y));
        var barMin = new Vector2(contentMin.X, contentMin.Y + (contentMax.Y - contentMin.Y - barHeight) * 0.5f);
        var barMax = barMin + new Vector2(contentMax.X - contentMin.X, barHeight);

        ImGui.SetCursorScreenPos(barMin);
        ImGui.InvisibleButton("##gradient", new Vector2(barMax.X - barMin.X, barHeight));
        var drawList = ImGui.GetWindowDrawList();
        const int segments = 32;
        for (var i = 0; i < segments; i++)
        {
            var t0 = i / (float)segments;
            var t1 = (i + 1) / (float)segments;
            var left = barMin.X + (barMax.X - barMin.X) * t0;
            var right = barMin.X + (barMax.X - barMin.X) * t1;
            var color = ImGui.ColorConvertFloat4ToU32(GradientStopColor(t0));
            drawList.AddRectFilled(new Vector2(left, barMin.Y), new Vector2(right + 1, barMax.Y), color);
        }

        drawList.AddRect(barMin, barMax, CanvasColor(1, 1, 1, 0.15f));
        DrawGradientHandle(drawList, barMin, barMax, normalizedFirst, scale, 'A');
        DrawGradientHandle(drawList, barMin, barMax, normalizedSecond, scale, 'B');        if (ImGui.IsItemActivated())
        {
            // Latch the stop under the pointer at activation; keep it for the whole drag so
            // crossing the other stop never swaps handles (and only one undo command is pushed).
            _activeGradientStop = SelectNearestStop(normalizedFirst, normalizedSecond, barMin, barMax);
            var target = _activeGradientStop == 0 ? first : second;
            var index = _activeGradientStop;
            BeginOperateEdit(composition, control, target, ControlSurfaceAxis.Value, index, ReadBoundValue(composition, target));
        }

        if (ImGui.IsItemActive() && _activeGradientStop >= 0)
        {
            var mouse = ImGui.GetIO().MousePos;
            var normalized = Math.Clamp((mouse.X - barMin.X) / MathF.Max(1, barMax.X - barMin.X), 0, 1);
            var target = _activeGradientStop == 0 ? first : second;
            UpdateOperateEdit(composition, control, target, ControlSurfaceAxis.Value, _activeGradientStop, DenormalizeBinding(target, normalized));
        }

        if (ImGui.IsItemDeactivated())
        {
            if (_activeGradientStop >= 0)
                EndOperateEdit(control, ControlSurfaceAxis.Value, _activeGradientStop);

            _activeGradientStop = -1;
        }
    }

    /// <summary>
    /// Draws the bound gradient with the same editor the parameter inspector uses (drag stops,
    /// click to add, context menu with presets and reverse). Edits record one undo command per
    /// gesture, mirroring the gradient operator UIs, and the value mirror keeps browsers in sync.
    /// </summary>
    private void DrawOperateGradientEditor(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        if (!composition.Symbol.Children.TryGetValue(binding.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(binding.InputId, out var input)
            || !composition.Children.TryGetChildInstance(binding.CompositionChildId, out var instance, allowCreate: false)
            || input.Value is not InputValue<T3.Core.DataTypes.Gradient> gradientValue
            || gradientValue.Value == null)
        {
            ImGui.SetCursorScreenPos(contentMin);
            ImGui.TextDisabled("Bind to a gradient parameter in Edit mode");
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var gradient = gradientValue.Value;
        var overhang = GradientEditor.StepHandleSize.X * 0.5f;
        var height = contentMax.Y - contentMin.Y;
        var barHeight = Math.Clamp(height - 8 * scale, 12 * scale, 26 * scale);
        var top = contentMin.Y + MathF.Max(4 * scale, (height - barHeight) * 0.5f);
        var area = new ImRect(new Vector2(contentMin.X + overhang, top),
                              new Vector2(contentMax.X - overhang, top + barHeight));

        var cloneIfModified = input.IsDefault;
        ImGui.PushID($"csGrad{control.Id:N}");
        var editState = GradientEditor.Draw(ref gradient, ImGui.GetWindowDrawList(), area, cloneIfModified);
        ImGui.PopID();

        if (cloneIfModified && editState.HasFlag(InputEditStateFlags.Modified))
            input.IsDefault = false;

        if (editState.HasFlag(InputEditStateFlags.Started))
        {
            _gradientCommandInFlight = new ChangeInputValueCommand(composition.Symbol,
                                                                   binding.CompositionChildId,
                                                                   input,
                                                                   input.Value,
                                                                   instance);
        }

        if (editState.HasFlag(InputEditStateFlags.Modified))
        {
            if (cloneIfModified)
                input.Value.Assign(new InputValue<T3.Core.DataTypes.Gradient>(gradient));

            composition.Symbol.InvalidateInputInAllChildInstances(input.InputDefinition.Id, binding.CompositionChildId);

            _gradientCommandInFlight ??= new ChangeInputValueCommand(composition.Symbol,
                                                                     binding.CompositionChildId,
                                                                     input,
                                                                     input.Value,
                                                                     instance);
            _gradientCommandInFlight.AssignNewValue(input.Value);
        }

        if (editState.HasFlag(InputEditStateFlags.Finished))
        {
            if (_gradientCommandInFlight != null)
                UndoRedoStack.Add(_gradientCommandInFlight);

            _gradientCommandInFlight = null;
        }
    }

    private static void DrawGradientHandle(ImDrawListPtr drawList, Vector2 barMin, Vector2 barMax, float normalized, float scale, char label)
    {
        var x = barMin.X + (barMax.X - barMin.X) * normalized;
        var midpoint = (barMin.Y + barMax.Y) * 0.5f;
        var markerColor = CanvasColor(0.98f, 0.98f, 0.98f);
        drawList.AddTriangleFilled(new Vector2(x, barMin.Y - 8 * scale),
                                   new Vector2(x - 5 * scale, barMin.Y - 1 * scale),
                                   new Vector2(x + 5 * scale, barMin.Y - 1 * scale),
                                   markerColor);
        drawList.AddLine(new Vector2(x, barMin.Y), new Vector2(x, barMax.Y), markerColor, 2 * scale);
        drawList.AddTriangleFilled(new Vector2(x, barMax.Y + 8 * scale),
                                   new Vector2(x - 5 * scale, barMax.Y + 1 * scale),
                                   new Vector2(x + 5 * scale, barMax.Y + 1 * scale),
                                   markerColor);
        var text = label.ToString();
        var textSize = ImGui.CalcTextSize(text);
        // Letter rides BELOW the bar so it can never collide with the marker triangles.
        drawList.AddText(new Vector2(x - textSize.X * 0.5f, barMax.Y + 10 * scale), CanvasColor(1, 1, 1, 0.55f), text);
    }

    /// <summary>One track, one highlighted span, two connected thumbs - replaces the two
    /// separate vertical slots that read as unrelated sliders. Interaction mirrors the
    /// gradient: the nearest thumb follows the pointer while active.</summary>
    private void DrawOperateRangeSlider(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var channels = control.Channels;
        if (channels.Count < 2 || channels[0].Binding is null || channels[1].Binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var low = channels[0].Binding;
        var high = channels[1].Binding;
        var lowT = NormalizeBinding(low, OperateDisplayValue(composition, control, low, ControlSurfaceAxis.Value, 0));
        var highT = NormalizeBinding(high, OperateDisplayValue(composition, control, high, ControlSurfaceAxis.Value, 1));

        var height = MathF.Max(16 * scale, MathF.Min(26 * scale, contentMax.Y - contentMin.Y));
        var top = (contentMin.Y + contentMax.Y - height) * 0.5f;
        var barMin = new Vector2(contentMin.X, top);
        var barMax = new Vector2(contentMax.X, top + height);

        ImGui.SetCursorScreenPos(barMin);
        ImGui.InvisibleButton("##rangeslider", new Vector2(barMax.X - barMin.X, height));
        var drawList = ImGui.GetWindowDrawList();

        var spanLeft = MathF.Min(lowT, highT);
        var spanRight = MathF.Max(lowT, highT);
        var radius = height * 0.5f;
        drawList.AddRectFilled(barMin, barMax, CanvasColor(0f, 0f, 0f, 0.6f), radius);
        drawList.AddRectFilled(new Vector2(barMin.X + (barMax.X - barMin.X) * spanLeft, barMin.Y),
                               new Vector2(barMin.X + (barMax.X - barMin.X) * spanRight, barMax.Y),
                               Faded(Accent4(control), 0.30f), radius);
        foreach (var t in new[] { lowT, highT })
        {
            var x = barMin.X + (barMax.X - barMin.X) * t;
            drawList.AddRectFilled(new Vector2(x - 4 * scale, barMin.Y - 2 * scale),
                                   new Vector2(x + 4 * scale, barMax.Y + 2 * scale),
                                   CanvasColor(0.95f, 0.98f, 0.97f), 3 * scale);
        }

        drawList.AddRect(barMin, barMax, CanvasColor(1, 1, 1, 0.14f), radius);

        if (ImGui.IsItemActivated())
        {
            _activeGradientStop = SelectNearestStop(lowT, highT, barMin, barMax);
            BeginOperateEdit(composition, control, _activeGradientStop == 0 ? low : high,
                             ControlSurfaceAxis.Value, _activeGradientStop,
                             ReadBoundValue(composition, _activeGradientStop == 0 ? low : high));
        }

        if (ImGui.IsItemActive() && _activeGradientStop >= 0)
        {
            var mouse = ImGui.GetIO().MousePos;
            var normalized = Math.Clamp((mouse.X - barMin.X) / MathF.Max(1, barMax.X - barMin.X), 0, 1);
            UpdateOperateEdit(composition, control, _activeGradientStop == 0 ? low : high,
                              ControlSurfaceAxis.Value, _activeGradientStop,
                              DenormalizeBinding(_activeGradientStop == 0 ? low : high, normalized));
        }

        if (ImGui.IsItemDeactivated())
        {
            if (_activeGradientStop >= 0)
                EndOperateEdit(control, ControlSurfaceAxis.Value, _activeGradientStop);

            _activeGradientStop = -1;
        }
    }

    private static int SelectNearestStop(float first, float second, Vector2 barMin, Vector2 barMax)
    {
        var mouse = ImGui.GetIO().MousePos;
        var normalized = Math.Clamp((mouse.X - barMin.X) / MathF.Max(1, barMax.X - barMin.X), 0, 1);
        return MathF.Abs(normalized - first) <= MathF.Abs(normalized - second) ? 0 : 1;
    }

    /// <summary>Probe-only: opens the picker popup without a synthetic click so captures can verify it.</summary>
    private static bool AutoOpenColorPopupForTest = Environment.GetEnvironmentVariable("TIXL_TEST_COLOR_POPUP") == "1";

    private void DrawOperateColorPicker(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var channels = control.Channels;
        if (channels.Count < 4)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var drawList = ImGui.GetWindowDrawList();
        var r = NormalizeBinding(channels[0].Binding, ReadBoundValue(composition, channels[0].Binding));
        var g = NormalizeBinding(channels[1].Binding, ReadBoundValue(composition, channels[1].Binding));
        var b = NormalizeBinding(channels[2].Binding, ReadBoundValue(composition, channels[2].Binding));
        var a = NormalizeBinding(channels[3].Binding, ReadBoundValue(composition, channels[3].Binding));

        // Compact color box: the card shows the mixed color with its RGBA readout, and the
        // full picker (hue ring, saturation/value square, alpha) opens as a popup on click
        // instead of cramming every control into the small card.
        var pad = 6 * scale;
        var boxMin = new Vector2(contentMin.X, contentMin.Y + pad);
        var boxMax = new Vector2(contentMax.X, contentMax.Y - pad);
        drawList.AddRectFilled(boxMin, boxMax, ImGui.ColorConvertFloat4ToU32(new Vector4(r, g, b, 1f)), 8 * scale);
        drawList.AddRect(boxMin, boxMax, Faded(UiColors.WidgetLine, 0.5f), 8 * scale, ImDrawFlags.None, 1.5f * scale);

        var readout = $"{r:0.##}  {g:0.##}  {b:0.##}  {a:0.##}";
        var textSize = ImGui.CalcTextSize(readout);
        var textPos = new Vector2((boxMin.X + boxMax.X - textSize.X) * 0.5f, (boxMin.Y + boxMax.Y - textSize.Y) * 0.5f);
        // Shadow keeps the readout legible on light and dark fills alike.
        drawList.AddText(textPos + new Vector2(scale, scale), CanvasColor(0, 0, 0, 0.7f), readout);
        drawList.AddText(textPos, Faded(UiColors.WidgetHighlight, 0.95f), readout);

        ImGui.SetCursorScreenPos(boxMin);
        ImGui.InvisibleButton($"##colorbox{control.Id:N}", boxMax - boxMin);

        // Beside the box, top-clamped so the tall popup stays inside the surface. Popups without an
        // explicit position anchor to the pointer, which can fall outside the detached surface.
        var popupPos = new Vector2(boxMax.X + 4 * scale, MathF.Max(10 * scale, boxMax.Y - 366 * scale));
        if (ImGui.IsItemClicked())
        {
            _colorPopupPrevious = new Vector4(r, g, b, a);
            ImGui.OpenPopup(ColorEditPopup.PopupId);
            ImGui.SetNextWindowPos(popupPos, ImGuiCond.Appearing);
        }

        if (AutoOpenColorPopupForTest)
        {
            // Probe hook: keep the popup forced open so captures don't depend on first-frame timing.
            _colorPopupPrevious = new Vector4(r, g, b, a);
            ImGui.OpenPopup(ColorEditPopup.PopupId);
            ImGui.SetNextWindowPos(popupPos, ImGuiCond.Appearing);
        }

        // TiXL's shared color picker (hue wheel, HDR brightness, alpha, HSB/Hex fields, used
        // colors) runs as its own popup; it edits the vector, we forward the result to the
        // bound channels through the standard edit protocol.
        var color = new Vector4(r, g, b, a);
        InputEditStateFlags result;
        try
        {
            ControlSurfaceNativeWindow.RegisterPopups = true;
            result = ColorEditPopup.DrawPopup(ref color, _colorPopupPrevious);
        }
        finally
        {
            ControlSurfaceNativeWindow.RegisterPopups = false;
        }

        if (result != InputEditStateFlags.Nothing)
            WriteColorChannels(composition, control, channels, color, result);
    }

    private static Vector4 _colorPopupPrevious;

    /** Routes the shared color picker's edits to the widget's four bound channels. */
    private void WriteColorChannels(Instance composition, ControlSurfaceControl control,
                                    List<ControlSurfaceChannel> channels, Vector4 color, InputEditStateFlags result)
    {
        var begin = result.HasFlag(InputEditStateFlags.Started);
        var modified = result.HasFlag(InputEditStateFlags.Modified);
        var finished = result.HasFlag(InputEditStateFlags.Finished);
        if (!begin && !modified && !finished)
            return;

        var components = new[] { color.X, color.Y, color.Z, color.W };
        for (var index = 0; index < 4 && index < channels.Count; index++)
        {
            var channelBinding = channels[index].Binding;
            if (channelBinding is null || channelBinding.Mode == ControlSurfaceBindingMode.ReadOnly)
                continue;

            var value = FromWidgetValue(channelBinding, components[index]);
            if (begin)
                BeginOperateEdit(composition, control, channelBinding, ControlSurfaceAxis.Value, index, value);

            if (modified || begin)
                UpdateOperateEdit(composition, control, channelBinding, ControlSurfaceAxis.Value, index, value);

            if (finished)
                EndOperateEdit(control, ControlSurfaceAxis.Value, index);
        }
    }

    private static bool isOnValue(ControlSurfaceBinding binding, float raw)
    {
        var midpoint = (binding.Minimum + binding.Maximum) * 0.5f;
        return raw >= midpoint;
    }

    /// <summary>
    /// Relative rotary: dragging in any direction nudges the bound value by drag distance *
    /// step instead of jumping to a position, mirroring hardware endless encoders.
    /// </summary>
    private void DrawOperateEndlessEncoder(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var binding = control.Binding;
        if (binding is null)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var area = new Vector2(contentMax.X - contentMin.X, contentMax.Y - contentMin.Y);
        var radius = MathF.Max(8, MathF.Min(area.X, area.Y) * 0.42f);
        var center = new Vector2((contentMin.X + contentMax.X) * 0.5f, (contentMin.Y + contentMax.Y) * 0.5f);

        ImGui.SetCursorScreenPos(center - new Vector2(radius, radius));
        ImGui.InvisibleButton("##encoder", new Vector2(radius * 2, radius * 2));

        var liveRaw = ReadBoundValue(composition, binding);
        var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, -1);
        var step = binding.Step > 0 ? binding.Step : (binding.Maximum - binding.Minimum) / 20f;
        if (ImGui.IsItemActivated() && binding.Mode != ControlSurfaceBindingMode.ReadOnly)
            BeginOperateEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, liveRaw);

        if (ImGui.IsItemActive() && binding.Mode != ControlSurfaceBindingMode.ReadOnly)
        {
            var delta = ImGui.GetIO().MouseDelta.X + ImGui.GetIO().MouseDelta.Y;
            if (MathF.Abs(delta) > 0.001f)
            {
                var newRaw = Math.Clamp(liveRaw + delta * step / (40 * scale), binding.Minimum, binding.Maximum);
                UpdateOperateEdit(composition, control, binding, ControlSurfaceAxis.Value, -1, newRaw);
                value = ToWidgetValue(binding, newRaw);
            }
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
            EndOperateEdit(control, ControlSurfaceAxis.Value, -1);

        var drawList = ImGui.GetWindowDrawList();
        var normalized = Math.Clamp((value - binding.Minimum) / MathF.Max(0.00001f, binding.Maximum - binding.Minimum), 0, 1);
        drawList.AddCircleFilled(center, radius, CanvasColor(0.050f, 0.058f, 0.075f));
        drawList.AddCircle(center, radius, CanvasColor(1, 1, 1, 0.25f), 28, 1.5f);

        // Tick ring: the filled portion shows the current value, ticks hint the relative nature.
        const int segments = 24;
        var startAngle = MathF.PI * 0.75f;
        var sweep = MathF.PI * 1.5f;
        var previous = center + new Vector2(MathF.Cos(startAngle), MathF.Sin(startAngle)) * (radius - 3);
        for (var i = 1; i <= segments; i++)
        {
            var t = i / (float)segments;
            var angle = startAngle + sweep * t;
            var point = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * (radius - 3);
            drawList.AddLine(previous, point,
                             t <= normalized ? Faded(Accent4(control), 0.8f) : CanvasColor(1, 1, 1, 0.1f),
                             MathF.Max(1.5f, radius * 0.07f));
            previous = point;
        }

        var pointerAngle = startAngle + sweep * normalized;
        drawList.AddLine(center,
                         center + new Vector2(MathF.Cos(pointerAngle), MathF.Sin(pointerAngle)) * (radius * 0.7f),
                         CanvasColor(0.95f, 0.95f, 0.95f), MathF.Max(1.5f, radius * 0.08f));
        // A bright tick at the ring edge makes the relative encoder's current position readable at a glance.
        var tip = center + new Vector2(MathF.Cos(pointerAngle), MathF.Sin(pointerAngle)) * (radius - 3);
        drawList.AddCircleFilled(tip, MathF.Max(2.5f, radius * 0.09f), CanvasColor(0.95f, 0.95f, 0.95f));
        drawList.AddCircleFilled(center, radius * 0.34f, CanvasColor(0.13f, 0.14f, 0.16f));

        var text = FormatBindingValue(binding, FromWidgetValue(binding, value));
        var textSize = ImGui.CalcTextSize(text);
        drawList.AddText(new Vector2(contentMin.X + (area.X - textSize.X) * 0.5f, contentMax.Y - textSize.Y),
                         CanvasColor(1, 1, 1, 0.45f), text);
    }

    /// <summary>
    /// Read-only grid of indicator lamps, one per bound channel, lit by each value.
    /// </summary>
    private void DrawOperateLedMatrix(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var channels = control.Channels;
        if (channels.Count == 0)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var columns = Math.Clamp(control.Columns, 1, channels.Count);
        var rows = (channels.Count + columns - 1) / columns;
        var spacing = 3 * scale;
        var cellWidth = (contentMax.X - contentMin.X - spacing * (columns - 1)) / columns;
        var cellHeight = (contentMax.Y - contentMin.Y - spacing * (rows - 1)) / rows;
        var drawList = ImGui.GetWindowDrawList();

        for (var index = 0; index < channels.Count; index++)
        {
            var channel = channels[index];
            var binding = channel.Binding;
            if (binding is null)
                continue;

            var column = index % columns;
            var row = index / columns;
            var min = contentMin + new Vector2(column * (cellWidth + spacing), row * (cellHeight + spacing));
            var max = min + new Vector2(cellWidth, cellHeight);
            var normalized = NormalizeBinding(binding, ReadBoundValue(composition, binding));
            drawList.AddRectFilled(min, max, CanvasColor(1, 1, 1, 0.07f), 3 * scale);
            if (normalized > 0.01f)
            {
                var lit = MathF.Min(1f, 0.25f + normalized * 0.75f);
                drawList.AddRectFilled(min, max, Faded(Accent4(control), lit), 3 * scale);
            }
        }
    }

    /// <summary>
    /// ADSR envelope: four draggable points (attack, decay, sustain, release) driving four
    /// bound parameters. Each point maps to its channel's widget value.
    /// </summary>
    private void DrawOperateEnvelope(Instance composition, ControlSurfaceControl control, Vector2 contentMin, Vector2 contentMax)
    {
        var channels = control.Channels;
        if (channels.Count < 4)
        {
            DrawMissingBinding(control, contentMin);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var drawList = ImGui.GetWindowDrawList();
        var width = contentMax.X - contentMin.X;
        var height = contentMax.Y - contentMin.Y;

        // Normalized widget values 0..1 per stage (scaled by each binding's own range).
        var stages = new float[4];
        for (var index = 0; index < 4; index++)
        {
            var binding = channels[index].Binding;
            if (binding is null)
                continue;

            var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, index);
            stages[index] = Math.Clamp((value - binding.Minimum) / MathF.Max(0.00001f, binding.Maximum - binding.Minimum), 0, 1);
        }

        // An all-zero envelope draws as a degenerate cluster - render a readable default ADSR
        // silhouette (dimmed) so the widget looks intentional before any stage is turned up.
        var allStagesZero = stages.All(stage => stage < 0.02f);
        if (allStagesZero)
            stages = [0.18f, 0.32f, 0.5f, 0.3f];

        // Classic ADSR silhouette: attack rises, decay falls to the sustain level which holds
        // until the release starts and falls back to zero.
        var x0 = contentMin.X;
        var top = contentMin.Y;
        var bottom = contentMax.Y;
        var attackX = x0 + MathF.Max(0.06f, stages[0] * 0.34f) * width;
        var decayX = attackX + MathF.Max(0.08f, stages[1] * 0.3f) * width;
        var sustainY = top + (1f - (0.1f + stages[2] * 0.85f)) * height;
        var releaseX = x0 + MathF.Max(0.12f, 0.25f + stages[3] * 0.7f) * width;
        var sustainEndX = MathF.Max(decayX + 4, releaseX - 4);

        var shape = new[]
                    {
                        new Vector2(x0, bottom),
                        new Vector2(attackX, top),
                        new Vector2(decayX, sustainY),
                        new Vector2(sustainEndX, sustainY),
                        new Vector2(releaseX, bottom),
                    };
        drawList.AddPolyline(ref shape[0], 5, Faded(Accent4(control), allStagesZero ? 0.4f : 0.85f), ImDrawFlags.None, 2 * scale);
        drawList.AddRectFilled(contentMin, contentMax, CanvasColor(1, 1, 1, 0.03f));
        drawList.AddRect(contentMin, contentMax, CanvasColor(1, 1, 1, 0.12f));

        // Drag handles: A/D/R on the x axis, S on the y axis. Each writes to its channel slot.
        var handles = new[] { "A", "D", "S", "R" };
        var handlePositions = new[] { new Vector2(attackX, top + 4 * scale), new Vector2(decayX, sustainY),
                                      new Vector2(sustainEndX, sustainY), new Vector2(releaseX, bottom - 4 * scale) };
        // Stage letters collide when handles bunch up (short D/R), so skip overlapped labels.
        var lastLabelEnd = float.MinValue;
        for (var index = 0; index < 4; index++)
        {
            var binding = channels[index].Binding;
            if (binding is null)
                continue;

            var pos = handlePositions[index];
            ImGui.SetCursorScreenPos(pos - new Vector2(14 * scale, 14 * scale));
            ImGui.InvisibleButton($"##env{index}", new Vector2(28 * scale, 28 * scale));
            var value = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, index);
            var changed = false;
            if (ImGui.IsItemActive() && binding.Mode != ControlSurfaceBindingMode.ReadOnly)
            {
                var delta = index == 2 ? -ImGui.GetIO().MouseDelta.Y : ImGui.GetIO().MouseDelta.X;
                if (MathF.Abs(delta) > 0.001f)
                {
                    var span = index == 2 ? height : width * 0.6f;
                    value = Math.Clamp(value + delta * (binding.Maximum - binding.Minimum) / span,
                                       binding.Minimum, binding.Maximum);
                    changed = true;
                }
            }

            HandleOperateSliderEdit(composition, control, binding, ControlSurfaceAxis.Value, index, ref value, changed);

            var active = ImGui.IsItemHovered() || ImGui.IsItemActive();
            drawList.AddCircleFilled(pos, HandleRadius(scale),
                                     active ? Faded(UiColors.WidgetHighlight, 0.95f) : Faded(Accent4(control), 0.7f),
                                     12);
            var labelPos = pos + new Vector2(9 * scale, -textOffsetY() * scale);
            var labelWidth = ImGui.CalcTextSize(handles[index]).X;
            if (active || (labelPos.X > lastLabelEnd && labelPos.X + labelWidth < contentMax.X - 2 * scale))
            {
                drawList.AddText(labelPos, CanvasColor(1, 1, 1, active ? 0.95f : 0.6f), handles[index]);
                lastLabelEnd = labelPos.X + labelWidth + 2 * scale;
            }
        }
    }

    private static float textOffsetY()
    {
        return ImGui.CalcTextSize("A").Y + 2;
    }

    private float ReadBoundValue(Instance composition, ControlSurfaceBinding binding)
    {
        return FindInputValue(composition, binding.CompositionChildId, binding.InputId, binding.ComponentIndex) ?? binding.Minimum;
    }

    /// <summary>
    /// True when a binding with this component index can write the input's value: scalar
    /// inputs accept whole-value bindings, vector inputs only accept per-component ones.
    /// </summary>
    internal static bool IsWritableBindingInput(InputValue? value, int componentIndex)
    {
        return value switch
        {
            InputValue<float> => componentIndex < 0,
            InputValue<Vector2> or InputValue<Vector3> or InputValue<Vector4> => componentIndex >= 0,
            _ => false,
        };
    }

    /// <summary>
    /// Copies the input's current vector and overwrites ONE component: the returned InputValue
    /// is a fresh clone safe to hand to ChangeInputValueCommand without mutating the live input.
    /// </summary>
    internal static InputValue? CreateComponentInput(InputValue value, int componentIndex, float componentValue)
    {
        switch (value)
        {
            case InputValue<Vector2> vector2:
                var copy2 = vector2.Value;
                switch (componentIndex)
                {
                    case 0: copy2.X = componentValue; break;
                    case 1: copy2.Y = componentValue; break;
                    default: return null;
                }

                return new InputValue<Vector2>(copy2);
            case InputValue<Vector3> vector3:
                var copy3 = vector3.Value;
                switch (componentIndex)
                {
                    case 0: copy3.X = componentValue; break;
                    case 1: copy3.Y = componentValue; break;
                    case 2: copy3.Z = componentValue; break;
                    default: return null;
                }

                return new InputValue<Vector3>(copy3);
            case InputValue<Vector4> vector4:
                var copy4 = vector4.Value;
                switch (componentIndex)
                {
                    case 0: copy4.X = componentValue; break;
                    case 1: copy4.Y = componentValue; break;
                    case 2: copy4.Z = componentValue; break;
                    case 3: copy4.W = componentValue; break;
                    default: return null;
                }

                return new InputValue<Vector4>(copy4);
            default:
                return null;
        }
    }

    /// <summary>
    /// Builds the InputValue an operate edit writes for a binding: a plain scalar for scalar
    /// bindings, or a copy of the live vector with the bound component replaced. Returns null
    /// when the widget's scalar value cannot be mapped onto the bound input (a whole-vector
    /// binding without a component index) — callers must skip the write instead of building a
    /// mismatched value, which would trip InputValue&lt;T&gt;.Assign's type assert (FailFast).
    /// </summary>
    internal InputValue? BuildBindingInputValue(Instance composition, ControlSurfaceBinding binding, float value)
    {
        if (!composition.Symbol.Children.TryGetValue(binding.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(binding.InputId, out var input))
        {
            return binding.ComponentIndex < 0 ? new InputValue<float>(value) : null;
        }

        if (binding.ComponentIndex >= 0)
            return CreateComponentInput(input.Value, binding.ComponentIndex, value);

        return input.Value is InputValue<float> ? new InputValue<float>(value) : null;
    }

    private static string? FindInputString(Instance composition, ControlSurfaceBinding binding)
    {
        if (!composition.Children.TryGetChildInstance(binding.CompositionChildId, out var childInstance, allowCreate: false)
            || childInstance.GetInput(binding.InputId) is not InputSlot<string> inputSlot)
        {
            return null;
        }

        return inputSlot.GetCurrentValue();
    }

    private static float ToWidgetValue(ControlSurfaceBinding binding, float raw)
    {
        // Composition space -> widget space: undo the invert mirror, then undo the response curve,
        // matching the server's Map(value) -> optional Invert() pipeline in the opposite direction.
        var mirrored = binding.Invert ? ControlSurfaceValueMapper.Invert(binding, raw) : raw;
        return ControlSurfaceValueMapper.Unmap(mirrored, binding);
    }

    private static float FromWidgetValue(ControlSurfaceBinding binding, float widgetValue)
    {
        // Widget space -> composition space: apply the response curve, then the invert mirror,
        // exactly like the dashboard server's HandleValueChange path.
        var mapped = ControlSurfaceValueMapper.Map(widgetValue, binding);
        return binding.Invert ? ControlSurfaceValueMapper.Invert(binding, mapped) : mapped;
    }

    /// <summary>Widget types whose single scalar value can be typed exactly via a double-click popup.</summary>
    private static bool IsValueEditableType(ControlSurfaceControlType type) =>
        type is ControlSurfaceControlType.Fader
            or ControlSurfaceControlType.Crossfader
            or ControlSurfaceControlType.Knob
            or ControlSurfaceControlType.Timeline;

    /// <summary>
    /// Double-click a scalar card to type an exact value. The popup lives in the card's ID scope
    /// (like the color picker popup) and commits through CommitOperateValue on Enter.
    /// </summary>
    private void DrawOperateValueEditPopup(Instance composition, ControlSurfaceControl control, Vector2 min, Vector2 max)
    {
        if (_operateLayoutEdit || control.Binding is not { } binding || binding.Mode == ControlSurfaceBindingMode.ReadOnly)
            return;

        var scale = T3Ui.UiScaleFactor;
        // The surface just attached or detached: popups must not survive that transition
        // (their window context changes underneath them), so queue a clean close.
        if (ControlSurfaceNativeWindow.IsDetached != _valueEditWasDetached)
        {
            _valueEditWasDetached = ControlSurfaceNativeWindow.IsDetached;
            if (_valueEditControlId != Guid.Empty)
                _closeValueEditForDetach = true;
        }

        // Probe hook (integration tests only): force the popup open so captures do not depend
        // on synthetic double-click timing. The FIRST editable card in draw order claims the
        // hook per frame, so only one popup is ever open.
        var forceOpen = false;
        if (Environment.GetEnvironmentVariable("TIXL_TEST_VALUE_EDIT") == "1")
        {
            var frame = ImGui.GetFrameCount();
            if (_valueEditHookFrame != frame)
            {
                _valueEditHookFrame = frame;
                _valueEditHookControl = control.Id;
            }

            forceOpen = _valueEditHookControl == control.Id;
        }

        if ((_valueEditControlId != control.Id && ImGui.IsMouseHoveringRect(min, max) && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            || (forceOpen && _valueEditControlId != control.Id))
        {
            // Only open when the popup is not already up: re-issuing OpenPopup on an open popup
            // keeps it in its "appearing" state every frame, which re-seeds the typed value and
            // starves the input widget's edit state.
            if (!ImGui.IsPopupOpen("##csValueEdit"))
            {
                _valueEditControlId = control.Id;
                _valueEditValue = OperateDisplayValue(composition, control, binding, ControlSurfaceAxis.Value, -1);
                var io = ImGui.GetIO();
                // Anchor to the card (a real double-click has the cursor on the card anyway):
                // pointer-anchored popups can land outside the detached surface's captured rect.
                var popupPos = new Vector2(Math.Clamp(min.X + 8 * scale, 8 * scale, MathF.Max(8 * scale, io.DisplaySize.X - 270 * scale)),
                                           Math.Clamp(min.Y + 26 * scale, 8 * scale, MathF.Max(8 * scale, io.DisplaySize.Y - 120 * scale)));
                ImGui.SetNextWindowPos(popupPos, ImGuiCond.Appearing);
                ImGui.OpenPopup("##csValueEdit");
            }
            else
            {
                _valueEditControlId = control.Id;
            }
        }

        if (_valueEditControlId != control.Id)
            return;

        try
        {
            ControlSurfaceNativeWindow.RegisterPopups = true;
            if (ImGui.BeginPopup("##csValueEdit"))
            {
                if (_closeValueEditForDetach)
                {
                    // A detach toggle is waiting: end the popup (and its active text input)
                    // on this frame so the transition happens without it.
                    _closeValueEditForDetach = false;
                    _valueEditControlId = Guid.Empty;
                    ImGui.CloseCurrentPopup();
                    ImGui.EndPopup();
                    return;
                }

                ControlSurfaceNativeWindow.RegisterCurrentList();
                ImGui.TextUnformatted(control.Label);
                ImGui.TextDisabled($"{binding.Minimum:0.###} to {binding.Maximum:0.###} - Enter to set, Esc to cancel");
                ImGui.SetNextItemWidth(220 * scale);
                // Note: no EnterReturnsTrue here - the vendored cimgui asserts that flag must
                // not be passed to the float-input wrappers (abort in Debug builds).
                // Single-line inputs deactivate on Enter, so IsItemDeactivatedAfterEdit
                // covers both Enter and click-away commits.
                ImGui.InputFloat("##typedValue", ref _valueEditValue, 0f, 0f, "%.5g");
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    var typed = Math.Clamp(_valueEditValue, binding.Minimum, binding.Maximum);
                    CommitOperateValue(composition, control, binding, ControlSurfaceAxis.Value, -1, FromWidgetValue(binding, typed));
                    ImGui.CloseCurrentPopup();
                    _valueEditControlId = Guid.Empty;
                    _status = $"Set {control.Label} to {typed:0.###}.";
                }

                if (ImGui.IsKeyPressed(ImGuiKey.Escape))
                {
                    ImGui.CloseCurrentPopup();
                    _valueEditControlId = Guid.Empty;
                }

                ImGui.EndPopup();
            }
            else if (_valueEditControlId == control.Id)
            {
                // Clicked away: the popup closed without Enter.
                _valueEditControlId = Guid.Empty;
            }
        }
        finally
        {
            ControlSurfaceNativeWindow.RegisterPopups = false;
        }
    }

    /// <summary>Touch mode (UserSettings) enlarges hit targets — grips, handles and cell padding — for touch screens.</summary>
    private static bool TouchMode => UserSettings.Config.ControlSurfaceTouchMode;

    /// <summary>Radius of interactive handle dots: bigger in touch mode so fingers can grab them.</summary>
    private static float HandleRadius(float scale) => (TouchMode ? 13f : 9f) * scale;

    // OLED Stage palette (night-proof): near-black canvas, semantic accents, accent only where active.
    private static readonly Vector4 OledAccent4 = new(0f, 0.62f, 0.72f, 1f);        // dim cyan #00A0B8 - the single, night-proof accent

    private static Vector4 Accent4(ControlSurfaceControl control) => OledAccent4;

    private static uint Accent(ControlSurfaceControl control) => ImGui.ColorConvertFloat4ToU32(Accent4(control));

    private static uint Faded(Vector4 color, float alpha) => ImGui.ColorConvertFloat4ToU32(new Vector4(color.X, color.Y, color.Z, color.W * alpha));

    private static Vector4 Faded4(Vector4 color, float alpha) => new(color.X, color.Y, color.Z, color.W * alpha);

    // -- Theme wiring --------------------------------------------------------------------------------
    // The surface reads the editor's theme colors so the dashboard always follows the user's theme.

    /// <summary>Faint strokes: card borders, separators, hairlines (WidgetLine, usually faded).</summary>
    private static uint Faded(Color color, float factor)
        => ImGui.ColorConvertFloat4ToU32(new Vector4(color.R, color.G, color.B, color.A * factor));

    /// <summary>Vector4 variant for ImGui style pushes.</summary>
    private static Vector4 Faded4(Color color, float factor)
        => new(color.R, color.G, color.B, color.A * factor);

    /// <summary>
    /// Card titles wrap to at most <paramref name="maxLines"/> lines instead of truncating:
    /// words flow onto the next line, and a remainder past the budget is marked with an
    /// ellipsis on the last line.
    /// </summary>
    private static List<string> WrapCardTitle(string rawTitle, float maxWidth, int maxLines)
    {
        var title = string.IsNullOrWhiteSpace(rawTitle) ? "Control" : rawTitle.Trim();
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        var current = string.Empty;
        for (var index = 0; index < words.Length; index++)
        {
            var candidate = current.Length == 0 ? words[index] : current + " " + words[index];
            if (current.Length == 0 || ImGui.CalcTextSize(candidate).X <= maxWidth)
            {
                current = candidate;
                continue;
            }

            lines.Add(current);
            current = words[index];
            if (lines.Count == maxLines)
                break;
        }

        if (lines.Count < maxLines && current.Length > 0)
            lines.Add(current);

        if (lines.Count == 0)
            lines.Add(FitLabelWithEllipsis(title, maxWidth));

        // Words that did not fit must not disappear silently: mark the last line.
        var consumedWords = lines.Sum(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        if (consumedWords < words.Length)
            lines[^1] = FitLabelWithEllipsis(lines[^1] + "…", maxWidth);

        return lines;
    }

    private static float NormalizeBinding(ControlSurfaceBinding binding, float raw)
    {
        var widgetValue = ToWidgetValue(binding, raw);
        var range = binding.Maximum - binding.Minimum;
        if (MathF.Abs(range) < 0.00001f)
            return 0;

        return Math.Clamp((widgetValue - binding.Minimum) / range, 0, 1);
    }

    private static float DenormalizeBinding(ControlSurfaceBinding binding, float normalized)
    {
        var clamped = Math.Clamp(normalized, 0, 1);
        return FromWidgetValue(binding, binding.Minimum + clamped * (binding.Maximum - binding.Minimum));
    }

    private static float Quantize(ControlSurfaceBinding binding, float value)
    {
        var clamped = Math.Clamp(value, binding.Minimum, binding.Maximum);
        if (binding.Step <= 0)
            return clamped;

        var steps = MathF.Round((clamped - binding.Minimum) / binding.Step);
        return Math.Clamp(binding.Minimum + steps * binding.Step, binding.Minimum, binding.Maximum);
    }

    private static string FormatBinding(ControlSurfaceBinding binding)
    {
        return binding.Step >= 1f ? "%.0f" : "%.2f";
    }

    private static string FormatBindingValue(ControlSurfaceBinding binding, float value)
    {
        return binding.Step >= 1f ? value.ToString("0") : value.ToString("0.00");
    }

    private void DrawOperateValueBadge(Vector2 contentMax, ControlSurfaceBinding binding, float widgetValue)
    {
        var text = FormatBindingValue(binding, FromWidgetValue(binding, widgetValue));
        DrawValueChip(ImGui.GetWindowDrawList(), contentMax, text);
    }

    /// <summary>
    /// Draws a live value in a small rounded chip: dim dark backing with a bright but
    /// controlled text - readable in a dark venue without any large bright surface.
    /// Anchored so the chip's bottom-right corner sits at <paramref name="rightAnchor"/>.
    /// </summary>
    private static void DrawValueChip(ImDrawListPtr drawList, Vector2 rightAnchor, string text)
    {
        var scale = T3Ui.UiScaleFactor;
        var textSize = ImGui.CalcTextSize(text);
        var padX = 7 * scale;
        var padY = 3 * scale;
        var chipMax = rightAnchor;
        var chipMin = chipMax - new Vector2(textSize.X + padX * 2, textSize.Y + padY * 2);
        drawList.AddRectFilled(chipMin, chipMax, CanvasColor(0f, 0f, 0f, 0.6f), 5 * scale);
        drawList.AddRect(chipMin, chipMax, Faded(UiColors.WidgetLine, 0.5f), 5 * scale);
        drawList.AddText(chipMin + new Vector2(padX, padY), Faded(UiColors.WidgetHighlight, 0.95f), text);
    }

    private void DrawMissingBinding(ControlSurfaceControl control, Vector2 contentMin)
    {
        ImGui.SetCursorScreenPos(contentMin);
        ImGui.TextDisabled($"{ShortenCanvasLabel(control.Label, 18)} - unbound");

        // Never leave the operator staring at an empty card: offer a one-click jump to the
        // inspector where the widget can be bound or learned.
        var scale = T3Ui.UiScaleFactor;
        ImGui.SetCursorScreenPos(contentMin + new Vector2(0, ImGui.GetTextLineHeight() + 6 * scale));
        if (ImGui.SmallButton($"Click to bind##bind{control.Id:N}"))
        {
            _operateMode = false;
            _selectedControlId = control.Id;
            _status = $"Binding {control.Label}: pick an input in the inspector, or use Map a parameter.";
        }
    }

    private void HandleOperateSliderEdit(Instance composition,
                                         ControlSurfaceControl control,
                                         ControlSurfaceBinding binding,
                                         ControlSurfaceAxis axis,
                                         int channel,
                                         ref float widgetValue,
                                         bool changed)
    {
        if (ImGui.IsItemActivated())
            BeginOperateEdit(composition, control, binding, axis, channel, FromWidgetValue(binding, widgetValue));

        if (changed || ImGui.IsItemActive() && ImGui.IsItemEdited())
            UpdateOperateEdit(composition, control, binding, axis, channel, FromWidgetValue(binding, widgetValue));

        if (ImGui.IsItemDeactivatedAfterEdit())
            EndOperateEdit(control, axis, channel);
    }

    private void CommitOperateValue(Instance composition,
                                    ControlSurfaceControl control,
                                    ControlSurfaceBinding binding,
                                    ControlSurfaceAxis axis,
                                    int channel,
                                    float rawValue)
    {
        BeginOperateEdit(composition, control, binding, axis, channel, rawValue);
        UpdateOperateEdit(composition, control, binding, axis, channel, rawValue);
        EndOperateEdit(control, axis, channel);
    }

    private void BeginOperateEdit(Instance composition,
                                  ControlSurfaceControl control,
                                  ControlSurfaceBinding binding,
                                  ControlSurfaceAxis axis,
                                  int channel,
                                  float value)
    {
        var key = (control.Id, axis, channel);
        if (_operateCommands.ContainsKey(key) || binding.Mode == ControlSurfaceBindingMode.ReadOnly)
            return;

        var state = GetSlotState(key);
        state.LastWidgetValue = value;
        if (binding.TakeoverMode == ControlSurfaceTakeoverMode.Override)
            state.OverrideActive = true;

        if (!composition.Symbol.Children.TryGetValue(binding.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(binding.InputId, out var input)
            || !composition.Children.TryGetChildInstance(binding.CompositionChildId, out var childInstance, allowCreate: false))
        {
            return;
        }

        try
        {
            var newValue = BuildBindingInputValue(composition, binding, value);
            if (newValue == null)
            {
                // A scalar widget cannot drive a whole vector input; ask for a rebind instead
                // of building a mismatched value that would fail InputValue<T>.Assign.
                _status = $"{control.Label} needs a component binding (e.g. / X) for a vector input - rebind it.";
                return;
            }

            _operateCommands[key] = new ChangeInputValueCommand(composition.Symbol,
                                                                binding.CompositionChildId,
                                                                input,
                                                                newValue,
                                                                childInstance);
        }
        catch (Exception exception)
        {
            _status = $"Could not edit {control.Label}: {exception.GetBaseException().Message}";
        }
    }

    private void UpdateOperateEdit(Instance composition,
                                   ControlSurfaceControl control,
                                   ControlSurfaceBinding binding,
                                   ControlSurfaceAxis axis,
                                   int channel,
                                   float value)
    {
        if (binding.Mode == ControlSurfaceBindingMode.ReadOnly)
            return;

        var raw = Quantize(binding, value);
        var key = (control.Id, axis, channel);
        var state = GetSlotState(key);

        // Soft takeover: while the widget has not caught the input it only displays the live
        // value; writes happen once the user's movement crosses it.
        if (binding.TakeoverMode == ControlSurfaceTakeoverMode.Catch && !state.Caught)
        {
            var filtered = ControlSurfaceTakeover.FilterWrite(binding.TakeoverMode,
                                                              caught: false,
                                                              state.LastWidgetValue,
                                                              raw,
                                                              ReadBoundValue(composition, binding));
            if (filtered is not { } writeValue)
                return;

            raw = Quantize(binding, writeValue);
        }

        state.Caught = true;
        state.LastWidgetValue = raw;

        if (!_operateCommands.TryGetValue(key, out var command))
        {
            BeginOperateEdit(composition, control, binding, axis, channel, raw);
            if (!_operateCommands.TryGetValue(key, out command))
                return;
        }

        try
        {
            var updatedValue = BuildBindingInputValue(composition, binding, raw);
            if (updatedValue == null)
                return;

            command.AssignNewValue(updatedValue);
            if (channel >= 0)
                _server?.SetValue(control.Id, channel, raw);
            else
                _server?.SetValue(control.Id, axis, raw);
        }
        catch (Exception exception)
        {
            _status = $"Could not edit {control.Label}: {exception.GetBaseException().Message}";
        }
    }

    /// <summary>Releases an active Override so the widget mirrors the input's live value again.</summary>
    private void ReleaseSlotOverride(ControlSurfaceControl control, ControlSurfaceAxis axis, int channel)
    {
        if (_slotStates.TryGetValue((control.Id, axis, channel), out var state))
        {
            state.OverrideActive = false;
            state.Caught = false;
        }
    }

    private ControlSurfaceSlotState GetSlotState((Guid ControlId, ControlSurfaceAxis Axis, int Channel) key)
    {
        if (!_slotStates.TryGetValue(key, out var state))
        {
            state = new ControlSurfaceSlotState();
            _slotStates[key] = state;
        }

        return state;
    }

    /// <summary>
    /// Widget-space display value for a binding: normally mirrors the input's live value, but an
    /// active Override keeps showing the widget's own last written value.
    /// </summary>
    private float OperateDisplayValue(Instance composition,
                                      ControlSurfaceControl control,
                                      ControlSurfaceBinding binding,
                                      ControlSurfaceAxis axis,
                                      int channel)
    {
        var raw = ReadBoundValue(composition, binding);
        var state = GetSlotState((control.Id, axis, channel));
        if (binding.TakeoverMode == ControlSurfaceTakeoverMode.Override && state.OverrideActive)
            raw = state.LastWidgetValue;

        return ToWidgetValue(binding, raw);
    }

    private void EndOperateEdit(ControlSurfaceControl control, ControlSurfaceAxis axis, int channel)
    {
        if (_operateCommands.Remove((control.Id, axis, channel), out var command))
            UndoRedoStack.Add(command);
    }
}
