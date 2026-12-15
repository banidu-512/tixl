#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ImGuiNET;
using NAudio.Midi;
using T3.Core.Operator;
using T3.Core.Operator.Slots;
using T3.Core.Settings;
using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using T3.Editor.Gui.Input;
using T3.Editor.Gui.Styling;
using T3.Editor.Gui.Windows.Layouts;
using T3.Editor.UiModel;
using T3.Editor.UiModel.Commands;
using T3.Editor.UiModel.Commands.ControlSurfaces;
using T3.Editor.UiModel.Commands.Graph;
using T3.Editor.UiModel.ProjectHandling;
using T3.Editor.UiModel.Selection;
using T3.Core.SystemUi;
using T3.Editor.Gui.UiHelpers;
using T3.IoServices.Midi;

namespace T3.Editor.Gui.Windows;

/// <summary>Edits composition-owned browser surfaces and hosts the selected layout for performance.</summary>
internal sealed partial class ControlSurfaceWindow : Window
{
    public ControlSurfaceWindow()
    {
        Config.Title = "Control Surfaces";
        MenuTitle = "Control Surfaces";
        WindowSizeOverride = new Vector2(700, 820);
        _port = Math.Clamp(UserSettings.Config.ControlSurfaceDashboardPort, 1, 65535);
        _allowLanClients = UserSettings.Config.ControlSurfaceAllowLanClients;
        UndoRedoStack.CommandAdded += OnCommandAddedForLearn;
    }

    internal override IReadOnlyList<Window> GetInstances() => [this];

    /// <summary>
    /// While natively detached the outer window hides its title bar and background so nothing but the
    /// dock tab remains visible in the main editor view - the detached second window shows the content.
    /// The inner window is also locked against ImGui-side resize and move: a drag near the window edge
    /// would otherwise start an ImGui resize of the source (which the forced frame rect then fights),
    /// making the surface resize inside a fixed-size OS window. Only the native window's real border
    /// may resize it. While the pointer works the detached window (KeepFrontmost) the source keeps
    /// accepting its mapped input; the moment the pointer is back over the main editor the source
    /// becomes input-transparent, otherwise the invisible full-viewport window swallows every
    /// main-view click.
    /// </summary>
    protected override ImGuiWindowFlags BeginWindowFlags =>
        base.BeginWindowFlags | DetachedChromeFlags;

    /// <summary>The content child carries the same detached input transparency as the outer chrome.</summary>
    protected override ImGuiWindowFlags InnerChildFlags => WindowFlags | DetachedChromeFlags;

    private ImGuiWindowFlags DetachedChromeFlags
    {
        get
        {
            if (!ControlSurfaceNativeWindow.IsDetached)
                return ImGuiWindowFlags.None;

            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoBackground
                        | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove;
            if (!ControlSurfaceNativeWindow.KeepFrontmost)
                flags |= ImGuiWindowFlags.NoInputs;
            return flags;
        }
    }

    private bool _restorePreDetachRect;
    private Vector2 _preDetachPos;
    private Vector2 _preDetachSize;

    /// <summary>
    /// While natively detached the hidden source window resizes to the second OS window's logical
    /// size (clamped to the main viewport, which ImGui never renders beyond), so the surface
    /// re-lays-out at real size with fixed widget cells and maps 1:1. On attach the window is
    /// restored to where it was before detaching.
    /// </summary>
    protected override (Vector2 Pos, Vector2 Size)? ForcedFrameRect
    {
        get
        {
            if (ControlSurfaceNativeWindow.IsDetached && ControlSurfaceNativeWindow.TryGetDetachedLogicalSize(out var detachedSize))
            {
                if (!_restorePreDetachRect)
                {
                    _restorePreDetachRect = true;
                    _preDetachPos = LastWindowPosition;
                    _preDetachSize = LastWindowSize;
                }

                // While the pointer operates the detached window, the source window must win hover
                // over the main view it overlaps; as soon as the mouse returns to the main editor
                // (its events clear the flag), normal z-order resumes and the main view is usable.
                if (ControlSurfaceNativeWindow.KeepFrontmost)
                    ImGui.SetNextWindowFocus();

                var viewport = ImGui.GetMainViewport();
                var maxSize = Vector2.Max(new Vector2(320, 240), viewport.WorkSize - new Vector2(16, 16));
                var size = Vector2.Min(detachedSize, maxSize);
                var pos = Vector2.Clamp(_preDetachPos,
                                        viewport.Pos + new Vector2(8, 8),
                                        Vector2.Max(viewport.Pos + new Vector2(8, 8),
                                                    viewport.Pos + viewport.WorkSize - size - new Vector2(8, 8)));
                return (pos, size);
            }

            if (!_restorePreDetachRect)
                return null;

            _restorePreDetachRect = false;
            if (_preDetachSize == default)
                return null;

            return (_preDetachPos, _preDetachSize);
        }
    }

    /// <summary>
    /// Called once per editor frame. Kestrel callbacks only enqueue/coalesce values; all composition
    /// lookups and undoable edits happen here on the UI thread.
    /// </summary>
    internal void ProcessPendingChanges()
    {
        CompleteServerTransition();
        StopIfBindingContextChanged();

        // Consumed here rather than only in DrawContent: with the window hidden the dock tab stops
        // drawing entirely, and an unconsumed toggle would leave a detached second window as a
        // frozen zombie that can neither close nor reattach. On the visible path DrawContent stays
        // authoritative: it detaches only while no value-edit text input is active, so this early
        // consumption must not preempt that guard.
        if (!Config.Visible || _valueEditControlId == Guid.Empty)
            ControlSurfaceNativeWindow.HandlePendingToggle();

        // The LAN toggle stops a running dashboard; restart it once the port is released.
        if (_pendingLanRestart && !DashboardIsRunning)
        {
            _pendingLanRestart = false;
            StartDashboard();
        }

        if (_server is null || !_server.IsRunning || _isStopping || _layout is null)
            return;

        foreach (var pair in _pendingChanges)
        {
            if (!_pendingChanges.TryRemove(pair.Key, out var change))
                continue;

            ApplyRemoteChange(change);
        }

        UpdateBrowserFeedback();
    }

    /// <summary>CC number the integration-test MIDI route listens for (see <see cref="StartIntegrationTestDashboard"/>).</summary>
    public const int IntegrationTestMidiController = 7;

    internal bool StartIntegrationTestDashboard(Guid childId,
                                                Guid inputId,
                                                int port,
                                                out Guid layoutId,
                                                out Guid controlId,
                                                out string error,
                                                Guid? secondInputId = null,
                                                string? oscAddress = null,
                                                int oscPort = 0,
                                                string? oscFeedbackAddress = null,
                                                int oscFeedbackPort = 0,
                                                bool composite = false,
                                                bool pads = false,
                                                bool midi = false,
                                                string? widgetTypes = null)
    {
        layoutId = Guid.Empty;
        controlId = Guid.Empty;
        error = "";

        var composition = ProjectView.Focused?.CompositionInstance;
        if (composition == null)
        {
            error = "No focused composition.";
            return false;
        }

        if (_server != null || _serverTransition != null)
        {
            error = "A control-surface dashboard is already active.";
            return false;
        }

        if (port is < 1 or > 65535)
        {
            error = "Port must be between 1 and 65535.";
            return false;
        }

        if (!composition.Symbol.Children.TryGetValue(childId, out var child)
            || !child.Inputs.TryGetValue(inputId, out var input)
            || input.Value is not InputValue<float> floatValue)
        {
            error = "The requested child input is not a scalar float input in the focused composition.";
            return false;
        }

        var binding = new ControlSurfaceBinding
        {
            CompositionChildId = childId,
            InputId = inputId,
            Mode = ControlSurfaceBindingMode.Continuous,
            Minimum = MathF.Min(0, floatValue.Value),
            Maximum = MathF.Max(1, floatValue.Value),
        };
        var control = new ControlSurfaceControl
        {
            Label = input.Name,
            Type = ControlSurfaceControlType.Fader,
            X = 0,
            Y = 0,
            Width = 3,
            Height = 2,
            Binding = binding,
        };
        if (secondInputId.HasValue)
        {
            if (!child.Inputs.TryGetValue(secondInputId.Value, out var secondInput)
                || secondInput.Value is not InputValue<float> secondFloatValue)
            {
                error = "The requested second axis input is not a scalar float input in the focused composition.";
                return false;
            }

            control.Type = ControlSurfaceControlType.XYPad;
            control.Binding = null;
            control.XBinding = binding;
            control.YBinding = new ControlSurfaceBinding
            {
                CompositionChildId = childId,
                InputId = secondInputId.Value,
                Mode = ControlSurfaceBindingMode.Continuous,
                Minimum = MathF.Min(0, secondFloatValue.Value),
                Maximum = MathF.Max(1, secondFloatValue.Value),
            };
        }
        if (composite)
        {
            // Exercise the channel path: same bound input, addressed through a composite widget.
            control.Type = pads ? ControlSurfaceControlType.Pads : ControlSurfaceControlType.MultiSlider;
            if (pads)
                binding.Mode = ControlSurfaceBindingMode.Toggle;
            control.Channels =
            [
                new ControlSurfaceChannel
                {
                    Label = "Channel 1",
                    Binding = binding,
                },
            ];
            control.Binding = null;
            control.XBinding = null;
            control.YBinding = null;
        }

        // Additional integration-test widgets (comma-separated type names), each bound to the same
        // input, so the served dashboard can be verified with every renderer in its bound state.
        var controls = new List<ControlSurfaceControl> { control };
        if (!string.IsNullOrWhiteSpace(widgetTypes))
        {
            ControlSurfaceBinding TestBinding(ControlSurfaceBindingMode mode = ControlSurfaceBindingMode.Continuous) => new()
                                                    {
                                                        CompositionChildId = childId,
                                                        InputId = inputId,
                                                        Mode = mode,
                                                        Minimum = MathF.Min(0, floatValue.Value),
                                                        Maximum = MathF.Max(1, floatValue.Value),
                                                    };

            foreach (var name in widgetTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<ControlSurfaceControlType>(name, out var widgetType)
                    || controls.Any(existing => existing.Type == widgetType))
                    continue;

                var widget = new ControlSurfaceControl
                             {
                                 Label = widgetType.ToString(),
                                 Type = widgetType,
                                 X = controls.Count * 3,
                                 Y = 0,
                                 Width = 3,
                                 Height = 4,
                             };
                // Shape-aware construction, mirroring the widget catalog so every type arrives in
                // its valid bound state: display-only types stay unbound, axis types get X/Y
                // bindings, slot/list types get channels, selector types get options.
                var mode = ControlSurfaceWidgetInfo.TryGet(widgetType, out var widgetInfo) && widgetInfo.AllowedModes.Count > 0 ? widgetInfo.AllowedModes[0] : ControlSurfaceBindingMode.Continuous;
                var shape = widgetInfo?.Shape ?? ControlSurfaceComponentShape.Scalar;
                switch (shape)
                {
                    case ControlSurfaceComponentShape.None:
                    case ControlSurfaceComponentShape.Texture:
                        // Display-only: no bindings (the texture view binds manually in the editor).
                        break;

                    case ControlSurfaceComponentShape.Axes:
                        widget.XBinding = TestBinding(mode);
                        widget.YBinding = TestBinding(mode);
                        break;

                    case ControlSurfaceComponentShape.FixedSlots:
                    {
                        var slotLabels = widgetInfo!.SlotLabels
                                         ?? Enumerable.Range(1, Math.Max(1, widgetInfo.DefaultComponents))
                                                      .Select(index => $"Slot {index}")
                                                      .ToArray();
                        widget.Channels = slotLabels
                                          .Select(label => new ControlSurfaceChannel { Label = label, Binding = TestBinding(mode) })
                                          .ToList();
                        break;
                    }

                    case ControlSurfaceComponentShape.ChannelList:
                    {
                        if (widgetType == ControlSurfaceControlType.LedMatrix)
                        {
                            // The matrix is read-only by definition: its lamps mirror the bound values.
                            var readOnlyBinding = TestBinding(mode);
                            readOnlyBinding.Mode = ControlSurfaceBindingMode.ReadOnly;
                            widget.Channels = Enumerable.Range(1, 8)
                                                        .Select(index => new ControlSurfaceChannel { Label = $"Lamp {index}", Binding = readOnlyBinding })
                                                        .ToList();
                        }
                        else
                        {
                            var count = Math.Max(1, widgetInfo!.DefaultComponents);
                            widget.Channels = Enumerable.Range(1, count)
                                                        .Select(index => new ControlSurfaceChannel { Label = $"Channel {index}", Binding = TestBinding(mode) })
                                                        .ToList();
                        }

                        widget.Binding = null;
                        break;
                    }

                    default:
                        widget.Binding = TestBinding(mode);
                        if (widgetInfo?.UsesOptions == true)
                        {
                            widget.Options =
                            [
                                new ControlSurfaceSelectorOption { Label = "Low", Value = 0 },
                                new ControlSurfaceSelectorOption { Label = "High", Value = 1 },
                            ];
                        }

                        break;
                }

                controls.Add(widget);
            }
        }

        var page = new ControlSurfacePage { Name = "Test", Controls = controls };
        // 28+ widgets at 3 columns each overflow the default 12-column grid; pack them into rows.
        page.GridRows = ControlSurfaceGridPacking.Arrange(page.Controls, page.GridColumns, page.GridRows,
                                                          ControlSurfaceLayoutValidator.MaximumGridSize);
        var layout = new ControlSurfaceLayout
        {
            Name = "Integration Test Surface",
            Pages = [page],
        };

        if (!string.IsNullOrWhiteSpace(oscAddress))
        {
            if (oscPort is < 1 or > 65535)
            {
                error = "The OSC test port must be between 1 and 65535.";
                return false;
            }

            // Machine-local listen port, matching the editor's normal OSC configuration path.
            UserSettings.Config.ControlSurfaceOscInputPort = oscPort;
            layout.InputMappings.Add(new ControlSurfaceInputMapping
            {
                Name = "Integration OSC Route",
                Protocol = ControlSurfaceInputProtocol.Osc,
                OscAddress = oscAddress,
                InputMinimum = binding.Minimum,
                InputMaximum = binding.Maximum,
                TargetBinding = new ControlSurfaceBinding
                {
                    CompositionChildId = childId,
                    InputId = inputId,
                    Mode = ControlSurfaceBindingMode.Continuous,
                    Minimum = binding.Minimum,
                    Maximum = binding.Maximum,
                },
            });
        }

        if (midi)
        {
            // Exercise the MIDI path: a controller route drives the same bound input. Channel 0
            // matches any channel, matching how the router filters.
            layout.InputMappings.Add(new ControlSurfaceInputMapping
            {
                Name = "Integration MIDI Route",
                Protocol = ControlSurfaceInputProtocol.Midi,
                MidiMessageType = ControlSurfaceMidiMessageType.ControlChange,
                MidiNumber = IntegrationTestMidiController,
                MidiChannel = 0,
                InputMinimum = 0,
                InputMaximum = 127,
                TargetBinding = new ControlSurfaceBinding
                {
                    CompositionChildId = childId,
                    InputId = inputId,
                    Mode = ControlSurfaceBindingMode.Continuous,
                    Minimum = binding.Minimum,
                    Maximum = binding.Maximum,
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(oscFeedbackAddress))
        {
            if (oscFeedbackPort is < 1 or > 65535)
            {
                error = "The OSC feedback test port must be between 1 and 65535.";
                return false;
            }

            // Address is project data; the destination stays in the machine-local profile, matching
            // the normal editor path through ResolveOscOutputTarget.
            binding.OscOutputAddress = oscFeedbackAddress;
            UserSettings.Config.ControlSurfaceOscOutputHost = "127.0.0.1";
            UserSettings.Config.ControlSurfaceOscOutputPort = oscFeedbackPort;
        }

        GetOrCreateSettings(composition).ControlSurfaces.Add(layout);
        MarkCompositionModified(composition);
        _layout = layout;
        _selectedLayoutId = layout.Id;
        _selectedPageId = layout.Pages[0].Id;
        _port = port;
        // Probe hook: the integration-test dashboard is loopback-only by default; the probe can
        // opt into the LAN bind + token path to verify remote access end to end.
        _allowLanClients = Environment.GetEnvironmentVariable("TIXL_TEST_ALLOW_LAN") == "1";
        // Probe hook: opt into touch mode so the up-sized grips can be captured end to end.
        UserSettings.Config.ControlSurfaceTouchMode = Environment.GetEnvironmentVariable("TIXL_TEST_TOUCH_MODE") == "1";
        // Probe hook: pre-collapse header and timeline cards so the folded state can be captured.
        if (Environment.GetEnvironmentVariable("TIXL_TEST_COLLAPSE") == "1")
        {
            foreach (var collapsePage in layout.Pages)
            foreach (var collapseControl in collapsePage.Controls)
                if (collapseControl.Type is ControlSurfaceControlType.Header or ControlSurfaceControlType.Timeline)
                    collapseControl.Collapsed = true;
        }
        _integrationTestLayoutId = layout.Id;
        StartServer();

        if (_server == null)
        {
            composition.Symbol.CompositionSettings?.ControlSurfaces.Remove(layout);
            MarkCompositionModified(composition);
            _layout = null;
            _selectedLayoutId = Guid.Empty;
            _integrationTestLayoutId = Guid.Empty;
            error = _status;
            return false;
        }

        layoutId = layout.Id;
        controlId = control.Id;
        return true;
    }

    internal void StopIntegrationTestDashboard(Guid layoutId, bool keepLayout = false)
    {
        if (_integrationTestLayoutId != layoutId)
            return;

        if (_server != null)
            StopServer("Integration test dashboard stopped.");

        var composition = ProjectView.Focused?.CompositionInstance;
        if (!keepLayout && composition?.Symbol.Id == _targetCompositionId)
        {
            var layouts = composition.Symbol.CompositionSettings?.ControlSurfaces;
            var layout = layouts?.FirstOrDefault(candidate => candidate.Id == layoutId);
            if (layout != null)
            {
                layouts!.Remove(layout);
                MarkCompositionModified(composition);
            }
        }

        _pendingChanges.Clear();
        _controlsById.Clear();
        _inputMappingsById.Clear();
        _layout = null;
        _selectedLayoutId = Guid.Empty;
        _selectedPageId = Guid.Empty;
        _integrationTestLayoutId = Guid.Empty;
    }

    /// <summary>
    /// Last drawn window bounds in ImGui screen coordinates. The debug screenshot region
    /// "control-surface" crops to these so tooling can capture this window in isolation.
    /// </summary>
    internal static Vector2 LastWindowPosition;
    internal static Vector2 LastWindowSize;

    /// <summary>
    /// Scroll offset applied on the next frame so debug tooling can capture the lower sections of
    /// this long window. Negative means "leave the scroll position alone".
    /// </summary>
    internal static float PendingScrollY = -1;

    /// <summary>Probe-only: the last debug-server scroll, replayed into the edit sidebar so
    /// captures can reach the parameters pane below the fold.</summary>
    internal static float PendingSidebarScrollY = -1;

    /// <summary>
    /// Operate/Edit mode forced on the next frame by debug tooling. Null leaves the mode alone.
    /// </summary>
    internal static bool? PendingOperateMode;

    /// <summary>
    /// Opens the widget search popup on the next frame so debug tooling can capture it without
    /// synthesizing a Tab key press.
    /// </summary>
    internal static bool PendingSearchOpen;
    internal static bool PendingPaletteOpen;

    /// <summary>Focuses the widget library's search field on the next frame ("+ Add widget").</summary>
    private bool _focusLibrarySearch;

    /// <summary>Reflows the selected page's widgets on the next frame (debug/tooling hook for the Arrange action).</summary>
    internal static bool PendingArrangePage;

    /// <summary>
    /// Widget type name to add on the next frame so debug tooling can place widgets without
    /// synthesizing clicks in the palette popup.
    /// </summary>
    internal static string? PendingWidgetAdd;

    private void HandlePendingWidgetAdd(Instance composition, ControlSurfaceLayout layout, Instance? selectedNode)
    {
        if (PendingWidgetAdd is not { } widgetTypeName)
            return;

        PendingWidgetAdd = null;
        if (!Enum.TryParse<ControlSurfaceControlType>(widgetTypeName, out var widgetType))
        {
            _status = $"Unknown widget type '{widgetTypeName}'.";
            return;
        }

        try
        {
            var page = GetOrCreateSelectedPage(composition, layout);
            AddPaletteWidget(composition, layout, page, widgetType, null, GetSelectedFloatInputs(selectedNode));
            Log.Debug($"HandlePendingWidgetAdd: added {widgetType}, page now has {page.Controls.Count} control(s)");
        }
        catch (Exception exception)
        {
            Log.Debug($"HandlePendingWidgetAdd FAILED for {widgetType}: {exception.GetType().Name} {exception.Message}\n{exception.StackTrace}");
            _status = $"Adding {widgetType} failed: {exception.Message}";
        }
    }

    /// <summary>Debug hook: applies Locked/Visible flags to a control by index on the next drawn frame.</summary>
    internal static (int Index, bool Locked, bool Visible)? PendingWidgetState;

    private void HandlePendingWidgetState(Instance composition, ControlSurfaceLayout layout)
    {
        if (PendingWidgetState is not { } state)
            return;

        PendingWidgetState = null;
        var page = GetOrCreateSelectedPage(composition, layout);
        if (state.Index < 0 || state.Index >= page.Controls.Count)
        {
            _status = $"Widget state hook: index {state.Index} out of range ({page.Controls.Count} controls).";
            return;
        }

        var control = page.Controls[state.Index];
        control.Locked = state.Locked;
        control.Visible = state.Visible;
        MarkCompositionModified(composition);
        _status = $"Widget {control.Label}: locked={state.Locked}, visible={state.Visible}.";
    }

    /// <summary>Debug/tooling hook: reflows the selected page's widgets on the next drawn frame.</summary>
    private void HandlePendingArrange(Instance composition, ControlSurfaceLayout layout)
    {
        if (!PendingArrangePage)
            return;

        PendingArrangePage = false;
        var page = GetSelectedPage(layout) ?? layout.Pages.FirstOrDefault();
        if (page == null)
            return;

        ArrangePage(composition, layout, page);
    }

    protected override void DrawContent()
    {
        LastWindowPosition = ImGui.GetWindowPos();
        LastWindowSize = ImGui.GetWindowSize();
        if (ControlSurfaceNativeWindow.PendingToggleDetach && _valueEditControlId != Guid.Empty)
        {
            // The typed-value popup holds an active text input; it must be closed cleanly
            // before the detach transition, or the render loop stalls mid-toggle. Leave the
            // toggle pending; the popup closes itself this frame and the toggle runs next.
            _closeValueEditForDetach = true;
        }
        else
        {
            _closeValueEditForDetach = false;
        }

        if (!_closeValueEditForDetach)
            ControlSurfaceNativeWindow.HandlePendingToggle();
        ControlSurfaceNativeWindow.CaptureFrameInfo();
        if (PendingOperateMode is { } forcedMode)
        {
            _operateMode = forcedMode;
            PendingOperateMode = null;
        }

        // Tidy once on detach when the page carries overlapping widgets (undoable), so the
        // second screen never presents a broken grid. The chrome itself never changes.
        if (ControlSurfaceNativeWindow.IsDetached != _wasDetached)
        {
            _wasDetached = ControlSurfaceNativeWindow.IsDetached;
            if (_wasDetached)
                _autoTidyOnDetach = true;
        }

        var composition = ProjectView.Focused?.CompositionInstance;
        var selectedNode = GetSelectedNode();
        var layout = DrawLayoutPicker(composition);

        if (composition == null)
        {
            ImGui.TextDisabled("Focus a composition to create or edit its control surfaces.");
            return;
        }

        // Debug/tooling path: a queued widget add with no layout yet creates one automatically,
        // matching the "Create control surface" button above, so remote setups don't need a
        // synthetic click before their first widget.
        if (layout == null && PendingWidgetAdd != null)
        {
            var settings = GetOrCreateSettings(composition);
            layout = CreateLayout("Control Surface");
            settings.ControlSurfaces.Add(layout);
            _selectedLayoutId = layout.Id;
            _selectedPageId = layout.Pages[0].Id;
            MarkCompositionModified(composition);
            _status = "Created a control surface for the pending widget.";
        }

        // A page dragged into overlapping widgets reads as broken on the second screen; tidy it
        // once on detach (undoable) so the dashboard always presents a clean grid.
        if (_autoTidyOnDetach && layout != null)
        {
            _autoTidyOnDetach = false;
            var tidyPage = GetSelectedPage(layout) ?? layout.Pages.FirstOrDefault();
            if (tidyPage != null && ControlSurfaceGridPacking.HasOverlaps(tidyPage.Controls, includeFreePlaced: true))
                ArrangePage(composition, layout, tidyPage);
        }

        ConsumeRecentlyAddedIds();

        if (layout != null)
        {
            HandlePendingWidgetAdd(composition, layout, selectedNode);
            HandlePendingWidgetState(composition, layout);
            HandlePendingArrange(composition, layout);
            ConsumePendingMidiLearn(composition, layout);
            DrawHeaderBar(composition, layout);

            // Reserve the status + monitor block's height (measured last frame) so the surface
            // area shrinks instead of overflowing the window - an overflowing window shows a
            // second scrollbar next to the surface's own, which reads as a doubled scrollbar.
            var scale = T3Ui.UiScaleFactor;
            var surfaceAvail = ImGui.GetContentRegionAvail();
            var surfaceHeight = MathF.Max(120 * scale, surfaceAvail.Y - _bottomBlockHeight);

            // Probe hook: force the sidebar open so captures don't need a synthetic click.
            if (Environment.GetEnvironmentVariable("TIXL_TEST_OPERATE_SIDEBAR") == "1")
                _operateMode = false;

            // Probe hook: select the first widget so captures can show its settings pane.
            if (Environment.GetEnvironmentVariable("TIXL_TEST_SELECT_WIDGET") == "1")
            {
                var probePage = GetSelectedPage(layout) ?? layout.Pages.FirstOrDefault();
                // Prefer the XY pad: its per-axis pane is the interesting capture target.
                var probeControl = probePage?.Controls.FirstOrDefault(control => control.Type == ControlSurfaceControlType.XYPad)
                                   ?? probePage?.Controls.FirstOrDefault();
                if (probeControl != null)
                    _selectedControlId = probeControl.Id;
            }

            // One window: the live surface is the only canvas. Editing happens on it while
            // the sidebar is open (overlay select/drag/menus); closing the sidebar operates.
            // MIDI learn keeps the selection overlay live so widgets stay clickable.
            _operateLayoutEdit = !_operateMode || _midiLearnActive;

            var sidebarWidth = _operateMode ? 0 : Math.Clamp(surfaceAvail.X * 0.36f, 300 * scale, 480 * scale);
            var canvasWidth = MathF.Max(300 * scale,
                                        surfaceAvail.X - sidebarWidth - ImGui.GetStyle().ItemSpacing.X * 2);
            if (ImGui.BeginChild("##operateCanvas", new Vector2(canvasWidth, surfaceHeight), ImGuiChildFlags.None))
            {
                ControlSurfaceNativeWindow.RegisterCurrentList();
                DrawOperateSurface(composition, layout);
            }

            ImGui.EndChild();

            if (!_operateMode)
            {
                ImGui.SameLine();

                // Sidebar column: page switcher + the full parameters pane. The surface stays
                // live beside it; widgets pause for input while the edit overlay is active.
                var operatePage = GetSelectedPage(layout) ?? layout.Pages.FirstOrDefault();
                if (ImGui.BeginChild("##operateSidebar", new Vector2(sidebarWidth, surfaceHeight), ImGuiChildFlags.None))
                {
                    ControlSurfaceNativeWindow.RegisterCurrentList();
                    // Child windows keep a stale horizontal scroll from earlier overflowing content.
                    ImGui.SetScrollX(0);
                    if (PendingSidebarScrollY >= 0)
                    {
                        ImGui.SetScrollY(PendingSidebarScrollY);
                        PendingSidebarScrollY = -1;
                    }
                    if (operatePage == null)
                    {
                        ImGui.TextDisabled("No page yet - add one with \"+\".");
                    }
                    else
                    {
                        var previousIndent = FormInputs.GetIndent();
                        FormInputs.SetIndent(90);
                        DrawPageSwitcher(composition, layout, operatePage);
                        ImGui.Spacing();
                        DrawParametersPane(composition, layout, operatePage, selectedNode, GetSelectedFloatInputs(selectedNode));
                        FormInputs.SetIndent(previousIndent);
                    }
                }

                ImGui.EndChild();
            }
        }

        var bottomStart = ImGui.GetCursorPosY();
        if (!string.IsNullOrEmpty(_status))
            ImGui.TextWrapped(_status);

        DrawMessageMonitor();
        _bottomBlockHeight = ImGui.GetCursorPosY() - bottomStart + ImGui.GetStyle().ItemSpacing.Y;
    }

    private float _bottomBlockHeight; // status + message-monitor height, measured each frame

    private bool _wasDetached; // tracks the detach transition for the one-shot tidy
    private bool _autoTidyOnDetach;

    // Widget-added feedback: add paths append ids, DrawContent converts them into a short pulse.
    internal static readonly List<Guid> RecentlyAddedControlIds = [];
    private readonly Dictionary<Guid, DateTime> _highlightUntil = new();
    private readonly Dictionary<string, float> _lastFeedbackValues = []; // set on detach, consumed once the layout is resolved

    private readonly Dictionary<Guid, DateTime> _lastTextureFeed = []; // per video-texture control, throttles the ~20 fps readback

    private int _monitorFilter; // 0 = all, 1 = OSC, 2 = MIDI

    /// <summary>TouchOSC-style bottom log of recent OSC / MIDI messages (see ControlSurfaceMessageLog).</summary>
    private void DrawMessageMonitor()
    {
        var count = ControlSurfaceMessageLog.Count;
        if (!DrawFoldout($"Message monitor ({count})"))
            return;

        var scale = T3Ui.UiScaleFactor;

        // Filter row: [All | OSC | MIDI] ... Clear
        if (ImGui.SmallButton("All##monitorAll"))
            _monitorFilter = 0;
        ImGui.SameLine();
        if (ImGui.SmallButton("OSC##monitorOsc"))
            _monitorFilter = 1;
        ImGui.SameLine();
        if (ImGui.SmallButton("MIDI##monitorMidi"))
            _monitorFilter = 2;
        ImGui.SameLine();
        if (ImGui.SmallButton("Clear##monitorClear"))
            ControlSurfaceMessageLog.Clear();
        ImGui.SameLine();
        ImGui.TextDisabled(_monitorFilter switch
                               {
                                   1 => "showing OSC",
                                   2 => "showing MIDI",
                                   _ => "showing all",
                               });

        const int maxLines = 40;
        var entries = ControlSurfaceMessageLog.Snapshot(maxLines);
        var shown = 0;
        for (var index = entries.Length - 1; index >= 0 && shown < maxLines; index--)
        {
            var entry = entries[index];
            if (_monitorFilter == 1 && entry.Protocol != ControlSurfaceMonitorProtocol.Osc
                || _monitorFilter == 2 && entry.Protocol != ControlSurfaceMonitorProtocol.Midi)
                continue;

            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.75f);
            ImGui.TextUnformatted($"{entry.Timestamp:HH:mm:ss.fff}  {entry.Summary}");
            ImGui.PopStyleVar();
            shown++;
        }

        if (shown == 0)
            ImGui.TextDisabled("No matching messages yet - send OSC to the input port or touch a MIDI controller.");

        ImGui.Spacing();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2 * scale);
    }

    /// <summary>
    /// Single-row toolbar: the surface picker left, connection dots in the middle and the
    /// stage actions (detach, web dashboard) plus the sidebar toggle right. A faint rule
    /// frames the row in both modes.
    /// </summary>
    private void DrawHeaderBar(Instance composition, ControlSurfaceLayout layout)
    {
        var scale = T3Ui.UiScaleFactor;

        // Session zone (left): which surface is being driven.
        ImGui.SetNextItemWidth(Math.Min(240 * scale, ImGui.GetContentRegionAvail().X * 0.35f));
        if (ImGui.BeginCombo("##surface", layout.Name))
        {
            // The dropdown is its own ImGui window; register it or it never shows when detached.
            ControlSurfaceNativeWindow.RegisterCurrentList();
            var layouts = composition.Symbol.CompositionSettings?.ControlSurfaces;
            if (layouts != null)
            {
                foreach (var candidate in layouts)
                {
                    if (ImGui.Selectable($"{candidate.Name}##{candidate.Id:N}", candidate.Id == _selectedLayoutId))
                        SelectSurface(candidate);
                }
            }

            ImGui.EndCombo();
        }

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Surface");

        // Mode zone (right): stage actions as real buttons (detach + web dashboard), then the
        // overflow menu for the rarer settings, then the sidebar toggle rightmost so it stays
        // pinned at the window's top-right corner in both modes. The cluster is measured
        // before the dots so a narrow window can drop the dots instead of wrapping the
        // cluster below the toolbar.
        var iconWidth = 22 * scale;
        var overflowWidth = ImGui.CalcTextSize("...").X + ImGui.GetStyle().FramePadding.X * 2;
        var detachLabel = ControlSurfaceNativeWindow.IsDetached ? "Attach##csDetach" : "Detach##csDetach";
        var dashLabel = DashboardIsRunning ? "Stop##csDash" : "Start##csDash";
        var midiWidth = ImGui.CalcTextSize("MIDI").X + ImGui.GetStyle().FramePadding.X * 2;
        var style = ImGui.GetStyle();
        var clusterWidth = ImGui.CalcTextSize(detachLabel.Split("#")[0]).X + style.FramePadding.X * 2
                           + ImGui.CalcTextSize(dashLabel.Split("#")[0]).X + style.FramePadding.X * 2
                           + midiWidth + overflowWidth + iconWidth + style.ItemSpacing.X * 4;
        // Right-align target in WINDOW-LOCAL coordinates (SetCursorPosX is local; mixing in
        // GetWindowPos().X shifts the cluster by the window's screen position and clips it).
        var clusterX = ImGui.GetWindowSize().X - 12 * scale - clusterWidth;

        // Connection zone (middle): compact status dots for live/LAN/touch. Only draw them when
        // the mode cluster still right-aligns cleanly past them - otherwise the cluster would
        // overflow the window edge and clip its last buttons.
        var dotsWidth = 3 * 18 * scale + 3 * ImGui.GetStyle().ItemSpacing.X + 8 * scale;
        var lineEnd = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
        var roomForDots = clusterX > lineEnd + dotsWidth;
        if (roomForDots)
        {
            ImGui.SameLine();
            DrawConnectionDots();
            lineEnd = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
        }

        if (clusterX > lineEnd)
            ImGui.SetCursorPosX(clusterX);
        else
            ImGui.SameLine();

        // Detach/attach is a primary stage action: a real button, tinted while detached.
        // Capture the state BEFORE the click: toggling re-attaches inside the handler, and
        // re-reading IsDetached afterwards would skip the pop and leak the style colors.
        var wasDetached = ControlSurfaceNativeWindow.IsDetached;
        if (wasDetached)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, Faded4(new Vector4(0f, 0.62f, 0.72f, 1f), 0.30f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Faded4(new Vector4(0f, 0.62f, 0.72f, 1f), 0.45f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, Faded4(new Vector4(0f, 0.62f, 0.72f, 1f), 0.60f));
        }

        if (ImGui.SmallButton(detachLabel))
        {
            if (!ControlSurfaceNativeWindow.TryToggleDetach(out var detachError))
                _status = detachError;
        }

        if (wasDetached)
            ImGui.PopStyleColor(3);

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip(ControlSurfaceNativeWindow.IsDetached
                                                          ? "Fold the surface back into the editor."
                                                          : "Open the surface in its own window.");

        ImGui.SameLine();

        // The web dashboard is the other primary action: start/stop as a button, the menu
        // keeps only the rarer settings.
        if (DashboardIsRunning)
        {
            if (ImGui.SmallButton(dashLabel))
                StopDashboard();

            if (ImGui.IsItemHovered())
                ControlSurfaceNativeWindow.SurfaceTooltip($"Dashboard live on port {_port} - click to stop.");
        }
        else
        {
            var blocker = DashboardStartBlocker;
            ImGui.BeginDisabled(blocker != null);
            if (ImGui.SmallButton(dashLabel))
                StartDashboard();

            ImGui.EndDisabled();
            if (ImGui.IsItemHovered())
                ControlSurfaceNativeWindow.SurfaceTooltip(blocker ?? "Serve the browser dashboard.");
        }

        ImGui.SameLine();

        // MIDI learn: press, select a widget on the surface, then move a MIDI knob or button.
        // The consumer only decodes events on the MIDI thread; the layout mutation happens
        // on the next frame in ConsumePendingMidiLearn.
        if (_midiLearnActive)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, Faded4(new Vector4(0f, 0.62f, 0.72f, 1f), 0.30f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Faded4(new Vector4(0f, 0.62f, 0.72f, 1f), 0.45f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, Faded4(new Vector4(0f, 0.62f, 0.72f, 1f), 0.60f));
        }

        if (ImGui.SmallButton("MIDI##csMidiLearn"))
        {
            if (_midiLearnActive)
            {
                StopMidiLearn();
                _status = "MIDI learn off.";
            }
            else
            {
                _midiLearnConsumer ??= new MidiLearnConsumer();
                MidiConnectionManager.RegisterConsumer(_midiLearnConsumer);
                _midiLearnActive = true;
                _status = "MIDI learn on: select a widget, then move a MIDI knob or button.";
            }
        }

        if (_midiLearnActive)
            ImGui.PopStyleColor(3);

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Bind a widget by MIDI: press, click a widget on the surface, then move a MIDI knob or button.");

        ImGui.SameLine();
        DrawHeaderOverflowMenu();
        ImGui.SameLine();
        DrawSidebarToggleButton();

        // A faint rule under the toolbar in BOTH modes frames the bar and keeps the canvas
        // top identical whether the sidebar is open or not.
        DrawHeaderRule();
    }

    /// <summary>Connection zone: compact status dots for the live dashboard, LAN access and touch mode.</summary>
    private void DrawConnectionDots()
    {
        var live = new Vector4(0f, 0.62f, 0.72f, 1f);
        var idle = new Vector4(1f, 1f, 1f, 0.18f);
        DrawConnectionDot(DashboardIsRunning ? live : idle,
                          DashboardIsRunning ? $"Web dashboard live on port {_port}" : "Web dashboard off");
        ImGui.SameLine();
        DrawConnectionDot(_allowLanClients ? live : idle,
                          _allowLanClients ? "LAN access on" : "LAN access off (loopback only)");
        ImGui.SameLine();
        DrawConnectionDot(UserSettings.Config.ControlSurfaceTouchMode ? live : idle,
                          UserSettings.Config.ControlSurfaceTouchMode ? "Touch mode on: bigger hit targets" : "Touch mode off");
    }

    private static void DrawConnectionDot(Vector4 color, string tooltip)
    {
        var scale = T3Ui.UiScaleFactor;
        var center = ImGui.GetCursorScreenPos() + new Vector2(6 * scale, ImGui.GetTextLineHeight() * 0.5f);
        ImGui.GetWindowDrawList().AddCircleFilled(center, 4 * scale, ImGui.ColorConvertFloat4ToU32(color));
        ImGui.Dummy(new Vector2(12 * scale + 6 * scale, ImGui.GetTextLineHeight()));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNone))
            ControlSurfaceNativeWindow.SurfaceTooltip(tooltip);
    }

    /// <summary>The "..." overflow: detach, dashboard start/stop, LAN, touch and settings.</summary>
    /// <summary>Toggles the layout-edit submode: cards on the live surface can be moved or removed in place.</summary>
    private void DrawOperateLayoutEditToggle()
    {
        var style = ImGui.GetStyle();
        var width = ImGui.CalcTextSize(_operateLayoutEdit ? "Done" : "Layout").X + style.FramePadding.X * 2;
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0.62f, 0.72f, _operateLayoutEdit ? 0.85f : 0.28f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0f, 0.62f, 0.72f, 0.95f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0f, 0.62f, 0.72f, 1f));
        if (ImGui.Button(_operateLayoutEdit ? "Done##csLayoutEdit" : "Layout##csLayoutEdit", new Vector2(width, 0)))
        {
            _operateLayoutEdit = !_operateLayoutEdit;
            if (!_operateLayoutEdit)
                _selectedControlId = Guid.Empty;
        }

        ImGui.PopStyleColor(3);
        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Move or remove widgets right on the live surface.");
    }

    /// <summary>
    /// Sidebar toggle as an icon button: a panel glyph with the library side filled, like common
    /// editor chrome. It tints dim cyan while the sidebar is open. Lives in the header's right
    /// cluster so it stays pinned at the window's top-right corner in both modes.
    /// </summary>
    private void DrawSidebarToggleButton()
    {
        var scale = T3Ui.UiScaleFactor;
        var iconSize = new Vector2(22f, 20f) * scale;
        var sidebarClicked = ImGui.InvisibleButton("##csSidebarToggle", iconSize);
        var iconList = ImGui.GetWindowDrawList();
        var iMin = ImGui.GetItemRectMin();
        var iMax = ImGui.GetItemRectMax();
        if (ImGui.IsItemHovered())
            iconList.AddRectFilled(iMin, iMax, Faded(UiColors.WidgetHighlight, 0.08f), 4 * scale);
        var glyphColor = _operateMode
                             ? Faded(UiColors.WidgetHighlight, ImGui.IsItemHovered() ? 0.85f : 0.55f)
                             : CanvasColor(0f, 0.62f, 0.72f, 0.9f);
        var glyphPad = 4.5f * scale;
        var gMin = iMin + new Vector2(glyphPad, glyphPad);
        var gMax = iMax - new Vector2(glyphPad, glyphPad);
        iconList.AddRect(gMin, gMax, glyphColor, 2.5f * scale);
        var splitX = gMin.X + (gMax.X - gMin.X) * 0.42f;
        iconList.AddRectFilled(gMin, new Vector2(splitX, gMax.Y), glyphColor, 1.5f * scale);

        if (sidebarClicked)
        {
            _operateMode = !_operateMode;
            _operateLayoutEdit = !_operateMode;
            if (_operateMode)
                _selectedControlId = Guid.Empty; // leaving edit: drop the selection outline
        }

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip(_operateMode
                                 ? "Open the widget library and settings (edit mode)."
                                 : "Close the sidebar and operate the surface.");
    }

    private void DrawHeaderOverflowMenu()
    {
        if (ImGui.SmallButton("...##csOverflow"))
            ImGui.OpenPopup("##csOverflowMenu");

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("LAN, touch and dashboard settings.");

        if (!ImGui.BeginPopup("##csOverflowMenu"))
            return;

        // The renderer only copies draw lists registered with the native-detach subtree; a
        // popup is its own ImGui window, so register it or it never shows when detached.
        ControlSurfaceNativeWindow.RegisterCurrentList();

        if (DashboardIsRunning)
        {
            ImGui.MenuItem($"Live on port {_port}", null, false, false);
            if (ImGui.IsItemHovered())
            {
                if (_allowLanClients)
                {
                    var urls = string.Join("\n", GetLocalIpv4Addresses().Select(address => $"http://{address}:{_port}/"));
                    var tokenLine = string.IsNullOrEmpty(_accessToken)
                                        ? "No access token is required."
                                        : $"Access token (entered once per browser):\n{_accessToken}";
                    ControlSurfaceNativeWindow.SurfaceTooltip($"Phones and tablets on this network can open:\n{urls}\n\n{tokenLine}");
                }
                else
                {
                    ControlSurfaceNativeWindow.SurfaceTooltip($"Loopback only: http://127.0.0.1:{_port}/\n\nEnable LAN to open this dashboard from other devices.");
                }
            }

            if (ImGui.MenuItem("Stop web dashboard"))
                StopDashboard();
        }
        if (ImGui.MenuItem(_allowLanClients ? "LAN access: on" : "LAN access: off"))
        {
            DashboardAllowLanClients = !_allowLanClients;
            UserSettings.Config.ControlSurfaceAllowLanClients = !_allowLanClients;
            if (DashboardIsRunning)
            {
                // Restart with the new bind address and a fresh token; the port is released
                // asynchronously, so the restart happens once the stop transition completes.
                _pendingLanRestart = true;
                StopDashboard();
                _status = _allowLanClients ? "Restarting the dashboard for LAN access..." : "Restarting the dashboard (loopback only)...";
            }
            else
            {
                _status = _allowLanClients
                              ? "LAN access on: the next dashboard start binds all interfaces with a generated token."
                              : "LAN access off: dashboards bind loopback only.";
            }
        }

        if (ImGui.MenuItem(UserSettings.Config.ControlSurfaceTouchMode ? "Touch mode: on" : "Touch mode: off"))
        {
            UserSettings.Config.ControlSurfaceTouchMode = !UserSettings.Config.ControlSurfaceTouchMode;
            UserSettings.Save();
            _status = UserSettings.Config.ControlSurfaceTouchMode
                          ? "Touch mode on: bigger grips and handles for touch screens."
                          : "Touch mode off.";
        }

        ImGui.Separator();
        if (ImGui.MenuItem("Dashboard settings..."))
            WindowManager.SettingsWindow.ShowDashboardCategory();

        ImGui.EndPopup();
    }

    /// <summary>A faint horizontal rule across the window, with breathing room around it.</summary>
    private void DrawHeaderRule()
    {
        ImGui.Spacing();
        var min = ImGui.GetCursorScreenPos();
        var right = ImGui.GetWindowPos().X + ImGui.GetWindowSize().X - 10 * T3Ui.UiScaleFactor;
        ImGui.GetWindowDrawList().AddLine(new Vector2(min.X + 8, min.Y), new Vector2(right, min.Y),
                                          CanvasColor(1, 1, 1, 0.07f), 1);
        ImGui.Spacing();
    }

    private void SelectSurface(ControlSurfaceLayout layout)
    {
        _selectedLayoutId = layout.Id;
        _selectedPageId = layout.Pages.FirstOrDefault()?.Id ?? Guid.Empty;
        _selectedControlId = Guid.Empty;
        _layout = layout;
        if (!ReferenceEquals(_cacheLayout, _layout))
            RefreshLookupCaches();
    }

    private static bool DrawModeTab(string label, string tooltip, bool selected, Vector2 size)
    {
        // Active tabs pick up the dashboard's single dim accent; idle ones stay quiet so the
        // group reads as a single segmented control.
        if (selected)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0.62f, 0.72f, 0.8f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0f, 0.62f, 0.72f, 0.95f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0f, 0.62f, 0.72f, 1f));
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0, 0, 0, 0.3f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1, 1, 1, 0.06f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1, 1, 1, 0.1f));
        }

        var clicked = ImGui.Button(label, size);
        ImGui.PopStyleColor(3);

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip(tooltip);
        return clicked;
    }

    private static Instance? GetSelectedNode()
    {
        return ProjectView.Focused?.NodeSelection.GetSelectedInstanceWithoutComposition();
    }

    /// <summary>
    /// Resolves the active layout for the focused composition and offers to create the first one.
    /// Surface selection and renaming live in the compact header bar.
    /// </summary>
    private ControlSurfaceLayout? DrawLayoutPicker(Instance? composition)
    {
        if (composition is null)
        {
            _layout = null;
            return null;
        }

        var layouts = composition.Symbol.CompositionSettings?.ControlSurfaces;
        if (layouts == null || layouts.Count == 0)
        {
            _layout = null;
            ImGui.TextWrapped("Control surfaces are stored with this composition and travel with its .t3 file.");
            if (ImGui.Button("Create control surface"))
            {
                var settings = GetOrCreateSettings(composition);
                var layout = CreateLayout("Control Surface");
                settings.ControlSurfaces.Add(layout);
                _selectedLayoutId = layout.Id;
                _selectedPageId = layout.Pages[0].Id;
                MarkCompositionModified(composition);
            }

            return null;
        }

        if (!layouts.Any(layout => layout.Id == _selectedLayoutId))
            _selectedLayoutId = layouts[0].Id;

        var selectedLayout = layouts.FirstOrDefault(layout => layout.Id == _selectedLayoutId) ?? layouts[0];
        _layout = selectedLayout;
        if (!ReferenceEquals(_cacheLayout, _layout))
            RefreshLookupCaches();

        return selectedLayout;
    }

    private void DrawLayoutEditor(Instance composition, ControlSurfaceLayout layout, Instance? selectedNode)
    {
        var selectedInputs = GetSelectedFloatInputs(selectedNode);

        var page = GetOrCreateSelectedPage(composition, layout);
        var scale = T3Ui.UiScaleFactor;
        var available = ImGui.GetContentRegionAvail();
        var sidebarWidth = Math.Clamp(available.X * 0.36f, 300 * scale, 480 * scale);
        var toggleWidth = 24 * scale;
        var dashboardWidth = Math.Max(300 * scale,
                                      available.X - sidebarWidth - toggleWidth - ImGui.GetStyle().ItemSpacing.X * 2);
        var paneHeight = Math.Max(200 * scale, available.Y - ImGui.GetTextLineHeightWithSpacing() * 2.5f);

        // Child panes (not a table) so FormInputs' window-relative cursor helpers stay correct
        // inside each pane's own coordinate space. The dashboard preview is the main area; the
        // widget browser and all settings live in the sidebar. Editing IS the sidebar being
        // open; closing it returns to the live operate surface.
        if (ImGui.BeginChild("##dashboardPane", new Vector2(dashboardWidth, paneHeight), ImGuiChildFlags.None))
        {
            ControlSurfaceNativeWindow.RegisterCurrentList();
            // Child windows keep a stale horizontal scroll from earlier overflowing content;
            // this pane's layout always fits its width.
            ImGui.SetScrollX(0);
            DrawDashboardPane(composition, layout, page, selectedInputs);
        }

        ImGui.EndChild();

        ImGui.SameLine();

        // Slim toggle strip between the panes: closing it returns to the operate surface.
        if (ImGui.SmallButton("»##csSidebar"))
        {
            _operateMode = true;
            _operateLayoutEdit = false;
        }

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Close the sidebar and operate the surface.");

        ImGui.SameLine();

        // Sidebar column: the full parameters pane (add row, library, page, inspector).
        if (ImGui.BeginChild("##parametersPane", new Vector2(sidebarWidth, paneHeight), ImGuiChildFlags.None))
        {
            ControlSurfaceNativeWindow.RegisterCurrentList();
            // Child windows keep a stale horizontal scroll from earlier overflowing content.
            ImGui.SetScrollX(0);
            var previousIndent = FormInputs.GetIndent();
            FormInputs.SetIndent(90);
            DrawParametersPane(composition, layout, page, selectedNode, selectedInputs);
            FormInputs.SetIndent(previousIndent);
        }

        ImGui.EndChild();

        var issues = ControlSurfaceLayoutValidator.Validate(layout);
        if (issues.Count > 0)
        {
            ImGui.TextColored(new Vector4(1, 0.45f, 0.4f, 1),
                              $"Layout has {issues.Count} validation issue(s): {issues[0].Message}");
        }
    }

    private ControlSurfacePage GetOrCreateSelectedPage(Instance composition, ControlSurfaceLayout layout)
    {
        if (layout.Pages.Count == 0)
        {
            ExecuteLayoutChange(composition, layout, () => layout.Pages.Add(new ControlSurfacePage()));
            _selectedPageId = layout.Pages[0].Id;
            MarkCompositionModified(composition);
        }

        if (!layout.Pages.Any(candidate => candidate.Id == _selectedPageId))
            _selectedPageId = layout.Pages[0].Id;

        return layout.Pages.First(candidate => candidate.Id == _selectedPageId);
    }

    /// <summary>
    /// The main Edit-mode area: page tabs on top, then the full dashboard preview canvas.
    /// </summary>
    private void DrawDashboardPane(Instance composition,
                                   ControlSurfaceLayout layout,
                                   ControlSurfacePage page,
                                   IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        foreach (var candidate in layout.Pages)
        {
            var isSelected = candidate.Id == _selectedPageId;
            if (isSelected)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0.62f, 0.72f, 0.55f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0f, 0.62f, 0.72f, 0.7f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0f, 0.62f, 0.72f, 0.85f));
            }

            if (ImGui.Button(candidate.Name))
            {
                _selectedPageId = candidate.Id;
                _selectedControlId = Guid.Empty;
            }

            if (isSelected)
                ImGui.PopStyleColor(3);

            ImGui.SameLine();
        }

        if (ImGui.SmallButton("+##addPage"))
        {
            var newPage = new ControlSurfacePage { Name = $"Page {layout.Pages.Count + 1}" };
            ExecuteLayoutChange(composition, layout, () => layout.Pages.Add(newPage));
            _selectedPageId = newPage.Id;
            _selectedControlId = Guid.Empty;
            MarkCompositionModified(composition);
        }

        ImGui.SameLine();
        ImGui.TextDisabled($"{page.Controls.Count} widgets");

        var selectedControl = page.Controls.FirstOrDefault(control => control.Id == _selectedControlId);
        DrawPlacementCanvas(composition, layout, page, selectedControl, selectedInputs);
    }

    /// <summary>
    /// Compact page switcher at the top of the sidebar: one tab per page plus "+ New".
    /// Replaces the page row that lived on the old edit canvas pane.
    /// </summary>
    private void DrawPageSwitcher(Instance composition, ControlSurfaceLayout layout, ControlSurfacePage page)
    {
        foreach (var candidate in layout.Pages)
        {
            var isSelected = candidate.Id == _selectedPageId;
            if (isSelected)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0.62f, 0.72f, 0.55f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0f, 0.62f, 0.72f, 0.7f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0f, 0.62f, 0.72f, 0.85f));
            }

            if (ImGui.Button(candidate.Name))
            {
                _selectedPageId = candidate.Id;
                _selectedControlId = Guid.Empty;
            }

            if (isSelected)
                ImGui.PopStyleColor(3);

            ImGui.SameLine();
        }

        if (ImGui.SmallButton("+##addPage"))
        {
            var newPage = new ControlSurfacePage { Name = $"Page {layout.Pages.Count + 1}" };
            ExecuteLayoutChange(composition, layout, () => layout.Pages.Add(newPage));
            _selectedPageId = newPage.Id;
            _selectedControlId = Guid.Empty;
            MarkCompositionModified(composition);
        }

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Add a page.");

        ImGui.SameLine();
        ImGui.TextDisabled($"{page.Controls.Count} widgets");
    }

    /// <summary>
    /// The parameters pane: the widget-add toolbar, page settings, navigator and the
    /// selected widget's settings. The widget library stays visible in the pane; Tab opens search.
    /// </summary>
    private void DrawParametersPane(Instance composition,
                                    ControlSurfaceLayout layout,
                                    ControlSurfacePage page,
                                    Instance? selectedNode,
                                    IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        // The add-actions as an evenly sized row of tab-style buttons instead of a
        // cramped single row of text-sized buttons.
        var gridScale = T3Ui.UiScaleFactor;
        var gridSpacing = new Vector2(5 * gridScale, 6 * gridScale);
        var gridButtonWidth = MathF.Max(60 * gridScale, (ImGui.GetContentRegionAvail().X - gridSpacing.X) * 0.5f);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, gridSpacing);
        if (DrawModeTab("+ Add widget", "Jump to the widget library's search (Tab opens a search popup anywhere).", false, new Vector2(gridButtonWidth, 0)))
            _focusLibrarySearch = true;

        if (PendingPaletteOpen)
        {
            PendingPaletteOpen = false;
            _focusLibrarySearch = true;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(selectedInputs.Count == 0);
        var addBoundClicked = DrawModeTab("Bound control", "Add one control for each currently selected input.", false, new Vector2(gridButtonWidth, 0));
        ImGui.EndDisabled();
        if (addBoundClicked)
            AddBoundControl(composition, layout, selectedInputs);

        ImGui.SameLine();
        if (DrawModeTab("Faders from node",
                        selectedNode is { } faderNode
                            ? $"Add a fader for every float input of '{faderNode.SymbolChild.ReadableName}'."
                            : "Select a node in the graph first.",
                        false, new Vector2(gridButtonWidth, 0)))
            AddSelectedNodeInputs(composition, layout, selectedNode, selectedInputs);

        ImGui.SameLine();
        if (DrawModeTab(_learnArmed ? "Learning... (click to cancel)" : "Map a parameter",
                        "Arm learn mode, then change any parameter in the graph to bind it.",
                        _learnArmed, new Vector2(gridButtonWidth, 0)))
        {
            _learnArmed = !_learnArmed;
            _learnTarget = null;
            _status = _learnArmed ? "Learning: change any parameter in the graph to map it." : string.Empty;
        }

        ImGui.PopStyleVar();

        // The widget library always visible while the sidebar (edit mode) is open: the tile
        // grid is the sidebar's main content, the canvas stays visible beside it.
        DrawWidgetLibrarySection(composition, layout, page, selectedInputs);

        if (HandleWidgetSearchKey(composition, layout, page, selectedInputs))
            DrawWidgetSearchPopup(composition, layout, page, selectedInputs);

        // Surface management lives in the sidebar so the canvas top stays put when the
        // sidebar opens (the old header management row pushed the whole surface down).
        DrawSettingsSection("Surface");

        var layoutName = layout.Name;
        if (FormInputs.AddStringInput("Surface name", ref layoutName) && layout.Name != layoutName)
        {
            layout.Name = layoutName;
            MarkCompositionModified(composition);
        }

        if (ImGui.SmallButton("+ New##surface"))
        {
            var layouts = GetOrCreateSettings(composition).ControlSurfaces;
            var created = CreateLayout($"Control Surface {layouts.Count + 1}");
            layouts.Add(created);
            _selectedLayoutId = created.Id;
            _selectedPageId = created.Pages[0].Id;
            _layout = created;
            MarkCompositionModified(composition);
        }

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Create another control surface.");

        ImGui.SameLine();
        if (ImGui.SmallButton("Delete##surface"))
        {
            var layouts = composition.Symbol.CompositionSettings?.ControlSurfaces;
            if (layouts != null)
            {
                layouts.Remove(layout);
                _selectedLayoutId = Guid.Empty;
                _selectedPageId = Guid.Empty;
                _layout = null;
                MarkCompositionModified(composition);
            }

            return;
        }

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Delete this control surface.");

        DrawSettingsSection("Page");

        var pageName = page.Name;
        if (FormInputs.AddStringInput("Page name", ref pageName) && page.Name != pageName)
        {
            page.Name = pageName;
            MarkCompositionModified(composition);
        }

        var columns = page.GridColumns;
        if (FormInputs.AddInt("Grid columns", ref columns, 1, ControlSurfaceLayoutValidator.MaximumGridSize)
            && page.GridColumns != columns)
        {
            page.GridColumns = columns;
            MarkCompositionModified(composition);
        }

        var rows = page.GridRows;
        if (FormInputs.AddInt("Grid rows", ref rows, 1, ControlSurfaceLayoutValidator.MaximumGridSize)
            && page.GridRows != rows)
        {
            page.GridRows = rows;
            MarkCompositionModified(composition);
        }

        var cellSize = Math.Clamp(page.CellSize, 0.4f, 4f);
        if (FormInputs.AddFloat("Cell size", ref cellSize, 0.4f, 4f, 0.01f, true, true,
                                "Widget scale per grid unit: 1 = 64x64 px per grid cell (before UI scaling).",
                                1.0f)
            && !page.CellSize.Equals(cellSize))
        {
            page.CellSize = cellSize;
            MarkCompositionModified(composition);
        }

        if (ImGui.SmallButton("Arrange widgets##arrangePage"))
            ArrangePage(composition, layout, page);

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Reflow all widgets into a tight grid: same order and size, no overlaps or gaps.");

        ImGui.BeginDisabled(layout.Pages.Count <= 1);
        if (ImGui.SmallButton("Delete page"))
        {
            ExecuteLayoutChange(composition, layout, () => layout.Pages.Remove(page));
            _selectedPageId = layout.Pages[0].Id;
            _selectedControlId = Guid.Empty;
            MarkCompositionModified(composition);
        }

        ImGui.EndDisabled();

        DrawInspectorPane(composition, layout, page, selectedNode, selectedInputs);
    }

    private void DrawInspectorPane(Instance composition,
                                   ControlSurfaceLayout layout,
                                   ControlSurfacePage page,
                                   Instance? selectedNode,
                                   IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        if (page.Controls.Count == 0)
        {
            FormInputs.AddSectionSubHeader("Parameters");
            ImGui.TextDisabled("Select a widget on the dashboard to edit its settings.");
            return;
        }

        DrawControlEditor(composition, layout, page, selectedNode, selectedInputs);
        DrawBindingOverview(composition, layout);
        DrawPinnedOperators(composition, layout);
        DrawInputMappings(composition, layout, selectedInputs);
    }

    /// <summary>
    /// Collapsible section drawn without the filled header background that ImGui.CollapsingHeader
    /// uses by default; the fill reads like a selected list row inside TiXL's dark theme. The header
    /// stays transparent until hovered, so only the disclosure arrow and label remain visible.
    /// Uses CollapsingHeader (not TreeNode) because its open state needs no TreePop, so early
    /// returns inside the section body remain safe.
    /// </summary>
    private static bool DrawFoldout(string label)
    {
        ImGui.PushStyleColor(ImGuiCol.Header, new Vector4(0, 0, 0, 0));
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new Vector4(1, 1, 1, 0.06f));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, new Vector4(1, 1, 1, 0.1f));
        var open = ImGui.CollapsingHeader(label);
        ImGui.PopStyleColor(3);
        return open;
    }

    /// <summary>
    /// A visually separated settings section: breathing room above, a faint horizontal rule, then
    /// the section title. Keeps the long inspector readable without restructuring its bodies.
    /// </summary>
    private void DrawSettingsSection(string title)
    {
        var scale = T3Ui.UiScaleFactor;
        ImGui.Dummy(new Vector2(0, 10 * scale));
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        ImGui.GetWindowDrawList().AddLine(new Vector2(pos.X, pos.Y + 1),
                                          new Vector2(pos.X + width, pos.Y + 1),
                                          CanvasColor(1, 1, 1, 0.14f), 1);
        ImGui.Dummy(new Vector2(0, 6 * scale));
        FormInputs.AddSectionSubHeader(title);
    }

    /// <summary>
    /// Combo whose label is right-aligned into TiXL's parameter label column, matching
    /// <see cref="FormInputs.AddInt"/>/<see cref="FormInputs.AddFloat"/>. The label is passed as a
    /// hidden ImGui id so it is not drawn a second time after the combo frame.
    /// </summary>
    private static bool BeginFormCombo(string label, string preview)
    {
        FormInputs.DrawInputLabel(label);
        var available = ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(Math.Clamp(available, 80 * T3Ui.UiScaleFactor, 240 * T3Ui.UiScaleFactor));
        var open = ImGui.BeginCombo($"##{label}", preview);
        if (open)
        {
            // The dropdown is its own ImGui window; register it or it never shows when detached.
            ControlSurfaceNativeWindow.RegisterCurrentList();
        }

        return open;
    }

    private void DrawPinnedOperators(Instance composition, ControlSurfaceLayout layout)
    {
        layout.PinnedOperators ??= [];
        if (!DrawFoldout($"Pinned operators ({layout.PinnedOperators.Count})"))
            return;

        var selectedNode = GetSelectedNode();
        var alreadyPinned = selectedNode != null && layout.PinnedOperators.Contains(selectedNode.SymbolChildId);
        ImGui.BeginDisabled(selectedNode == null || alreadyPinned);
        if (ImGui.Button("Pin selected node") && selectedNode != null)
        {
            layout.PinnedOperators.Add(selectedNode.SymbolChildId);
            MarkCompositionModified(composition);
        }

        ImGui.EndDisabled();
        if (selectedNode == null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Select an operator in the graph to pin it.");
        }
        else if (alreadyPinned)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Selected operator is pinned.");
        }

        var unpinIds = new List<Guid>();
        foreach (var pinnedId in layout.PinnedOperators.ToList())
        {
            var child = composition.Symbol.Children.GetValueOrDefault(pinnedId);
            composition.Children.TryGetChildInstance(pinnedId, out var instance, allowCreate: false);

            ImGui.PushID($"pinned:{pinnedId}");
            if (ImGui.SmallButton("Unpin"))
                unpinIds.Add(pinnedId);

            ImGui.SameLine();
            if (child == null || instance == null)
            {
                ImGui.TextDisabled("(operator was deleted)");
                ImGui.PopID();
                continue;
            }

            ImGui.Text(child.ReadableName);
            var choices = GetSelectedFloatInputs(instance);
            if (choices.Count == 0)
            {
                ImGui.TextDisabled("  (no scalar float inputs)");
                ImGui.PopID();
                continue;
            }

            ImGui.Indent();
            foreach (var choice in choices)
            {
                ImGui.PushID(choice.InputId.ToString());
                ImGui.BeginDisabled(layout.Pages.All(page => page.Controls.Any(control => control.Binding != null
                                                                                             && control.Binding.CompositionChildId == choice.ChildId
                                                                                             && control.Binding.InputId == choice.InputId)));
                if (ImGui.SmallButton("+ fader"))
                    AddBoundControl(composition, layout, [choice], choice);

                ImGui.EndDisabled();
                ImGui.SameLine();
                ImGui.Text(choice.Label);
                ImGui.PopID();
            }

            ImGui.Unindent();
            ImGui.PopID();
        }

        if (unpinIds.Count > 0)
        {
            foreach (var id in unpinIds)
                layout.PinnedOperators.Remove(id);

            MarkCompositionModified(composition);
        }
    }

    private void DrawBindingOverview(Instance composition, ControlSurfaceLayout layout)
    {
        var bindings = CollectBindings(layout).ToList();
        if (!DrawFoldout($"Bindings ({bindings.Count})"))
            return;

        if (bindings.Count == 0)
        {
            ImGui.TextDisabled("No bindings yet. Add a control or use learn mode.");
            return;
        }

        foreach (var entry in bindings)
        {
            var control = entry.Control;
            ImGui.PushID($"{control.Id}:{entry.Kind}");
            if (ImGui.SmallButton("Select"))
            {
                _selectedPageId = entry.Page.Id;
                _selectedControlId = control.Id;
            }

            ImGui.SameLine();
            ImGui.Text($"{control.Label} ({entry.Kind}) -> {GetBindingName(composition, entry.Binding)}"
                       + $", {entry.Binding.Minimum:0.###}..{entry.Binding.Maximum:0.###}, {entry.Binding.Mode}"
                       + (entry.Binding.Invert ? ", inverted" : string.Empty));

            ImGui.SameLine();
            var isChannel = entry.Kind.StartsWith("slot", StringComparison.Ordinal);
            var canUnbind = !isChannel
                            || (ControlSurfaceWidgetInfo.TryGet(control.Type, out var info)
                                && info.Shape == ControlSurfaceComponentShape.ChannelList);
            if (!canUnbind)
            {
                ImGui.TextDisabled("(fixed slot)");
            }
            else if (ImGui.SmallButton("Unbind"))
            {
                ExecuteLayoutChange(composition, layout, () =>
                {
                    switch (entry.Kind)
                    {
                        case "value":
                            control.Binding = null;
                            break;
                        case "X":
                            control.XBinding = null;
                            break;
                        case "Y":
                            control.YBinding = null;
                            break;
                        default:
                        {
                            var channels = control.Channels;
                            if (channels?.FirstOrDefault(candidate => candidate?.Binding == entry.Binding) is { } channel)
                                channels.Remove(channel);
                            break;
                        }
                    }
                });

                MarkCompositionModified(composition);
            }

            ImGui.PopID();
        }
    }

    private static IEnumerable<(ControlSurfaceControl Control,
                                ControlSurfacePage Page,
                                string Kind,
                                ControlSurfaceBinding Binding)> CollectBindings(ControlSurfaceLayout layout)
    {
        foreach (var page in layout.Pages)
        {
            foreach (var control in page.Controls)
            {
                if (control.Binding is { } binding)
                    yield return (control, page, "value", binding);
                if (control.XBinding is { } xBinding)
                    yield return (control, page, "X", xBinding);
                if (control.YBinding is { } yBinding)
                    yield return (control, page, "Y", yBinding);
                if (control.Channels == null)
                    continue;
                for (var index = 0; index < control.Channels.Count; index++)
                {
                    if (control.Channels[index]?.Binding is { } channelBinding)
                        yield return (control, page, $"slot {index + 1}", channelBinding);
                }
            }
        }
    }

    private void DrawInputMappings(Instance composition,
                                   ControlSurfaceLayout layout,
                                   IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        DrawSettingsSection("External input mappings");
        FormInputs.AddHint("OSC and MIDI input is routed through TiXL's shared protocol services while this dashboard runs.");
        ImGui.BeginDisabled(selectedInputs.Count == 0);
        if (ImGui.Button("Add OSC mapping"))
            AddInputMapping(composition, layout, selectedInputs, ControlSurfaceInputProtocol.Osc);
        ImGui.SameLine();
        if (ImGui.Button("Add MIDI mapping"))
            AddInputMapping(composition, layout, selectedInputs, ControlSurfaceInputProtocol.Midi);
        ImGui.EndDisabled();

        if (selectedInputs.Count == 0)
            ImGui.TextDisabled("Select a graph node with scalar float inputs before adding a route.");

        for (var index = layout.InputMappings.Count - 1; index >= 0; index--)
        {
            var mapping = layout.InputMappings[index];
            ImGui.PushID(mapping.Id.ToString("N"));
            if (ImGui.TreeNode($"{mapping.Name} ({mapping.Protocol})"))
            {
                var changed = false;
                var name = mapping.Name;
                if (FormInputs.AddStringInput("Name", ref name) && name != mapping.Name)
                {
                    mapping.Name = name;
                    changed = true;
                }

                if (mapping.Protocol == ControlSurfaceInputProtocol.Osc)
                {
                    var address = mapping.OscAddress;
                    if (FormInputs.AddStringInput("OSC address", ref address) && address != mapping.OscAddress)
                    {
                        mapping.OscAddress = address;
                        changed = true;
                    }

                    var argumentIndex = mapping.OscArgumentIndex;
                    if (FormInputs.AddInt("Argument index", ref argumentIndex, 0))
                    {
                        mapping.OscArgumentIndex = argumentIndex;
                        changed = true;
                    }
                }
                else
                {
                    if (BeginFormCombo("MIDI message", mapping.MidiMessageType.ToString()))
                    {
                        foreach (var messageType in Enum.GetValues<ControlSurfaceMidiMessageType>())
                        {
                            if (!ImGui.Selectable(messageType.ToString(), messageType == mapping.MidiMessageType))
                                continue;

                            mapping.MidiMessageType = messageType;
                            mapping.InputMinimum = 0;
                            mapping.InputMaximum = messageType == ControlSurfaceMidiMessageType.PitchBend ? 16383 : 127;
                            changed = true;
                        }

                        ImGui.EndCombo();
                    }

                    var channel = mapping.MidiChannel;
                    if (FormInputs.AddInt("MIDI channel (0 = any)", ref channel, 0, 16))
                    {
                        mapping.MidiChannel = channel;
                        changed = true;
                    }

                    if (mapping.MidiMessageType != ControlSurfaceMidiMessageType.PitchBend)
                    {
                        var number = mapping.MidiNumber;
                        if (FormInputs.AddInt(mapping.MidiMessageType == ControlSurfaceMidiMessageType.ControlChange
                                                  ? "Controller number"
                                                  : "Note number",
                                              ref number, 0, 127))
                        {
                            mapping.MidiNumber = number;
                            changed = true;
                        }
                    }
                }

                var inputMinimum = mapping.InputMinimum;
                if (FormInputs.AddFloat("Source minimum", ref inputMinimum))
                {
                    mapping.InputMinimum = inputMinimum;
                    changed = true;
                }

                var inputMaximum = mapping.InputMaximum;
                if (FormInputs.AddFloat("Source maximum", ref inputMaximum))
                {
                    mapping.InputMaximum = inputMaximum;
                    changed = true;
                }

                changed |= DrawInputMappingTargetPicker(composition, mapping, selectedInputs);

                var target = mapping.TargetBinding;
                ImGui.Text($"Target: {GetBindingName(composition, target)}");
                var targetMinimum = target.Minimum;
                if (FormInputs.AddFloat("Target minimum", ref targetMinimum))
                {
                    target.Minimum = targetMinimum;
                    changed = true;
                }

                var targetMaximum = target.Maximum;
                if (FormInputs.AddFloat("Target maximum", ref targetMaximum))
                {
                    target.Maximum = targetMaximum;
                    changed = true;
                }

                var oldCurve = target.Curve;
                DrawResponseCurve(composition, "Target response curve", target);
                changed |= oldCurve != target.Curve;

                if (ImGui.Button("Remove mapping"))
                {
                    layout.InputMappings.RemoveAt(index);
                    MarkCompositionModified(composition);
                    ImGui.TreePop();
                    ImGui.PopID();
                    continue;
                }

                if (changed)
                    MarkCompositionModified(composition);
                ImGui.TreePop();
            }

            ImGui.PopID();
        }
    }

    private static bool DrawInputMappingTargetPicker(Instance composition,
                                                     ControlSurfaceInputMapping mapping,
                                                     IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        var binding = mapping.TargetBinding;
        var current = selectedInputs.FirstOrDefault(input =>
                                                           input.ChildId == binding.CompositionChildId
                                                           && input.InputId == binding.InputId);
        var preview = current.ChildId == Guid.Empty ? "Choose selected-node input" : current.Label;
        var changed = false;

        if (BeginFormCombo("Target input", preview))
        {
            foreach (var candidate in selectedInputs)
            {
                if (!ImGui.Selectable($"{candidate.Label}##{candidate.InputId:N}",
                                      candidate.ChildId == binding.CompositionChildId
                                      && candidate.InputId == binding.InputId))
                    continue;

                binding.CompositionChildId = candidate.ChildId;
                binding.InputId = candidate.InputId;
                binding.Minimum = MathF.Min(0, candidate.Value);
                binding.Maximum = MathF.Max(1, candidate.Value);
                changed = true;
            }

            ImGui.EndCombo();
        }

        return changed;
    }

    private void AddInputMapping(Instance composition,
                                 ControlSurfaceLayout layout,
                                 IReadOnlyList<FloatInputChoice> selectedInputs,
                                 ControlSurfaceInputProtocol protocol)
    {
        if (selectedInputs.Count == 0)
            return;

        var selected = selectedInputs[0];
        var mapping = new ControlSurfaceInputMapping
        {
            Name = $"{protocol} input {layout.InputMappings.Count + 1}",
            Protocol = protocol,
            InputMinimum = 0,
            InputMaximum = protocol == ControlSurfaceInputProtocol.Osc ? 1 : 127,
            TargetBinding = new ControlSurfaceBinding
            {
                CompositionChildId = selected.ChildId,
                InputId = selected.InputId,
                Mode = ControlSurfaceBindingMode.Continuous,
                Minimum = MathF.Min(0, selected.Value),
                Maximum = MathF.Max(1, selected.Value),
            },
        };
        layout.InputMappings.Add(mapping);
        MarkCompositionModified(composition);
        _status = $"Added {protocol} input mapping. Configure its address or MIDI message before starting.";
    }


    /// <summary>
    /// Palette of every widget type. Pressing a button arms a drag; releasing over the page canvas
    /// creates the widget at that position. A short-lived ghost label follows the mouse.
    /// </summary>
    /// <summary>
    /// Opens the widget search popup when Tab is pressed while the planner is hovered
    /// (mirrors the graph editor's Tab search) and reports whether the popup should draw.
    /// </summary>
    private bool HandleWidgetSearchKey(Instance composition,
                                       ControlSurfaceLayout layout,
                                       ControlSurfacePage page,
                                       IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        if (!_searchWidgetOpen)
        {
            var io = ImGui.GetIO();
            var openedByTooling = PendingSearchOpen;
            PendingSearchOpen = false;
            if (!openedByTooling
                && (io.WantTextInput
                    || !ImGui.IsKeyPressed(ImGuiKey.Tab, false)
                    || !ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows)))
                return false;

            _searchWidgetOpen = true;
            _searchWidgetString = "";
            _searchWidgetSelectedIndex = 0;
            _searchWidgetPos = io.MousePos;
            _paletteDragType = null;
            return true;
        }

        // Close when the user clicks outside the popup or switches away from Edit mode.
        if (_operateMode || ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows))
        {
            _searchWidgetOpen = false;
            return false;
        }

        return true;
    }

    /// <summary>
    /// A type-ahead search popup for widget types: Tab opens it, typing filters, arrow keys +
    /// Enter (or a click) add the widget to the current page's first free grid slot.
    /// </summary>
    private void DrawWidgetSearchPopup(Instance composition,
                                       ControlSurfaceLayout layout,
                                       ControlSurfacePage page,
                                       IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        var scale = T3Ui.UiScaleFactor;
        var io = ImGui.GetIO();
        var displaySize = io.DisplaySize;
        var popupSize = new Vector2(280 * scale, 320 * scale);
        var popupPos = new Vector2(Math.Clamp(_searchWidgetPos.X, 4, Math.Max(4, displaySize.X - popupSize.X - 4)),
                                   Math.Clamp(_searchWidgetPos.Y, 4, Math.Max(4, displaySize.Y - popupSize.Y - 4)));
        ImGui.SetNextWindowPos(popupPos);
        ImGui.SetNextWindowSize(popupSize);

        ImGui.PushStyleColor(ImGuiCol.PopupBg, UiColors.BackgroundFull.Rgba);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1);
        var open = ImGui.Begin("##widgetSearchPopup",
                               ImGuiWindowFlags.NoTitleBar
                               | ImGuiWindowFlags.NoMove
                               | ImGuiWindowFlags.NoResize
                               | ImGuiWindowFlags.Tooltip
                               | ImGuiWindowFlags.NoFocusOnAppearing);
        if (open)
        {
            // The renderer only copies draw lists registered with the native-detach subtree;
            // a popup is its own ImGui window, so register it or it never shows when detached.
            ControlSurfaceNativeWindow.RegisterCurrentList();
            if (_searchWidgetString.Length == 0 && ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();

            // Keyboard navigation before the input so it doesn't swallow arrow keys.
            if (ImGui.IsKeyPressed(ImGuiKey.DownArrow, true))
                _searchWidgetSelectedIndex++;
            else if (ImGui.IsKeyPressed(ImGuiKey.UpArrow, true))
                _searchWidgetSelectedIndex--;

            ImGui.SetNextItemWidth(-1);
            var search = _searchWidgetString;
            if (ImGui.InputText("##widgetSearch", ref search, 256, ImGuiInputTextFlags.AutoSelectAll))
                _searchWidgetString = search;

            if (ImGui.IsItemFocused() && ImGui.IsWindowAppearing())
            {
                // focus is already on the field; nothing else to do
            }

            var entries = FilterWidgetInfos(_searchWidgetString).ToList();
            if (_searchWidgetSelectedIndex >= entries.Count)
                _searchWidgetSelectedIndex = entries.Count - 1;
            if (_searchWidgetSelectedIndex < 0)
                _searchWidgetSelectedIndex = 0;

            if (ImGui.BeginChild("##widgetSearchList", ImGui.GetContentRegionAvail(), ImGuiChildFlags.None, ImGuiWindowFlags.AlwaysVerticalScrollbar))
            {
                ControlSurfaceNativeWindow.RegisterCurrentList();
                for (var index = 0; index < entries.Count; index++)
                {
                    var info = entries[index];
                    ImGui.PushStyleColor(ImGuiCol.Text, (index == _searchWidgetSelectedIndex ? UiColors.StatusActivated : UiColors.Text).Rgba);
                    var activated = ImGui.Selectable(info.DisplayName, index == _searchWidgetSelectedIndex);
                    ImGui.PopStyleColor();
                    if (ImGui.IsItemHovered())
                        ControlSurfaceNativeWindow.SurfaceTooltip(info.Tooltip);

                    if (activated)
                    {
                        AddPaletteWidget(composition, layout, page, info.Type, null, selectedInputs);
                        _searchWidgetOpen = false;
                        break;
                    }
                }
            }

            ImGui.EndChild();

            if (ImGui.IsKeyPressed(ImGuiKey.Enter, false) && entries.Count > 0)
            {
                AddPaletteWidget(composition, layout, page, entries[_searchWidgetSelectedIndex].Type, null, selectedInputs);
                _searchWidgetOpen = false;
            }

            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
                _searchWidgetOpen = false;
        }

        ImGui.End();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor();
    }

    private static IEnumerable<ControlSurfaceWidgetInfo> FilterWidgetInfos(string search)
    {
        var entries = ControlSurfaceWidgetInfo.All.Values
                          .OrderBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(search))
            return entries;

        return entries.Where(entry => entry.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
                                      || entry.Tooltip.Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The widget library as a permanent sidebar section: search, category headings and tiles in
    /// a fixed-height scroll region, always visible while the sidebar (edit mode) is open.
    /// </summary>
    private void DrawWidgetLibrarySection(Instance composition,
                                          ControlSurfaceLayout layout,
                                          ControlSurfacePage page,
                                          IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        var scale = T3Ui.UiScaleFactor;
        ImGui.PushStyleColor(ImGuiCol.Text, UiColors.WidgetTitle.Rgba);
        ImGui.TextUnformatted("Widget library");
        ImGui.PopStyleColor();

        var libraryHeight = MathF.Min(430 * scale, MathF.Max(180 * scale, ImGui.GetContentRegionAvail().Y * 0.6f));
        if (ImGui.BeginChild("##widgetLibrary", new Vector2(0, libraryHeight), ImGuiChildFlags.None))
        {
            // The renderer only copies draw lists registered with the native-detach subtree.
            ControlSurfaceNativeWindow.RegisterCurrentList();
            ImGui.SetScrollX(0);
            DrawWidgetPaletteBody(composition, layout, page, selectedInputs);
        }

        ImGui.EndChild();
    }

    /// <summary>
    /// The categorized widget catalogue shown in the sidebar's "Widget library" section. Tiles add
    /// a widget immediately (in a free grid slot) and can be dragged onto the canvas.
    /// </summary>
    private void DrawWidgetPaletteBody(Instance composition,
                                       ControlSurfaceLayout layout,
                                       ControlSurfacePage page,
                                       IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        _paletteTileIndex = 0;
        var scale = T3Ui.UiScaleFactor;
        var search = _paletteSearch;
        if (_focusLibrarySearch)
        {
            ImGui.SetKeyboardFocusHere();
            _focusLibrarySearch = false;
        }

        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##paletteSearch", "Search widgets...", ref search, 64))
            _paletteSearch = search;

        var available = ImGui.GetContentRegionAvail().X;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        const float minimumCellWidth = 104;
        var cellCount = Math.Max(1, (int)((available + spacing) / ((minimumCellWidth + spacing) * scale)));
        var cellWidth = (available - spacing * (cellCount - 1)) / cellCount;
        var cellSize = new Vector2(cellWidth, 52 * scale);

        var searching = !string.IsNullOrWhiteSpace(_paletteSearch);
        foreach (var (category, types) in WidgetCategories)
        {
            var entries = (searching
                               ? types.Select(ControlSurfaceWidgetInfo.Get)
                                      .Where(info => MatchesWidgetSearch(info, _paletteSearch))
                                      .ToList()
                               : types.Select(ControlSurfaceWidgetInfo.Get).ToList());
            if (entries.Count == 0)
                continue;

            if (!searching)
            {
                DrawPaletteSectionHeading(category);
                ImGui.Spacing();
            }

            foreach (var info in entries)
            {
                if (!DrawWidgetPaletteTile(info, cellSize, cellCount))
                    continue;

                AddPaletteWidget(composition, layout, page, info.Type, null, selectedInputs);
                _paletteDragType = null;
            }

            ImGui.Spacing();
        }
    }

    /// <summary>Section heading in the widget palette: themed title with a hairline rule
    /// running to the popup's right edge, matching the dashboard's quiet night-proof look.</summary>
    private static void DrawPaletteSectionHeading(string title)
    {
        var scale = T3Ui.UiScaleFactor;
        ImGui.Dummy(new Vector2(0, 3 * scale));
        var startPos = ImGui.GetCursorScreenPos();
        var avail = ImGui.GetContentRegionAvail().X;
        ImGui.PushStyleColor(ImGuiCol.Text, UiColors.WidgetTitle.Rgba);
        ImGui.TextUnformatted(title);
        ImGui.PopStyleColor();
        var textSize = ImGui.CalcTextSize(title);
        var drawList = ImGui.GetWindowDrawList();
        var lineY = startPos.Y + textSize.Y * 0.5f;
        var lineMin = new Vector2(startPos.X + textSize.X + 8 * scale, lineY);
        var lineMax = new Vector2(startPos.X + avail - 2 * scale, lineY + 1);
        if (lineMax.X > lineMin.X)
            drawList.AddRectFilled(lineMin, lineMax, Faded(UiColors.WidgetLine, 0.6f));
    }

    /// <summary>One browser tile: a preview card with a live widget silhouette and its name.
    /// Returns true when clicked so the caller can add the widget.</summary>
    private bool DrawWidgetPaletteTile(ControlSurfaceWidgetInfo info, Vector2 cellSize, int cellCount)
    {
        var scale = T3Ui.UiScaleFactor;
        var index = _paletteTileIndex++;

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.16f, 0.16f, 0.18f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.24f, 0.27f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.95f, 0.52f, 0.14f, 0.85f));
        var clicked = ImGui.Button($"##tile{info.Type}", cellSize);
        ImGui.PopStyleColor(3);

        var tileMin = ImGui.GetItemRectMin();
        var tileMax = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRect(tileMin, tileMax, CanvasColor(0, 0, 0, 0.55f), 4);

        // Widget silhouette preview.
        var previewMin = tileMin + new Vector2(10, 8) * scale;
        var previewMax = tileMax - new Vector2(10, 18 * scale);
        if (previewMax.X - previewMin.X > 12 && previewMax.Y - previewMin.Y > 6)
            DrawCanvasGlyph(drawList, info.Type, (previewMin, previewMax), scale);

        drawList.AddText(tileMin + new Vector2(8, cellSize.Y - 16 * scale),
                         CanvasColor(0.85f, 0.85f, 0.85f), info.DisplayName);

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip($"{info.Tooltip}\nClick to add it in a free slot, or press Tab to search.");

        var isRowEnd = (index + 1) % cellCount == 0;
        if (!isRowEnd)
            ImGui.SameLine();

        return clicked;
    }

    private static bool MatchesWidgetSearch(ControlSurfaceWidgetInfo info, string search)
        => info.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
           || info.Tooltip.Contains(search, StringComparison.OrdinalIgnoreCase);

    /// <summary>Browser categories, mirroring how TouchOSC/Lemur group their control sets.</summary>
    private static readonly (string Category, ControlSurfaceControlType[] Types)[] WidgetCategories =
    [
        ("Transport & input",
        [
            ControlSurfaceControlType.Fader,
            ControlSurfaceControlType.Knob,
            ControlSurfaceControlType.Button,
            ControlSurfaceControlType.Toggle,
            ControlSurfaceControlType.EndlessEncoder,
            ControlSurfaceControlType.NumberField,
        ]),
        ("Sequencing & pads",
        [
            ControlSurfaceControlType.StepSequencer,
            ControlSurfaceControlType.Envelope,
            ControlSurfaceControlType.Timeline,
            ControlSurfaceControlType.Pads,
            ControlSurfaceControlType.XYPad,
            ControlSurfaceControlType.PolarPad,
        ]),
        ("Mapping & ranges",
        [
            ControlSurfaceControlType.Crossfader,
            ControlSurfaceControlType.RangeSlider,
            ControlSurfaceControlType.MultiSlider,
            ControlSurfaceControlType.VectorInput,
            ControlSurfaceControlType.Selector,
            ControlSurfaceControlType.RadioGroup,
        ]),
        ("Navigation & 3D",
        [
            ControlSurfaceControlType.NavigationLink,
            ControlSurfaceControlType.Group,
            ControlSurfaceControlType.FilePicker,
            ControlSurfaceControlType.VideoTexture,
            ControlSurfaceControlType.Viewer,
        ]),
        ("Color & meters",
        [
            ControlSurfaceControlType.ColorPicker,
            ControlSurfaceControlType.Gradient,
            ControlSurfaceControlType.Meter,
            ControlSurfaceControlType.LedMatrix,
            ControlSurfaceControlType.Graph,
            ControlSurfaceControlType.Label,
            ControlSurfaceControlType.Header,
            ControlSurfaceControlType.Separator,
        ]),
    ];

    /// <summary>
    /// Drag-and-drop planner for one page. Widgets render at their grid cell or normalized bounds
    /// and can be dragged to move and resized from the bottom-right handle. Mutations go straight
    /// into the layout like the numeric fields, with the composition flagged modified once per drag.
    /// </summary>
    private void DrawPlacementCanvas(Instance composition,
                                     ControlSurfaceLayout layout,
                                     ControlSurfacePage page,
                                     ControlSurfaceControl? selectedControl,
                                     IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        var scale = T3Ui.UiScaleFactor;
        var columns = Math.Max(1, page.GridColumns);
        var rows = Math.Max(1, page.GridRows);

        // Fixed cell size, same as the operate surface: growing the grid extends the canvas
        // downward/rightward like a spreadsheet instead of squeezing the widgets. The scrolling
        // child below handles canvases larger than the window.
        var cell = new Vector2(64f * scale * Math.Clamp(page.CellSize, 0.4f, 4f),
                               64f * scale * Math.Clamp(page.CellSize, 0.4f, 4f));
        var width = columns * cell.X;
        var height = rows * cell.Y;

        ImGui.BeginChild("##placementCanvasScroll", ImGui.GetContentRegionAvail(), ImGuiChildFlags.None,
                         ImGuiWindowFlags.HorizontalScrollbar);
        ControlSurfaceNativeWindow.RegisterCurrentList();
        var canvasMin = ImGui.GetCursorScreenPos();
        var canvasMax = canvasMin + new Vector2(width, height);
        ImGui.InvisibleButton("##placementCanvas", new Vector2(width, height));
        var hoveredCanvas = ImGui.IsItemHovered();
        var mouse = ImGui.GetIO().MousePos;

        ControlSurfaceBounds BoundsOf(ControlSurfaceControl control)
        {
            return ControlSurfaceCanvasGeometry.ToNormalizedBounds(control, columns, rows);
        }

        (Vector2 Min, Vector2 Max) RectOf(ControlSurfaceBounds bounds)
        {
            var min = canvasMin + new Vector2(bounds.X * width, bounds.Y * height);
            return (min, min + new Vector2(bounds.Width * width, bounds.Height * height));
        }

        ControlSurfaceControl? hoveredControl = null;
        var hoveredHandle = false;
        if (hoveredCanvas)
        {
            for (var index = page.Controls.Count - 1; index >= 0; index--)
            {
                var candidate = page.Controls[index];
                var rect = RectOf(BoundsOf(candidate));
                if (selectedControl != null && candidate.Id == selectedControl.Id)
                {
                    var handleMin = rect.Max - new Vector2(14, 14) * scale;
                    if (mouse.X >= handleMin.X && mouse.Y >= handleMin.Y
                        && mouse.X <= rect.Max.X && mouse.Y <= rect.Max.Y)
                    {
                        hoveredHandle = true;
                        hoveredControl = candidate;
                        break;
                    }
                }

                if (mouse.X >= rect.Min.X && mouse.X <= rect.Max.X
                    && mouse.Y >= rect.Min.Y && mouse.Y <= rect.Max.Y)
                {
                    hoveredControl = candidate;
                    break;
                }
            }
        }

        if (_paletteDragType is { } dropType && hoveredCanvas && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            AddPaletteWidget(composition, layout, page, dropType,
                             new Vector2((mouse.X - canvasMin.X) / width, (mouse.Y - canvasMin.Y) / height),
                             selectedInputs);
            _paletteDragType = null;
            return;
        }

        if (hoveredCanvas && ImGui.IsMouseClicked(ImGuiMouseButton.Left)
            && _paletteDragType == null && hoveredControl != null)
        {
            _selectedControlId = hoveredControl.Id;
            _canvasDragControlId = hoveredControl.Id;
            _canvasResizing = hoveredHandle;
            _canvasDragStartMouse = mouse;
            _canvasDragStartBounds = ControlSurfaceCanvasGeometry.Copy(BoundsOf(hoveredControl));
            _canvasDragMoved = false;
        }

        // Right-click opens a context menu: widget actions on a card, canvas actions on empty space.
        if (hoveredCanvas && ImGui.IsMouseClicked(ImGuiMouseButton.Right) && _paletteDragType == null)
        {
            if (hoveredControl != null)
                _selectedControlId = hoveredControl.Id;

            ImGui.OpenPopup(hoveredControl != null ? "##csCardMenu" : "##csCanvasMenu");
        }

        // Default widget shortcuts while the canvas has focus (and no text field wants the keys):
        // Del deletes, Ctrl+D duplicates, Ctrl+C/X/V copy, cut and paste the selected widget.
        if (hoveredCanvas && !ImGui.GetIO().WantTextInput && _paletteDragType == null)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Delete, false))
            {
                DeleteSelectedControl(composition, page);
            }
            else
            {
                var ctrl = ImGui.GetIO().KeyCtrl;
                if (ctrl && ImGui.IsKeyPressed(ImGuiKey.D, false))
                    DuplicateSelectedControl(composition, page);
                else if (ctrl && ImGui.IsKeyPressed(ImGuiKey.C, false))
                    CopySelectedControl(page);
                else if (ctrl && ImGui.IsKeyPressed(ImGuiKey.X, false))
                {
                    CopySelectedControl(page);
                    DeleteSelectedControl(composition, page);
                }
                else if (ctrl && ImGui.IsKeyPressed(ImGuiKey.V, false))
                    PasteClipboardControl(composition, page);
            }
        }

        if (_canvasDragControlId != Guid.Empty)
        {
            var target = page.Controls.FirstOrDefault(candidate => candidate.Id == _canvasDragControlId);
            if (target == null || !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                if (_canvasDragMoved && target != null)
                {
                    // Reset to the pre-drag placement, then apply the final placement through an
                    // undoable layout command so Ctrl+Z restores the drag start position.
                    var finalBounds = ControlSurfaceCanvasGeometry.Copy(BoundsOf(target));
                    ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(target, _canvasDragStartBounds, columns, rows);
                    ExecuteLayoutChange(composition, layout, () =>
                        ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(target, finalBounds, columns, rows));
                    MarkCompositionModified(composition);
                }

                _canvasDragControlId = Guid.Empty;
                _canvasDragMoved = false;
            }
            else
            {
                var delta = new Vector2((mouse.X - _canvasDragStartMouse.X) / width,
                                        (mouse.Y - _canvasDragStartMouse.Y) / height);
                var bounds = ControlSurfaceCanvasGeometry.Copy(_canvasDragStartBounds);
                if (_canvasResizing)
                {
                    bounds.Width += delta.X;
                    bounds.Height += delta.Y;
                }
                else
                {
                    bounds.X += delta.X;
                    bounds.Y += delta.Y;
                }

                // Snap to whole grid cells: positions land on cell boundaries and sizes on
                // whole cells (1x1 minimum), so the page keeps a tidy fixed-gutter layout.
                var cellWidth = 1f / columns;
                var cellHeight = 1f / rows;
                if (_canvasResizing)
                {
                    bounds.Width = Math.Clamp(MathF.Round(bounds.Width / cellWidth) * cellWidth, cellWidth, 1f - bounds.X);
                    bounds.Height = Math.Clamp(MathF.Round(bounds.Height / cellHeight) * cellHeight, cellHeight, 1f - bounds.Y);
                }
                else
                {
                    bounds.X = Math.Clamp(MathF.Round(bounds.X / cellWidth) * cellWidth, 0f, 1f - bounds.Width);
                    bounds.Y = Math.Clamp(MathF.Round(bounds.Y / cellHeight) * cellHeight, 0f, 1f - bounds.Height);
                }

                ControlSurfaceCanvasGeometry.ApplyNormalizedBounds(target, bounds, columns, rows);
                _canvasDragMoved = _canvasDragMoved || delta.LengthSquared() > 0.0000001f;
            }
        }

        if (hoveredCanvas)
        {
            if (hoveredHandle)
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNWSE);
            else if (hoveredControl != null)
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        }

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(canvasMin, canvasMax, CanvasColor(0.039f, 0.039f, 0.047f), 4);

        // Faint dots at the grid intersections, matching the operate surface's night-proof grid.
        for (var column = 1; column < columns; column++)
        {
            var x = canvasMin.X + width * column / columns;
            for (var row = 1; row < rows; row++)
            {
                var y = canvasMin.Y + height * row / rows;
                drawList.AddCircleFilled(new Vector2(x, y), 1.4f * scale, Faded(UiColors.WidgetHighlight, 0.10f));
            }
        }

        foreach (var control in page.Controls)
        {
            var rect = RectOf(BoundsOf(control));
            var isSelected = control.Id == selectedControl?.Id;
            var isHovered = control.Id == hoveredControl?.Id;
            // Hidden widgets stay editable here but render dimmed so their state is obvious.
            var dim = control.Visible ? 1f : 0.4f;
            var fill = isSelected
                           ? CanvasColor(0f, 0.62f, 0.72f, 0.22f * dim)
                           : isHovered
                               ? CanvasColor(1, 1, 1, 0.1f * dim)
                               : CanvasColor(1, 1, 1, 0.05f * dim);
            drawList.AddRectFilled(rect.Min, rect.Max, fill, 3);
            drawList.AddRect(rect.Min, rect.Max,
                             isSelected ? CanvasColor(0f, 0.62f, 0.72f) : CanvasColor(1, 1, 1, 0.18f * dim),
                             3, ImDrawFlags.None, isSelected ? 2 : 1);

            if (rect.Max.X - rect.Min.X < 24 * scale)
                continue;

            var textPosition = rect.Min + new Vector2(6, 4) * scale;
            drawList.AddText(textPosition,
                             isSelected ? CanvasColor(1, 1, 1) : CanvasColor(0.8f, 0.8f, 0.82f, dim),
                             ShortenCanvasLabel(control.Label, 22));
            DrawCanvasGlyph(drawList, control.Type, rect, scale);
            DrawAddPulse(control.Id, rect.Min, rect.Max);

            if (control.Locked)
            {
                var lockText = "locked";
                var lockSize = ImGui.CalcTextSize(lockText);
                drawList.AddText(rect.Max - new Vector2(lockSize.X + 5 * scale, lockSize.Y + 3 * scale),
                                 CanvasColor(1f, 0.42f, 0.42f, 0.85f), lockText);
            }

            if (isSelected)
            {
                var handleMin = rect.Max - new Vector2(10, 10) * scale;
                drawList.AddRectFilled(handleMin, rect.Max, CanvasColor(0f, 0.62f, 0.72f), 2);
            }
        }

        if (page.Controls.Count == 0)
        {
            const string hint = "Drag a widget from the palette onto this page";
            var textSize = ImGui.CalcTextSize(hint);
            // Anchor to the visible region so the hint stays on screen while scrolled.
            var hintMin = ImGui.GetWindowPos() + (ImGui.GetWindowSize() - textSize) * 0.5f;
            drawList.AddText(hintMin, CanvasColor(1, 1, 1, 0.35f), hint);
        }

        // The navigator minimap hugs the visible region's corner (not the canvas extent), so it
        // stays on screen while the canvas is scrolled.
        DrawNavigatorOverlay(page, ImGui.GetWindowPos(), ImGui.GetWindowSize());

        drawList.AddRect(canvasMin, canvasMax, Faded(UiColors.WidgetLine, 0.35f), 4);

        // Context menus for the right-click actions above. Popups render only when their draw
        // lists are registered with the detached surface, so register them like the palette.
        if (ImGui.BeginPopup("##csCardMenu"))
        {
            ControlSurfaceNativeWindow.RegisterCurrentList();
            if (ImGui.Selectable("Duplicate (Ctrl+D)"))
                DuplicateSelectedControl(composition, page);
            if (ImGui.Selectable("Delete (Del)"))
                DeleteSelectedControl(composition, page);
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopup("##csCanvasMenu"))
        {
            ControlSurfaceNativeWindow.RegisterCurrentList();
            if (ImGui.Selectable("Paste (Ctrl+V)", false,
                                 _editClipboard != null ? ImGuiSelectableFlags.None : ImGuiSelectableFlags.Disabled))
                PasteClipboardControl(composition, page);
            ImGui.EndPopup();
        }

        ImGui.EndChild();
    }

    /// <summary>Session clipboard for widget copy/paste (Ctrl+C/X/V) on the edit canvas.</summary>
    private static ControlSurfaceControl? _editClipboard;

    private void DeleteSelectedControl(Instance composition, ControlSurfacePage page)
    {
        var control = page.Controls.FirstOrDefault(candidate => candidate.Id == _selectedControlId);
        if (control == null)
            return;

        page.Controls.Remove(control);
        _selectedControlId = Guid.Empty;
        MarkCompositionModified(composition);
    }

    private void CopySelectedControl(ControlSurfacePage page)
    {
        var control = page.Controls.FirstOrDefault(candidate => candidate.Id == _selectedControlId);
        if (control == null)
            return;

        _editClipboard = CloneControl(control);
    }

    private void DuplicateSelectedControl(Instance composition, ControlSurfacePage page)
    {
        var control = page.Controls.FirstOrDefault(candidate => candidate.Id == _selectedControlId);
        if (control == null)
            return;

        var copy = CloneControl(control);
        OffsetIntoFreeSpace(copy, page);
        page.Controls.Add(copy);
        _selectedControlId = copy.Id;
        MarkCompositionModified(composition);
    }

    private void PasteClipboardControl(Instance composition, ControlSurfacePage page)
    {
        if (_editClipboard == null)
            return;

        var copy = CloneControl(_editClipboard);
        OffsetIntoFreeSpace(copy, page);
        page.Controls.Add(copy);
        _selectedControlId = copy.Id;
        MarkCompositionModified(composition);
    }

    /// <summary>Deep copy through the layout serializer so every widget option survives.</summary>
    private static ControlSurfaceControl CloneControl(ControlSurfaceControl source)
    {
        var clone = Newtonsoft.Json.Linq.JObject.FromObject(source).ToObject<ControlSurfaceControl>()
                    ?? new ControlSurfaceControl { Type = source.Type };
        clone.Id = Guid.NewGuid();
        return clone;
    }

    /// <summary>Nudge a duplicate one grid cell down-right, clamped to the page.</summary>
    private static void OffsetIntoFreeSpace(ControlSurfaceControl copy, ControlSurfacePage page)
    {
        copy.X = Math.Clamp(copy.X + 1, 0, Math.Max(0, page.GridColumns - copy.Width));
        copy.Y = Math.Clamp(copy.Y + 1, 0, Math.Max(0, page.GridRows - copy.Height));
        if (copy.Bounds is not { } bounds)
            return;

        // Free placement is normalized 0-1: shift by one cell fraction of the page grid.
        bounds.X = Math.Clamp(bounds.X + 1f / Math.Max(1, page.GridColumns), 0f, 1f - bounds.Width);
        bounds.Y = Math.Clamp(bounds.Y + 1f / Math.Max(1, page.GridRows), 0f, 1f - bounds.Height);
    }

    /// <summary>
    /// A graph-minimap-style corner overlay on the dashboard canvas: a translucent live mini
    /// render of the page. Click a widget to select it without reaching for its card.
    /// </summary>
    private void DrawNavigatorOverlay(ControlSurfacePage page, Vector2 canvasMin, Vector2 canvasSize)
    {
        var scale = T3Ui.UiScaleFactor;
        var columns = Math.Max(1, page.GridColumns);
        var rows = Math.Max(1, page.GridRows);
        var mapWidth = Math.Clamp(canvasSize.X * 0.22f, 90 * scale, 190 * scale);
        var mapHeight = mapWidth * Math.Clamp((float)rows / columns, 0.35f, 1.2f);
        var mapMin = canvasMin + canvasSize - new Vector2(mapWidth, mapHeight) - new Vector2(10, 10) * scale;
        var mapMax = mapMin + new Vector2(mapWidth, mapHeight);
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddRectFilled(mapMin, mapMax, CanvasColor(0.06f, 0.06f, 0.08f, 0.82f), 5);
        drawList.AddRect(mapMin, mapMax, CanvasColor(1, 1, 1, 0.14f), 5);

        (Vector2 Min, Vector2 Max) MapRectOf(ControlSurfaceBounds bounds)
        {
            var rectMin = mapMin + new Vector2(bounds.X * mapWidth, bounds.Y * mapHeight);
            return (rectMin, rectMin + new Vector2(bounds.Width * mapWidth, bounds.Height * mapHeight));
        }

        foreach (var control in page.Controls)
        {
            if (control == null)
                continue;

            var rect = MapRectOf(ControlSurfaceCanvasGeometry.ToNormalizedBounds(control, columns, rows));
            var isSelected = control.Id == _selectedControlId;
            drawList.AddRectFilled(rect.Min, rect.Max,
                                   CanvasColor(1f, 0.42f, 0.42f, isSelected ? 0.45f : 0.18f), 2);
            drawList.AddRect(rect.Min, rect.Max,
                             CanvasColor(1f, 0.42f, 0.42f, isSelected ? 0.9f : 0.35f), 2);
            DrawCanvasGlyph(drawList, control.Type, rect, scale * 0.55f);
        }

        // Pure draw-list + IO handling: no ImGui items here, because placing an item at a
        // corner position inside a scrolling child and moving the cursor backward afterwards
        // corrupts the layout state (crashed the render loop in earlier attempts).
        var mouse = ImGui.GetIO().MousePos;
        var hoveringMap = ImGui.IsMouseHoveringRect(mapMin, mapMax);
        if (hoveringMap)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ControlSurfaceNativeWindow.SurfaceTooltip("Navigator - click a widget to select it");
        }

        if (hoveringMap && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            for (var index = page.Controls.Count - 1; index >= 0; index--)
            {
                var control = page.Controls[index];
                if (control == null)
                    continue;

                var rect = MapRectOf(ControlSurfaceCanvasGeometry.ToNormalizedBounds(control, columns, rows));
                if (mouse.X >= rect.Min.X && mouse.X <= rect.Max.X && mouse.Y >= rect.Min.Y && mouse.Y <= rect.Max.Y)
                {
                    _selectedControlId = control.Id;
                    break;
                }
            }
        }
    }

    private void AddPaletteWidget(Instance composition,
                                  ControlSurfaceLayout layout,
                                  ControlSurfacePage page,
                                  ControlSurfaceControlType type,
                                  Vector2? normalizedPosition,
                                  IReadOnlyList<FloatInputChoice>? selectedInputs = null)
    {
        var info = ControlSurfaceWidgetInfo.Get(type);
        var columns = Math.Max(1, page.GridColumns);
        var rows = Math.Max(1, page.GridRows);
        var width = Math.Clamp(info.DefaultColumns, 1, columns);
        var height = Math.Clamp(info.DefaultRows, 1, rows);

        int x;
        int y;
        var targetRows = rows;
        if (normalizedPosition is { } position)
        {
            x = Math.Clamp((int)MathF.Round(position.X * columns - width * 0.5f), 0, columns - width);
            y = Math.Clamp((int)MathF.Round(position.Y * rows - height * 0.5f), 0, rows - height);
        }
        else if (TryFindPosition(page, width, height, out var freeX, out var freeY))
        {
            // Click-to-add: prefer a free grid slot so repeated clicks never stack widgets.
            (x, y) = (freeX, freeY);
        }
        else if (TryGrowToFit(page, width, height, out var grownX, out var grownY, out var grownRows))
        {
            // The page is full: extend it downwards so the widget gets its own slot.
            (x, y) = (grownX, grownY);
            targetRows = grownRows;
        }
        else
        {
            x = Math.Clamp((columns - width) / 2, 0, columns - width);
            y = Math.Clamp((rows - height) / 2, 0, rows - height);
        }

        var control = new ControlSurfaceControl
                          {
                              Label = info.DisplayName,
                              Type = type,
                              X = x,
                              Y = y,
                              Width = width,
                              Height = height,
                          };
        ExecuteLayoutChange(composition, layout, () =>
        {
            if (targetRows > page.GridRows)
                page.GridRows = targetRows;
            AutoBindFromSelectedInputs(control, info, selectedInputs);
            NormalizeBindingForType(control);
            // Selector-style widgets validate their options; give fresh ones something valid.
            if (info.UsesOptions && (control.Options == null || control.Options.Count == 0))
            {
                control.Options =
                [
                    new ControlSurfaceSelectorOption { Label = "Low", Value = 0 },
                    new ControlSurfaceSelectorOption { Label = "High", Value = 1 },
                ];
            }

            page.Controls.Add(control);
        });
        _selectedPageId = page.Id;
        _selectedControlId = control.Id;
        RecentlyAddedControlIds.Add(control.Id);
        MarkCompositionModified(composition);
        _status = control.Channels.Any(channel => channel?.Binding != null) || control.Binding != null || control.XBinding != null
                      ? $"Added {info.DisplayName}, bound to the selected node's inputs."
                      : $"Added {info.DisplayName}. Select a graph node and re-add, or bind it in the inspector.";
    }

    /// <summary>
    /// Pre-populates a freshly added widget's bindings from the graph node currently selected in
    /// the editor, so new widgets are usable immediately instead of failing validation with empty
    /// binding IDs.
    /// </summary>
    private static void AutoBindFromSelectedInputs(ControlSurfaceControl control,
                                                   ControlSurfaceWidgetInfo info,
                                                   IReadOnlyList<FloatInputChoice>? selectedInputs)
    {
        if (selectedInputs == null || selectedInputs.Count == 0)
            return;

        ControlSurfaceBinding BindingFrom(FloatInputChoice choice)
        {
            return new ControlSurfaceBinding
                   {
                       CompositionChildId = choice.ChildId,
                       InputId = choice.InputId,
                       ComponentIndex = choice.ComponentIndex,
                       Mode = ControlSurfaceBindingMode.Continuous,
                       Minimum = MathF.Min(0, choice.Value),
                       Maximum = MathF.Max(1, choice.Value),
                   };
        }

        switch (info.Shape)
        {
            case ControlSurfaceComponentShape.Scalar when control.Binding == null:
                control.Binding = BindingFrom(selectedInputs[0]);
                break;

            case ControlSurfaceComponentShape.Axes when control.Type == ControlSurfaceControlType.XYPad:
                if (selectedInputs.Count > 0 && control.XBinding == null)
                    control.XBinding = BindingFrom(selectedInputs[0]);
                if (selectedInputs.Count > 1 && control.YBinding == null)
                    control.YBinding = BindingFrom(selectedInputs[1]);
                break;

            case ControlSurfaceComponentShape.ChannelList or ControlSurfaceComponentShape.FixedSlots
                when control.Channels.Count == 0:
            {
                var slotCount = Math.Min(info.DefaultComponents, selectedInputs.Count);
                for (var slotIndex = 0; slotIndex < slotCount; slotIndex++)
                {
                    control.Channels.Add(new ControlSurfaceChannel
                                         {
                                             Label = info.Shape == ControlSurfaceComponentShape.FixedSlots
                                                         ? SlotLabelFor(info, slotIndex)
                                                         : $"Channel {slotIndex + 1}",
                                             Binding = BindingFrom(selectedInputs[slotIndex]),
                                         });
                }

                break;
            }
        }
    }

    private static uint CanvasColor(float red, float green, float blue, float alpha = 1)
    {
        return ImGui.ColorConvertFloat4ToU32(new Vector4(red, green, blue, alpha));
    }

    /// <summary>
    /// Draws a small decorative silhouette of the widget type inside its canvas card, so cards are
    /// recognizable at a glance instead of being plain labeled boxes.
    /// </summary>
    /// <summary>
    /// Marks widgets added since the last frame (quick-add, palette, learn) for a short pulsing
    /// outline, so "Add to dashboard" shows where the widget landed.
    /// </summary>
    private void ConsumeRecentlyAddedIds()
    {
        foreach (var controlId in RecentlyAddedControlIds)
            _highlightUntil[controlId] = DateTime.UtcNow + HighlightDuration;

        RecentlyAddedControlIds.Clear();

        // Prune expired entries so the dictionary cannot grow unbounded across long sessions.
        if (_highlightUntil.Count == 0)
            return;

        var now = DateTime.UtcNow;
        // Enumerate a snapshot: removing inside a live Keys enumeration throws
        // InvalidOperationException on the next MoveNext, which unwinds the frame and — with
        // several highlights expiring together (quick-add) — trips the render loop's
        // consecutive-failure shutdown.
        foreach (var key in _highlightUntil.Keys.ToArray())
        {
            if (_highlightUntil[key] < now)
                _highlightUntil.Remove(key);
        }
    }

    private static readonly TimeSpan HighlightDuration = TimeSpan.FromSeconds(2.5);

    /// <summary>Coral pulsing border around a freshly added widget, fading out.</summary>
    private void DrawAddPulse(Guid controlId, Vector2 min, Vector2 max)
    {
        if (!_highlightUntil.TryGetValue(controlId, out var until))
            return;

        var remaining = until - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _highlightUntil.Remove(controlId);
            return;
        }

        var scale = T3Ui.UiScaleFactor;
        var elapsed = (HighlightDuration - remaining).TotalSeconds;
        var wave = (float)(Math.Sin(elapsed * Math.PI * 2 * 2.5) * 0.5 + 0.5); // 2.5 pulses per second
        var fade = (float)Math.Min(1, remaining.TotalSeconds / 0.8);
        var alpha = (0.25f + 0.65f * wave) * fade;
        ImGui.GetWindowDrawList().AddRect(min - new Vector2(2, 2), max + new Vector2(2, 2),
                                          CanvasColor(1f, 0.42f, 0.42f, alpha),
                                          6 * scale, ImDrawFlags.None, 2.5f * scale);
    }

    /// <summary>Unregisters the MIDI learn consumer. Called on learn-off and window close.</summary>
    private void StopMidiLearn()
    {
        if (!_midiLearnActive)
            return;

        if (_midiLearnConsumer != null)
            MidiConnectionManager.UnregisterConsumer(_midiLearnConsumer);
        _midiLearnConsumer = null;
        _midiLearnActive = false;
    }

    protected override void Close()
    {
        StopMidiLearn();
        base.Close();
    }

    /// <summary>
    /// Binds a captured MIDI event to the currently selected widget (MIDI learn). The MIDI
    /// thread only decodes events into the consumer; the layout mutation happens here on
    /// the main thread so serialization and undo stay single-threaded.
    /// </summary>
    private void ConsumePendingMidiLearn(Instance composition, ControlSurfaceLayout layout)
    {
        if (!_midiLearnActive || _midiLearnConsumer?.Pending is not { } pending)
            return;

        _midiLearnConsumer.Pending = null;

        if (_selectedControlId == Guid.Empty)
        {
            _status = "MIDI learn: select a widget on the surface first.";
            return;
        }

        var control = layout.Pages.SelectMany(page => page.Controls)
                             .FirstOrDefault(c => c.Id == _selectedControlId);
        if (control == null)
        {
            _status = "MIDI learn: the selected widget is gone.";
            return;
        }

        var target = control.Binding ?? control.XBinding ?? control.Channels.FirstOrDefault()?.Binding;
        if (target == null)
        {
            _status = $"MIDI learn: '{control.Label}' has no input binding to map.";
            return;
        }

        var typeLabel = pending.Type switch
                            {
                                ControlSurfaceMidiMessageType.ControlChange => "CC",
                                ControlSurfaceMidiMessageType.NoteVelocity => "Note",
                                ControlSurfaceMidiMessageType.PitchBend => "PitchBend",
                                _ => "MIDI",
                            };
        var mapping = new ControlSurfaceInputMapping
        {
            Name = $"{typeLabel} ch{pending.Channel} #{pending.Number} {control.Label}",
            Protocol = ControlSurfaceInputProtocol.Midi,
            MidiMessageType = pending.Type,
            MidiChannel = pending.Channel,
            MidiNumber = pending.Number,
            InputMinimum = 0,
            InputMaximum = pending.Type == ControlSurfaceMidiMessageType.PitchBend ? 16383 : 127,
            TargetBinding = Newtonsoft.Json.Linq.JObject.FromObject(target).ToObject<ControlSurfaceBinding>()!,
        };
        layout.InputMappings.Add(mapping);
        MarkCompositionModified(composition);
        _status = $"Bound {typeLabel} ch{pending.Channel} #{pending.Number} to '{control.Label}'. Select another widget to keep learning.";
    }

    /// <summary>Decodes incoming MIDI events for learn mode without touching the layout (MIDI thread).</summary>
    private sealed class MidiLearnConsumer : MidiConnectionManager.IMidiConsumer
    {
        public (ControlSurfaceMidiMessageType Type, int Channel, int Number)? Pending;

        public void MessageReceivedHandler(object sender, MidiInMessageEventArgs msg)
        {
            if (msg.MidiEvent is not { } midiEvent)
                return;

            var type = midiEvent switch
            {
                ControlChangeEvent => ControlSurfaceMidiMessageType.ControlChange,
                NoteEvent => ControlSurfaceMidiMessageType.NoteVelocity,
                PitchWheelChangeEvent => ControlSurfaceMidiMessageType.PitchBend,
                _ => (ControlSurfaceMidiMessageType?)null,
            };
            if (type is null)
                return;

            var numberAndValue = midiEvent switch
            {
                ControlChangeEvent controlChange => ((int)controlChange.Controller, (float)controlChange.ControllerValue),
                NoteEvent note => (note.NoteNumber, note.CommandCode == MidiCommandCode.NoteOff ? 0f : note.Velocity),
                PitchWheelChangeEvent pitchBend => (0, (float)pitchBend.Pitch),
                _ => (-1, float.NaN),
            };
            if (!float.IsFinite(numberAndValue.Item2))
                return;

            Pending = (type.Value, midiEvent.Channel, numberAndValue.Item1);
        }

        public void ErrorReceivedHandler(object sender, MidiInMessageEventArgs msg) { }
        public void OnSettingsChanged() { }
    }

    private static void DrawCanvasGlyph(ImDrawListPtr drawList,
                                        ControlSurfaceControlType type,
                                        (Vector2 Min, Vector2 Max) rect,
                                        float scale)
    {
        var inner = new Vector4(rect.Min.X + 8 * scale, rect.Max.Y - 16 * scale, rect.Max.X - 8 * scale, rect.Max.Y - 6 * scale);
        if (inner.Z - inner.X < 24 * scale || inner.W - inner.Y < 8 * scale)
            return;

        var barColor = CanvasColor(1, 1, 1, 0.16f);
        var fillColor = CanvasColor(0f, 0.62f, 0.72f, 0.8f);
        switch (type)
        {
            case ControlSurfaceControlType.Fader:
            case ControlSurfaceControlType.Crossfader:
            case ControlSurfaceControlType.NumberField:
            case ControlSurfaceControlType.Timeline:
            case ControlSurfaceControlType.Meter:
            case ControlSurfaceControlType.Graph:
                drawList.AddRectFilled(new Vector2(inner.X, inner.Y), new Vector2(inner.Z, inner.W), barColor, 2);
                drawList.AddRectFilled(new Vector2(inner.X, inner.Y), new Vector2(inner.X + (inner.Z - inner.X) * 0.55f, inner.W), fillColor, 2);
                break;

            case ControlSurfaceControlType.Knob:
            {
                var center = new Vector2((rect.Min.X + rect.Max.X) * 0.5f, (inner.Y + inner.W) * 0.5f);
                var radius = Math.Min(inner.Z - inner.X, inner.W - inner.Y) * 0.5f;
                drawList.AddCircle(center, radius, barColor, 24, 2);
                drawList.AddLine(center, center + new Vector2(radius * 0.7f, -radius * 0.5f), fillColor, 2);
                break;
            }

            case ControlSurfaceControlType.XYPad:
            {
                var padMin = new Vector2(inner.X, inner.Y - 6 * scale);
                var padMax = new Vector2(inner.Z, inner.W);
                drawList.AddRect(padMin, padMax, barColor, 2);
                var midX = (padMin.X + padMax.X) * 0.5f;
                var midY = (padMin.Y + padMax.Y) * 0.5f;
                drawList.AddLine(new Vector2(midX, padMin.Y), new Vector2(midX, padMax.Y), barColor, 1);
                drawList.AddLine(new Vector2(padMin.X, midY), new Vector2(padMax.X, midY), barColor, 1);
                drawList.AddCircleFilled(new Vector2(midX + (padMax.X - midX) * 0.4f, midY - (midY - padMin.Y) * 0.4f), 3 * scale, fillColor);
                break;
            }

            case ControlSurfaceControlType.PolarPad:
            {
                var center = new Vector2((rect.Min.X + rect.Max.X) * 0.5f, (inner.Y + inner.W) * 0.5f);
                var radius = Math.Min(inner.Z - inner.X, inner.W - inner.Y) * 0.5f;
                drawList.AddCircle(center, radius, barColor, 24, 2);
                const float angle = -0.9f;
                var tip = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius * 0.7f;
                drawList.AddLine(center, tip, fillColor, 2);
                drawList.AddCircleFilled(tip, 3 * scale, fillColor);
                break;
            }

            case ControlSurfaceControlType.NavigationLink:
            {
                var y = (inner.Y + inner.W) * 0.5f;
                var boxMax = inner.X + (inner.Z - inner.X) * 0.45f;
                drawList.AddRect(new Vector2(inner.X, y - 5 * scale), new Vector2(boxMax, y + 5 * scale), barColor, 2);
                drawList.AddLine(new Vector2(boxMax, y), new Vector2(inner.Z, y), fillColor, 2);
                drawList.AddLine(new Vector2(inner.Z - 6 * scale, y - 4 * scale), new Vector2(inner.Z, y), fillColor, 2);
                drawList.AddLine(new Vector2(inner.Z - 6 * scale, y + 4 * scale), new Vector2(inner.Z, y), fillColor, 2);
                break;
            }

            case ControlSurfaceControlType.Group:
            {
                var min = new Vector2(inner.X, inner.Y - 6 * scale);
                var max = new Vector2(inner.Z, inner.W);
                const float dash = 5f;
                for (var x = min.X; x < max.X; x += dash * 2)
                {
                    drawList.AddLine(new Vector2(x, min.Y), new Vector2(Math.Min(x + dash, max.X), min.Y), barColor, 1);
                    drawList.AddLine(new Vector2(x, max.Y), new Vector2(Math.Min(x + dash, max.X), max.Y), barColor, 1);
                }

                for (var y = min.Y; y < max.Y; y += dash * 2)
                {
                    drawList.AddLine(new Vector2(min.X, y), new Vector2(min.X, Math.Min(y + dash, max.Y)), barColor, 1);
                    drawList.AddLine(new Vector2(max.X, y), new Vector2(max.X, Math.Min(y + dash, max.Y)), barColor, 1);
                }

                break;
            }

            case ControlSurfaceControlType.Pads:
            case ControlSurfaceControlType.MultiSlider:
            case ControlSurfaceControlType.StepSequencer:
            {
                var cells = 4;
                var cellWidth = (inner.Z - inner.X - (cells - 1) * 3 * scale) / cells;
                for (var index = 0; index < cells; index++)
                {
                    var cellMin = new Vector2(inner.X + index * (cellWidth + 3 * scale), inner.Y);
                    drawList.AddRectFilled(cellMin, new Vector2(cellMin.X + cellWidth, inner.W), barColor, 2);
                    drawList.AddRectFilled(cellMin, new Vector2(cellMin.X + cellWidth, inner.W - (inner.W - inner.Y) * 0.45f), fillColor, 2);
                }

                break;
            }

            case ControlSurfaceControlType.Gradient:
                drawList.AddRectFilled(new Vector2(inner.X, inner.Y), new Vector2(inner.Z, inner.W), CanvasColor(0f, 0.404f, 0.478f, 0.5f), 2);
                drawList.AddRectFilled(new Vector2(inner.X, inner.Y), new Vector2(inner.Z, inner.W), CanvasColor(0f, 0.62f, 0.72f, 0.35f), 2);
                drawList.AddCircleFilled(new Vector2(inner.X + 4 * scale, (inner.Y + inner.W) * 0.5f), 3 * scale, CanvasColor(1, 1, 1, 0.85f));
                drawList.AddCircleFilled(new Vector2(inner.Z - 4 * scale, (inner.Y + inner.W) * 0.5f), 3 * scale, CanvasColor(1, 1, 1, 0.85f));
                break;

            case ControlSurfaceControlType.Button:
            case ControlSurfaceControlType.Toggle:
            case ControlSurfaceControlType.Selector:
            case ControlSurfaceControlType.RadioGroup:
            {
                var pillMin = new Vector2(inner.X, inner.Y - 2 * scale);
                var pillMax = new Vector2(inner.X + Math.Min(inner.Z - inner.X, 42 * scale), inner.W + 2 * scale);
                drawList.AddRect(pillMin, pillMax, barColor, 8);
                drawList.AddCircleFilled(new Vector2((pillMin.X + pillMax.X) * 0.5f, (pillMin.Y + pillMax.Y) * 0.5f), 2.5f * scale, fillColor);
                break;
            }

            case ControlSurfaceControlType.ColorPicker:
            case ControlSurfaceControlType.VectorInput:
            case ControlSurfaceControlType.RangeSlider:
                drawList.AddRectFilled(new Vector2(inner.X, inner.Y), new Vector2(inner.Z, inner.W), CanvasColor(0f, 0.62f, 0.72f, 0.35f), 2);
                drawList.AddRectFilled(new Vector2(inner.X + (inner.Z - inner.X) * 0.25f, inner.Y), new Vector2(inner.X + (inner.Z - inner.X) * 0.6f, inner.W), fillColor, 2);
                break;

            case ControlSurfaceControlType.FilePicker:
            {
                // Document glyph: sheet with a folded corner and two text lines.
                var docMin = new Vector2(inner.X + (inner.Z - inner.X) * 0.5f - 9 * scale, inner.Y - 2 * scale);
                var docMax = new Vector2(docMin.X + 18 * scale, inner.W + 2 * scale);
                var fold = 5 * scale;
                drawList.AddRectFilled(docMin, docMax, CanvasColor(1, 1, 1, 0.08f), 2);
                drawList.AddRect(docMin, docMax, barColor, 2);
                drawList.AddLine(new Vector2(docMax.X - fold, docMin.Y), new Vector2(docMax.X, docMin.Y + fold), fillColor, 2);
                drawList.AddLine(new Vector2(docMin.X + 3 * scale, docMin.Y + (docMax.Y - docMin.Y) * 0.5f),
                                 new Vector2(docMax.X - 3 * scale, docMin.Y + (docMax.Y - docMin.Y) * 0.5f), barColor, 1);
                drawList.AddLine(new Vector2(docMin.X + 3 * scale, docMax.Y - 4 * scale),
                                 new Vector2(docMax.X - 3 * scale, docMax.Y - 4 * scale), barColor, 1);
                break;
            }

            case ControlSurfaceControlType.VideoTexture:
            {
                // Monitor glyph: screen with a play triangle and stand.
                var screenMin = new Vector2(inner.X + (inner.Z - inner.X) * 0.5f - 11 * scale, inner.Y - 2 * scale);
                var screenMax = new Vector2(screenMin.X + 22 * scale, screenMin.Y + 15 * scale);
                drawList.AddRect(screenMin, screenMax, barColor, 2);
                var triCenter = new Vector2((screenMin.X + screenMax.X) * 0.5f + 1.5f * scale, (screenMin.Y + screenMax.Y) * 0.5f);
                var triSize = 3.5f * scale;
                drawList.AddTriangleFilled(new Vector2(triCenter.X - triSize * 0.6f, triCenter.Y - triSize),
                                           new Vector2(triCenter.X - triSize * 0.6f, triCenter.Y + triSize),
                                           new Vector2(triCenter.X + triSize, triCenter.Y), fillColor);
                drawList.AddLine(new Vector2((screenMin.X + screenMax.X) * 0.5f, screenMax.Y),
                                 new Vector2((screenMin.X + screenMax.X) * 0.5f, screenMax.Y + 3 * scale), barColor, 2);
                drawList.AddLine(new Vector2(screenMax.X - 5 * scale, screenMax.Y + 3 * scale),
                                 new Vector2(screenMin.X + 5 * scale, screenMax.Y + 3 * scale), barColor, 2);
                break;
            }

            case ControlSurfaceControlType.Viewer:
            {
                // Monitor glyph with an orbit ellipse: same chrome as the output view.
                var screenMin = new Vector2(inner.X + (inner.Z - inner.X) * 0.5f - 11 * scale, inner.Y - 2 * scale);
                var screenMax = new Vector2(screenMin.X + 22 * scale, screenMin.Y + 15 * scale);
                drawList.AddRect(screenMin, screenMax, barColor, 2);
                var ellipseCenter = new Vector2((screenMin.X + screenMax.X) * 0.5f, (screenMin.Y + screenMax.Y) * 0.5f);
                drawList.AddEllipse(ellipseCenter, new Vector2(7 * scale, 3.5f * scale), fillColor, 0f, 0, 1.5f);
                drawList.AddCircleFilled(ellipseCenter, 2 * scale, fillColor);
                drawList.AddLine(new Vector2((screenMin.X + screenMax.X) * 0.5f, screenMax.Y),
                                 new Vector2((screenMin.X + screenMax.X) * 0.5f, screenMax.Y + 3 * scale), barColor, 2);
                drawList.AddLine(new Vector2(screenMax.X - 5 * scale, screenMax.Y + 3 * scale),
                                 new Vector2(screenMin.X + 5 * scale, screenMax.Y + 3 * scale), barColor, 2);
                break;
            }

            case ControlSurfaceControlType.EndlessEncoder:
            {
                var centerX = (rect.Min.X + rect.Max.X) * 0.5f;
                var centerY = (inner.Y + inner.W) * 0.5f;
                var radius = Math.Min(inner.Z - inner.X, inner.W - inner.Y) * 0.5f;
                drawList.AddCircle(new Vector2(centerX, centerY), radius, barColor, 24, 2);
                drawList.AddCircle(new Vector2(centerX, centerY), radius * 0.4f, fillColor, 16, 2);
                drawList.AddLine(new Vector2(centerX, centerY - radius * 1.1f), new Vector2(centerX, centerY - radius * 0.55f), fillColor, 2);
                break;
            }

            case ControlSurfaceControlType.LedMatrix:
            {
                var cellCount = 4;
                var cellWidth = (inner.Z - inner.X) / cellCount;
                for (var index = 0; index < cellCount; index++)
                {
                    var lit = index < 2;
                    drawList.AddRectFilled(new Vector2(inner.X + index * cellWidth + 1 * scale, inner.Y),
                                           new Vector2(inner.X + (index + 1) * cellWidth - 1 * scale, inner.W),
                                           lit ? fillColor : barColor, 2);
                }

                break;
            }

            case ControlSurfaceControlType.Envelope:
            {
                var left = inner.X;
                var right = inner.Z;
                var top = inner.Y - 6 * scale;
                var bottom = inner.W + 2 * scale;
                var height = bottom - top;
                drawList.AddRect(new Vector2(left, top), new Vector2(right, bottom), barColor, 2);
                // ADSR silhouette: rise, fall to sustain, hold, release.
                var w = right - left;
                drawList.AddLine(new Vector2(left, bottom), new Vector2(left + w * 0.2f, top), fillColor, 2);
                drawList.AddLine(new Vector2(left + w * 0.2f, top), new Vector2(left + w * 0.45f, bottom - height * 0.25f), fillColor, 2);
                drawList.AddLine(new Vector2(left + w * 0.45f, bottom - height * 0.25f), new Vector2(left + w * 0.7f, bottom - height * 0.25f), fillColor, 2);
                drawList.AddLine(new Vector2(left + w * 0.7f, bottom - height * 0.25f), new Vector2(right, bottom), fillColor, 2);
                break;
            }
        }
    }

    private static string ShortenCanvasLabel(string label, int maxLength)    {
        if (string.IsNullOrEmpty(label))
            return "Control";

        return label.Length <= maxLength ? label : label[..(maxLength - 3)] + "...";
    }

    private void DrawControlEditor(Instance composition,
                                   ControlSurfaceLayout layout,
                                   ControlSurfacePage page,
                                   Instance? selectedNode,
                                   IReadOnlyList<FloatInputChoice> selectedInputs)
    {
        if (page.Controls.Count == 0)
        {
            ImGui.TextDisabled("This page has no widgets yet.");
            return;
        }

        // Only show settings for a widget the user actually selected on the dashboard (or via
        // the widget combo); no implicit first-widget selection.
        if (!page.Controls.Any(control => control.Id == _selectedControlId))
        {
            FormInputs.AddSectionSubHeader("Parameters");
            ImGui.TextDisabled("Select a widget on the dashboard to edit its settings.");
            return;
        }

        var control = page.Controls.First(control => control.Id == _selectedControlId);
        DrawSettingsSection("Widget");
        var comboOpened = BeginFormCombo("Widget", control.Label);
        if (comboOpened)
        {
            foreach (var candidate in page.Controls)
            {
                if (ImGui.Selectable($"{candidate.Label}##{candidate.Id:N}", candidate.Id == _selectedControlId))
                    _selectedControlId = candidate.Id;
            }

            ImGui.EndCombo();
            control = page.Controls.First(candidate => candidate.Id == _selectedControlId);
        }

        ImGui.SameLine();
        if (ImGui.Button("Delete widget"))
        {
            page.Controls.Remove(control);
            _selectedControlId = page.Controls.FirstOrDefault()?.Id ?? Guid.Empty;
            MarkCompositionModified(composition);
            return;
        }

        var label = control.Label;
        var visible = control.Visible;
        var locked = control.Locked;
        if (FormInputs.AddStringInput("Widget label", ref label) && control.Label != label)
        {
            control.Label = label;
            MarkCompositionModified(composition);
        }

        if (FormInputs.AddCheckBox("Visible", ref visible) && control.Visible != visible)
        {
            control.Visible = visible;
            MarkCompositionModified(composition);
        }

        if (FormInputs.AddCheckBox("Locked", ref locked) && control.Locked != locked)
        {
            control.Locked = locked;
            MarkCompositionModified(composition);
        }

        // Selector options live at the control level (not inside the binding panel) so they stay
        // editable before any binding exists - otherwise a fresh Selector could never be fixed.
        if (ControlSurfaceWidgetInfo.TryGet(control.Type, out var optionsInfo) && optionsInfo.UsesOptions)
            DrawSelectorOptions(composition, control, control.Binding);

        if (BeginFormCombo("Widget type", control.Type.ToString()))
        {
            foreach (var type in Enum.GetValues<ControlSurfaceControlType>())
            {
                if (!ImGui.Selectable(type.ToString(), type == control.Type))
                    continue;

                ExecuteLayoutChange(composition, layout, () =>
                {
                    control.Type = type;
                    NormalizeBindingForType(control);
                });
                MarkCompositionModified(composition);
            }

            ImGui.EndCombo();
        }

        DrawPosition(composition, control, page);

        var shape = ControlSurfaceWidgetInfo.TryGet(control.Type, out var widgetInfo)
                        ? widgetInfo.Shape
                        : ControlSurfaceComponentShape.Scalar;

        if (shape == ControlSurfaceComponentShape.None)
        {
            control.Binding = null;
            return;
        }

        if (shape == ControlSurfaceComponentShape.Texture)
        {
            if (control.Type == ControlSurfaceControlType.Viewer)
                DrawViewerBindingPicker(composition, control, selectedNode);
            else
                DrawTextureBindingPicker(composition, control, selectedNode);
            return;
        }

        if (shape == ControlSurfaceComponentShape.FixedSlots)
        {
            DrawChannels(composition, control, selectedInputs);
            return;
        }

        if (shape == ControlSurfaceComponentShape.Gradient)
        {
            DrawGradientBindingPicker(composition, control, selectedNode);
            return;
        }

        if (shape == ControlSurfaceComponentShape.ChannelList)
        {
            // Channel-list widgets (Pads, MultiSlider, StepSequencer, ...) bind per channel;
            // a scalar binding picker above the channel list would be wrong.
            DrawChannels(composition, control, selectedInputs);
            return;
        }

        DrawBindingPicker(composition, control, selectedNode, selectedInputs);
        if (control.Type == ControlSurfaceControlType.XYPad)
            return;

        if (control.Binding is not { } binding)
        {
            ImGui.TextDisabled("Bind this widget to a scalar float input in the selected graph node.");
            return;
        }

        DrawSettingsSection("Binding");
        ImGui.TextDisabled(GetBindingName(composition, binding));

        DrawBindingMode(composition, control, binding);
        DrawTakeoverMode(composition, binding);
        DrawResponseCurve(composition, "Response curve", binding);
        DrawInvertToggle(composition, "Invert value", binding);

        var minimum = binding.Minimum;
        if (FormInputs.AddFloat("Minimum", ref minimum))
        {
            binding.Minimum = minimum;
            MarkCompositionModified(composition);
        }

        var maximum = binding.Maximum;
        if (FormInputs.AddFloat("Maximum", ref maximum))
        {
            binding.Maximum = maximum;
            MarkCompositionModified(composition);
        }

        var step = binding.Step;
        if (FormInputs.AddFloat("Step (0 = continuous)", ref step, min: 0))
        {
            binding.Step = Math.Max(0, step);
            MarkCompositionModified(composition);
        }

        DrawOscOutputAddress(composition, "OSC feedback address", binding);
    }

    private static IPEndPoint? ResolveOscOutputTarget()
    {
        var port = UserSettings.Config.ControlSurfaceOscOutputPort;
        if (port is < 1 or > 65535)
            return null;

        var host = UserSettings.Config.ControlSurfaceOscOutputHost;
        if (string.IsNullOrWhiteSpace(host))
            host = IPAddress.Loopback.ToString();

        // IP literals only: a control surface must not block the editor thread on DNS resolution.
        return IPAddress.TryParse(host, out var address) ? new IPEndPoint(address, port) : null;
    }

    private static void DrawOscOutputAddress(Instance composition,
                                             string label,
                                             ControlSurfaceBinding binding)
    {
        var address = binding.OscOutputAddress ?? "";
        if (!FormInputs.AddStringInput(label, ref address, placeHolder: "e.g. /tixl/value"))
            return;

        binding.OscOutputAddress = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
        MarkCompositionModified(composition);
    }

    private static void DrawSelectorOptions(Instance composition,
                                            ControlSurfaceControl control,
                                            ControlSurfaceBinding? binding)
    {
        control.Options ??= [];
        ImGui.Separator();
        ImGui.Text("Selector options");
        var removeIndex = -1;
        for (var index = 0; index < control.Options.Count; index++)
        {
            var option = control.Options[index];
            ImGui.PushID(index);
            var label = option.Label;
            if (FormInputs.AddStringInput("Label", ref label))
            {
                option.Label = label;
                MarkCompositionModified(composition);
            }

            var value = option.Value;
            if (FormInputs.AddFloat("Value", ref value))
            {
                option.Value = value;
                MarkCompositionModified(composition);
            }

            if (ImGui.SmallButton("Remove option"))
                removeIndex = index;
            ImGui.PopID();
        }

        if (removeIndex >= 0)
        {
            control.Options.RemoveAt(removeIndex);
            MarkCompositionModified(composition);
        }

        if (ImGui.Button("Add selector option"))
        {
            control.Options.Add(new ControlSurfaceSelectorOption
            {
                Label = $"Option {control.Options.Count + 1}",
                Value = binding != null ? binding.Minimum + (binding.Maximum - binding.Minimum) * 0.5f : 0,
            });
            MarkCompositionModified(composition);
        }
    }

    private void DrawPosition(Instance composition, ControlSurfaceControl control, ControlSurfacePage page)
    {
        DrawSettingsSection("Placement");
        var freePlacement = control.Bounds != null;
        if (FormInputs.AddCheckBox("Free placement", ref freePlacement))
        {
            if (freePlacement)
            {
                // Seed from the grid cell so the widget does not jump when the mode is switched.
                control.Bounds = new ControlSurfaceBounds
                                     {
                                         X = page.GridColumns > 0 ? control.X / (float)page.GridColumns : 0,
                                         Y = page.GridRows > 0 ? control.Y / (float)page.GridRows : 0,
                                         Width = page.GridColumns > 0 ? control.Width / (float)page.GridColumns : 0.25f,
                                         Height = page.GridRows > 0 ? control.Height / (float)page.GridRows : 0.2f,
                                     };
                ClampBounds(control.Bounds);
            }
            else
            {
                control.Bounds = null;
            }

            MarkCompositionModified(composition);
        }

        if (control.Bounds is { } bounds)
        {
            ImGui.TextDisabled("Percentages of the page, so the layout adapts to the browser size.");
            var x = bounds.X * 100f;
            if (FormInputs.AddFloat("X %", ref x, 0, 100, clampMin: true, clampMax: true))
            {
                bounds.X = x / 100f;
                ClampBounds(bounds);
                MarkCompositionModified(composition);
            }

            var y = bounds.Y * 100f;
            if (FormInputs.AddFloat("Y %", ref y, 0, 100, clampMin: true, clampMax: true))
            {
                bounds.Y = y / 100f;
                ClampBounds(bounds);
                MarkCompositionModified(composition);
            }

            var width = bounds.Width * 100f;
            if (FormInputs.AddFloat("W %", ref width, 1, 100, clampMin: true, clampMax: true))
            {
                bounds.Width = width / 100f;
                ClampBounds(bounds);
                MarkCompositionModified(composition);
            }

            var height = bounds.Height * 100f;
            if (FormInputs.AddFloat("H %", ref height, 1, 100, clampMin: true, clampMax: true))
            {
                bounds.Height = height / 100f;
                ClampBounds(bounds);
                MarkCompositionModified(composition);
            }

            return;
        }

        DrawGridPosition(composition, control, page);
    }

    private static void ClampBounds(ControlSurfaceBounds bounds)
    {
        ControlSurfaceCanvasGeometry.Clamp(bounds);
    }

    private void DrawGridPosition(Instance composition, ControlSurfaceControl control, ControlSurfacePage page)
    {
        var x = control.X;
        if (FormInputs.AddInt("X", ref x, 0, ControlSurfaceLayoutValidator.MaximumGridSize - 1))
        {
            control.X = x;
            MarkCompositionModified(composition);
        }

        var y = control.Y;
        if (FormInputs.AddInt("Y", ref y, 0, ControlSurfaceLayoutValidator.MaximumGridSize - 1))
        {
            control.Y = y;
            MarkCompositionModified(composition);
        }

        var width = control.Width;
        if (FormInputs.AddInt("Width", ref width, 1, ControlSurfaceLayoutValidator.MaximumGridSize))
        {
            control.Width = width;
            MarkCompositionModified(composition);
        }

        var height = control.Height;
        if (FormInputs.AddInt("Height", ref height, 1, ControlSurfaceLayoutValidator.MaximumGridSize))
        {
            control.Height = height;
            MarkCompositionModified(composition);
        }

        // Keep the widget inside the current page when the grid is resized.
        control.X = Math.Min(control.X, Math.Max(0, page.GridColumns - control.Width));
        control.Y = Math.Min(control.Y, Math.Max(0, page.GridRows - control.Height));
    }

    /// <summary>
    /// Arms targeted learn for one widget slot: the next parameter the user changes in the graph
    /// is bound to this slot instead of creating a new widget.
    /// </summary>
    private void DrawLearnSlotButton(ControlSurfaceControl control, ControlSurfaceAxis axis, int channelIndex, string idSuffix)
    {
        var armed = _learnArmed
                    && _learnTarget is { } target
                    && target.ControlId == control.Id
                    && target.Axis == axis
                    && target.ChannelIndex == channelIndex;
        var label = armed ? $"Learning...{idSuffix}" : $"Learn{idSuffix}";
        if (ImGui.SmallButton(label))
        {
            _learnArmed = true;
            _learnTarget = new LearnTarget(control.Id, axis, channelIndex);
            _status = "Learning: change any parameter in the graph to bind it to this widget.";
        }

        if (ImGui.IsItemHovered())
            ControlSurfaceNativeWindow.SurfaceTooltip("Arm learn, then change a parameter in the graph to bind it to this widget.");
    }

    private void DrawBindingPicker(Instance composition,
                                   ControlSurfaceControl control,
                                   Instance? selectedNode,
                                   IReadOnlyList<FloatInputChoice> inputs)
    {
        if (ControlSurfaceWidgetInfo.TryGet(control.Type, out var pickerInfo)
            && pickerInfo.Shape is ControlSurfaceComponentShape.ChannelList
                                   or ControlSurfaceComponentShape.FixedSlots
                                   or ControlSurfaceComponentShape.None
                                   or ControlSurfaceComponentShape.Texture)
            return;

        if (control.Type == ControlSurfaceControlType.XYPad)
        {
            control.XBinding = DrawAxisBindingPicker(composition, control, "X axis input", ControlSurfaceAxis.X, control.XBinding, inputs);
            control.YBinding = DrawAxisBindingPicker(composition, control, "Y axis input", ControlSurfaceAxis.Y, control.YBinding, inputs);
            return;
        }

        var current = control.Binding == null
                          ? "Choose selected node input…"
                          : GetBindingName(composition, control.Binding);
        if (BeginFormCombo("Input binding", current))
        {
            foreach (var choice in inputs)
            {
                var isSelected = control.Binding is { } binding
                                 && binding.CompositionChildId == choice.ChildId
                                 && binding.InputId == choice.InputId
                                 && binding.ComponentIndex == choice.ComponentIndex;
                if (!ImGui.Selectable($"{choice.Label}##{choice.InputId:N}", isSelected))
                    continue;

                control.Binding ??= new ControlSurfaceBinding();
                control.Binding.CompositionChildId = choice.ChildId;
                control.Binding.InputId = choice.InputId;
                control.Binding.ComponentIndex = choice.ComponentIndex;
                control.Binding.Minimum = MathF.Min(0, choice.Value);
                control.Binding.Maximum = MathF.Max(1, choice.Value);
                NormalizeBindingForType(control);
                MarkCompositionModified(composition);
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        DrawLearnSlotButton(control, ControlSurfaceAxis.Value, -1, "##scalarLearn");

        if (selectedNode == null || inputs.Count == 0)
            ImGui.TextDisabled("Select a graph node with scalar float inputs to bind this widget.");
    }

    /// <summary>
    /// Binding picker for Gradient widgets: lists the selected node's gradient-typed inputs, the
    /// parameters the browser gradient editor writes into.
    /// </summary>
    private void DrawGradientBindingPicker(Instance composition, ControlSurfaceControl control, Instance? selectedNode)
    {
        var current = control.Binding == null
                          ? "Choose selected node input…"
                          : GetBindingName(composition, control.Binding);
        if (BeginFormCombo("Input binding", current))
        {
            if (selectedNode == null)
            {
                ImGui.TextDisabled("Select a graph node with gradient parameters to bind this widget.");
                ImGui.EndCombo();
                return;
            }

            var gradientInputs = selectedNode.SymbolChild.Inputs.Values
                                               .Where(input => input.Value is InputValue<T3.Core.DataTypes.Gradient>)
                                               .OrderBy(input => input.Name, StringComparer.Ordinal);

            foreach (var input in gradientInputs)
            {
                var isBound = control.Binding is { } bound
                              && bound.CompositionChildId == selectedNode.SymbolChildId
                              && bound.InputId == input.Id;
                if (!ImGui.Selectable($"{selectedNode.SymbolChild.ReadableName} / {input.Name}##grad{input.Id:N}", isBound))
                    continue;

                control.Binding ??= new ControlSurfaceBinding();
                control.Binding.CompositionChildId = selectedNode.SymbolChildId;
                control.Binding.InputId = input.Id;
                control.Binding.Mode = ControlSurfaceBindingMode.Continuous;
                MarkCompositionModified(composition);
            }

            ImGui.EndCombo();
        }

        if (selectedNode == null)
            ImGui.TextDisabled("Select a graph node with gradient parameters to bind this widget.");
    }

    private void DrawTextureBindingPicker(Instance composition, ControlSurfaceControl control, Instance? selectedNode)
    {
        var current = control.Binding == null
                          ? "Choose selected node input…"
                          : GetBindingName(composition, control.Binding);
        if (BeginFormCombo("Input binding", current))
        {
            if (selectedNode == null)
            {
                ImGui.TextDisabled("Select a graph node with texture inputs to bind this widget.");
                ImGui.EndCombo();
                return;
            }

            var textureInputs = selectedNode.SymbolChild.Inputs.Values
                                               .Where(input => input.Value is InputValue<T3.Core.DataTypes.Texture2D>)
                                               .OrderBy(input => input.Name, StringComparer.Ordinal);

            foreach (var input in textureInputs)
            {
                var isBound = control.Binding is { } bound
                              && bound.CompositionChildId == selectedNode.SymbolChildId
                              && bound.InputId == input.Id;
                if (!ImGui.Selectable($"{selectedNode.SymbolChild.ReadableName} / {input.Name}##tex{input.Id:N}", isBound))
                    continue;

                control.Binding ??= new ControlSurfaceBinding();
                control.Binding.CompositionChildId = selectedNode.SymbolChildId;
                control.Binding.InputId = input.Id;
                control.Binding.Mode = ControlSurfaceBindingMode.ReadOnly;
                MarkCompositionModified(composition);
            }

            ImGui.EndCombo();
        }

        if (selectedNode == null)
            ImGui.TextDisabled("Select a graph node with texture inputs to bind this widget.");
    }

    /// <summary>
    /// Binding picker for Viewer widgets: lists the selected node's texture OUTPUTS — a viewer is
    /// bound to what the operator renders, not to one of its inputs.
    /// </summary>
    private void DrawViewerBindingPicker(Instance composition, ControlSurfaceControl control, Instance? selectedNode)
    {
        var current = control.Binding == null
                          ? "Choose selected node output…"
                          : GetBindingName(composition, control.Binding);
        if (BeginFormCombo("Output binding", current))
        {
            if (selectedNode == null)
            {
                ImGui.TextDisabled("Select a graph operator that renders a texture output to view it here.");
                ImGui.EndCombo();
                return;
            }

            var textureOutputs = selectedNode.Symbol.OutputDefinitions
                                              .Where(definition => selectedNode.Outputs.FirstOrDefault(slot => slot.Id == definition.Id) is Slot<T3.Core.DataTypes.Texture2D>)
                                              .OrderBy(definition => definition.Name, StringComparer.Ordinal);

            foreach (var definition in textureOutputs)
            {
                var isBound = control.Binding is { } bound
                              && bound.CompositionChildId == selectedNode.SymbolChildId
                              && bound.InputId == definition.Id;
                if (!ImGui.Selectable($"{selectedNode.SymbolChild.ReadableName} / {definition.Name}##view{definition.Id:N}", isBound))
                    continue;

                control.Binding ??= new ControlSurfaceBinding();
                control.Binding.CompositionChildId = selectedNode.SymbolChildId;
                control.Binding.InputId = definition.Id;
                control.Binding.Mode = ControlSurfaceBindingMode.ReadOnly;
                MarkCompositionModified(composition);
            }

            ImGui.EndCombo();
        }

        if (selectedNode == null)
            ImGui.TextDisabled("Select a graph operator that renders a texture output to view it here.");
    }

    private ControlSurfaceBinding? DrawAxisBindingPicker(Instance composition,
                                                         ControlSurfaceControl control,
                                                         string label,
                                                         ControlSurfaceAxis axis,
                                                         ControlSurfaceBinding? currentBinding,
                                                         IReadOnlyList<FloatInputChoice> inputs)
    {
        var current = currentBinding == null ? "Choose selected node input…" : GetBindingName(composition, currentBinding);
        if (BeginFormCombo(label, current))
        {
            foreach (var choice in inputs)
            {
                var isSelected = currentBinding is { } binding
                                 && binding.CompositionChildId == choice.ChildId
                                 && binding.InputId == choice.InputId
                                 && binding.ComponentIndex == choice.ComponentIndex;
                if (!ImGui.Selectable($"{choice.Label}##{label}_{choice.InputId:N}", isSelected))
                    continue;

                currentBinding ??= new ControlSurfaceBinding
                {
                    Mode = ControlSurfaceBindingMode.Continuous,
                    Minimum = MathF.Min(0, choice.Value),
                    Maximum = MathF.Max(1, choice.Value),
                };
                currentBinding.CompositionChildId = choice.ChildId;
                currentBinding.InputId = choice.InputId;
                currentBinding.ComponentIndex = choice.ComponentIndex;
                MarkCompositionModified(composition);
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        DrawLearnSlotButton(control, axis, -1, $"##learn{axis}");

        if (currentBinding is not { } axisBinding)
        {
            if (inputs.Count == 0)
                ImGui.TextDisabled("Select a node with scalar float inputs.");
            return currentBinding;
        }

        // The per-axis settings repeat for X and Y. Group them in one collapsed block per
        // axis with short field labels - the old "X axis input response curve" style labels
        // overflowed the label column and collided with the value widgets beside them.
        // PushID keeps the shared short labels' IDs distinct between the two axes.
        var axisName = axis == ControlSurfaceAxis.X ? "X axis" : "Y axis";
        if (!ImGui.TreeNode(axisName))
            return currentBinding;

        ImGui.PushID(axis.ToString());
        ImGui.Text($"Binding: {GetBindingName(composition, axisBinding)}");
        DrawResponseCurve(composition, "Response curve", axisBinding);
        DrawInvertToggle(composition, "Invert", axisBinding);
        var mode = axisBinding.Mode;
        if (BeginFormCombo("Mode", mode.ToString()))
        {
            foreach (var candidate in new[] { ControlSurfaceBindingMode.Continuous, ControlSurfaceBindingMode.ReadOnly })
            {
                if (ImGui.Selectable(candidate.ToString(), candidate == mode))
                {
                    axisBinding.Mode = candidate;
                    MarkCompositionModified(composition);
                }
            }

            ImGui.EndCombo();
        }

        DrawTakeoverMode(composition, axisBinding);

        var minimum = axisBinding.Minimum;
        if (FormInputs.AddFloat("Minimum", ref minimum))
        {
            axisBinding.Minimum = minimum;
            MarkCompositionModified(composition);
        }

        var maximum = axisBinding.Maximum;
        if (FormInputs.AddFloat("Maximum", ref maximum))
        {
            axisBinding.Maximum = maximum;
            MarkCompositionModified(composition);
        }

        var step = axisBinding.Step;
        if (FormInputs.AddFloat("Step (0 = cont.)", ref step, 0, clampMin: true))
        {
            axisBinding.Step = step;
            MarkCompositionModified(composition);
        }

        DrawOscOutputAddress(composition, "OSC feedback", axisBinding);

        ImGui.PopID();
        ImGui.TreePop();
        return currentBinding;
    }

    private void DrawChannels(Instance composition,
                              ControlSurfaceControl control,
                              IReadOnlyList<FloatInputChoice> inputs)
    {
        DrawSettingsSection($"Channels ({control.Channels.Count})");
        if (control.Type == ControlSurfaceControlType.Pads)
        {
            var columns = control.Columns;
            if (FormInputs.AddInt("Pad columns", ref columns, 1, 32))
            {
                control.Columns = columns;
                MarkCompositionModified(composition);
            }
        }

        if (control.Type == ControlSurfaceControlType.NavigationLink)
        {
            var link = control.Link ?? "";
            if (FormInputs.AddStringInput("Link (page name or URL)", ref link, "http(s) URL opens in the system browser; any other text switches to the page with that name.")
                && control.Link != link)
            {
                control.Link = link;
                MarkCompositionModified(composition);
            }
        }

        if (control.Type == ControlSurfaceControlType.StepSequencer)
        {
            // Always editable - the step count is the widget's core parameter and must not hide
            // behind a graph-node selection. Without a selection the new steps come unbound.
            var steps = control.Channels.Count;
            if (FormInputs.AddInt("Steps", ref steps, 1, ControlSurfaceLayoutValidator.MaximumChannels))
            {
                ResizeSequencerSteps(composition, control, steps, inputs);
                MarkCompositionModified(composition);
            }

            var stepsPerBeat = control.StepsPerBeat;
            if (FormInputs.AddInt("Steps per beat", ref stepsPerBeat, 0, 32)
                && stepsPerBeat != control.StepsPerBeat)
            {
                control.StepsPerBeat = stepsPerBeat;
                MarkCompositionModified(composition);
            }

            var syncToTransport = control.SyncToTransport;
            if (FormInputs.AddCheckBox("Sync playhead to transport", ref syncToTransport,
                                       "Highlights the step the TiXL transport is currently in while operating.")
                && syncToTransport != control.SyncToTransport)
            {
                control.SyncToTransport = syncToTransport;
                MarkCompositionModified(composition);
            }

            if (inputs.Count == 0)
                ImGui.TextDisabled("Select a graph node with float inputs to bind the steps.");
        }

        if (control.Type == ControlSurfaceControlType.LedMatrix)
        {
            var columns = control.Columns;
            if (FormInputs.AddInt("Columns", ref columns, 1, 32))
            {
                control.Columns = columns;
                MarkCompositionModified(composition);
            }
        }

        var removeIndex = -1;
        for (var index = 0; index < control.Channels.Count; index++)
        {
            var channel = control.Channels[index];
            if (channel?.Binding == null)
                continue;

            // Hoisted so the null-guard above sticks: property reads reset nullable flow state.
            var binding = channel.Binding;
            ImGui.PushID(index);
            var title = string.IsNullOrWhiteSpace(channel.Label) ? $"Channel {index + 1}" : channel.Label;
            if (binding.CompositionChildId == Guid.Empty && binding.InputId == Guid.Empty)
                title += " (not bound)";
            if (ImGui.TreeNode($"{title}##channel"))
            {
                var channelLabel = channel.Label;
                if (FormInputs.AddStringInput("Label", ref channelLabel) && channel.Label != channelLabel)
                {
                    channel.Label = channelLabel;
                    MarkCompositionModified(composition);
                }

                DrawChannelBinding(composition, control, index, binding, inputs);
                if (ImGui.Button("Remove channel"))
                    removeIndex = index;
                ImGui.TreePop();
            }

            ImGui.PopID();

            if (removeIndex >= 0)
                break;
        }

        if (removeIndex >= 0)
        {
            control.Channels.RemoveAt(removeIndex);
            MarkCompositionModified(composition);
            return;
        }

        if (inputs.Count == 0)
        {
            ImGui.TextDisabled("Select a graph node with scalar float inputs, then add channels.");
            return;
        }

        if (!BeginFormCombo("Add channel from selected input", "Choose input…"))
            return;

        foreach (var choice in inputs)
        {
            // A step sequencer may point several steps at the same input (step-grid semantics);
            // every other channel-list widget keeps the one-binding-per-input rule.
            var alreadyBound = control.Type != ControlSurfaceControlType.StepSequencer
                               && control.Channels.Any(channel => channel?.Binding != null
                                                                  && channel.Binding.CompositionChildId == choice.ChildId
                                                                  && channel.Binding.InputId == choice.InputId);
            if (alreadyBound || !ImGui.Selectable(choice.Label))
                continue;

            if (control.Channels.Count >= ControlSurfaceLayoutValidator.MaximumChannels)
                break;

            control.Channels.Add(new ControlSurfaceChannel
            {
                Label = choice.Label[(choice.Label.LastIndexOf('/') + 1)..].Trim(),
                Binding = new ControlSurfaceBinding
                {
                    CompositionChildId = choice.ChildId,
                    InputId = choice.InputId,
                    Mode = GetCompatibleModes(control.Type)[0],
                    Minimum = MathF.Min(0, choice.Value),
                    Maximum = MathF.Max(1, choice.Value),
                },
            });
            MarkCompositionModified(composition);
        }

        ImGui.EndCombo();
    }

    /// <summary>
    /// Resizes the step sequencer's channel list. New steps bind to the selected node's float
    /// inputs, cycling when there are fewer inputs than steps, so any step count is usable
    /// immediately. The validator requires every channel to carry a binding and a unique label.
    /// </summary>
    private void ResizeSequencerSteps(Instance composition,
                                      ControlSurfaceControl control,
                                      int stepCount,
                                      IReadOnlyList<FloatInputChoice> inputs)
    {
        var channels = control.Channels;
        while (channels.Count > stepCount)
            channels.RemoveAt(channels.Count - 1);

        for (var index = channels.Count; index < stepCount; index++)
        {
            if (inputs.Count == 0)
            {
                // No selection to cycle-bind: add placeholder steps the user can bind later.
                channels.Add(new ControlSurfaceChannel
                             {
                                 Label = $"Step {index + 1}",
                                 Binding = new ControlSurfaceBinding(),
                             });
                continue;
            }

            var choice = inputs[index % inputs.Count];
            channels.Add(new ControlSurfaceChannel
                         {
                             Label = $"Step {index + 1}",
                             Binding = new ControlSurfaceBinding
                                       {
                                           CompositionChildId = choice.ChildId,
                                           InputId = choice.InputId,
                                           Mode = ControlSurfaceBindingMode.Continuous,
                                           Minimum = 0,
                                           Maximum = 1,
                                       },
                         });
        }
    }

    private void DrawChannelBinding(Instance composition,
                                    ControlSurfaceControl control,
                                    int channelIndex,
                                    ControlSurfaceBinding binding,
                                    IReadOnlyList<FloatInputChoice> inputs)
    {
        if (BeginFormCombo("Input", GetBindingName(composition, binding)))
        {
            foreach (var choice in inputs)
            {
                var isSelected = binding.CompositionChildId == choice.ChildId && binding.InputId == choice.InputId;
                if (!ImGui.Selectable(choice.Label, isSelected))
                    continue;

                binding.CompositionChildId = choice.ChildId;
                binding.InputId = choice.InputId;
                binding.Minimum = MathF.Min(0, choice.Value);
                binding.Maximum = MathF.Max(1, choice.Value);
                NormalizeChannelMode(control.Type, binding);
                MarkCompositionModified(composition);
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        DrawLearnSlotButton(control, ControlSurfaceAxis.Value, channelIndex, "##channelLearn");

        var modes = GetCompatibleModes(control.Type);
        var mode = binding.Mode;
        if (BeginFormCombo("Mode", mode.ToString()))
        {
            foreach (var candidate in modes)
            {
                if (ImGui.Selectable(candidate.ToString(), candidate == mode))
                {
                    binding.Mode = candidate;
                    MarkCompositionModified(composition);
                }
            }

            ImGui.EndCombo();
        }

        DrawTakeoverMode(composition, binding);

        DrawResponseCurve(composition, "Response curve", binding);
        DrawInvertToggle(composition, "Invert value", binding);

        var minimum = binding.Minimum;
        if (FormInputs.AddFloat("Minimum", ref minimum))
        {
            binding.Minimum = minimum;
            MarkCompositionModified(composition);
        }

        var maximum = binding.Maximum;
        if (FormInputs.AddFloat("Maximum", ref maximum))
        {
            binding.Maximum = maximum;
            MarkCompositionModified(composition);
        }

        var step = binding.Step;
        if (FormInputs.AddFloat("Step (0 = continuous)", ref step, min: 0))
        {
            binding.Step = Math.Max(0, step);
            MarkCompositionModified(composition);
        }
    }

    private void RefreshLookupCaches()
    {
        _cacheLayout = _layout;
        _controlsById = _layout?.Pages.SelectMany(page => page.Controls)
                          .ToDictionary(control => control.Id) ?? [];
        _inputMappingsById = _layout?.InputMappings.ToDictionary(mapping => mapping.Id) ?? [];
    }

    private static void ExecuteLayoutChange(Instance composition, ControlSurfaceLayout layout, Action mutation)
    {
        UndoRedoStack.AddAndExecute(new ChangeControlSurfaceLayoutCommand(composition, layout, mutation));
    }

    private static void DrawInvertToggle(Instance composition, string label, ControlSurfaceBinding binding)
    {
        var invert = binding.Invert;
        if (FormInputs.AddCheckBox(label, ref invert))
        {
            binding.Invert = invert;
            MarkCompositionModified(composition);
        }
    }

    private static void DrawResponseCurve(Instance composition, string label, ControlSurfaceBinding binding)
    {
        if (!BeginFormCombo(label, binding.Curve.ToString()))
            return;

        foreach (var curve in Enum.GetValues<ControlSurfaceResponseCurve>())
        {
            if (!ImGui.Selectable(curve.ToString(), curve == binding.Curve))
                continue;

            binding.Curve = curve;
            MarkCompositionModified(composition);
        }

        ImGui.EndCombo();
    }

    private static void DrawBindingMode(Instance composition,
                                        ControlSurfaceControl control,
                                        ControlSurfaceBinding binding)
    {
        var modes = GetCompatibleModes(control.Type);
        if (!modes.Contains(binding.Mode))
        {
            binding.Mode = modes[0];
            MarkCompositionModified(composition);
        }

        if (!BeginFormCombo("Binding mode", binding.Mode.ToString()))
            return;

        foreach (var mode in modes)
        {
            if (!ImGui.Selectable(mode.ToString(), mode == binding.Mode))
                continue;

            binding.Mode = mode;
            MarkCompositionModified(composition);
        }

        ImGui.EndCombo();
    }

    /// <summary>
    /// Chooses how a widget claims the parameter: plain latest-write, soft-takeover
    /// (Catch: the fader must cross the live value before it takes control) or Override
    /// (the widget keeps control until released from the Operate context menu).
    /// </summary>
    private static void DrawTakeoverMode(Instance composition, ControlSurfaceBinding binding)
    {
        if (!BeginFormCombo("Takeover", binding.TakeoverMode.ToString()))
            return;

        ControlSurfaceNativeWindow.SurfaceTooltip("Catch: a fader must cross the live value before taking control. Override: the widget keeps control until released.");

        foreach (var mode in Enum.GetValues<ControlSurfaceTakeoverMode>())
        {
            if (!ImGui.Selectable(mode.ToString(), mode == binding.TakeoverMode))
                continue;

            binding.TakeoverMode = mode;
            MarkCompositionModified(composition);
        }

        ImGui.EndCombo();
    }

    private void AddSelectedNodeInputs(Instance composition,
                                       ControlSurfaceLayout layout,
                                       Instance? selectedNode,
                                       IReadOnlyList<FloatInputChoice> inputs)
    {
        if (selectedNode == null || inputs.Count == 0)
        {
            _status = "Select a node with scalar float inputs first.";
            return;
        }

        var existingBindings = layout.Pages.SelectMany(page => page.Controls)
                                  .Where(control => control.Binding != null)
                                  .Select(control => (control.Binding!.CompositionChildId, control.Binding.InputId))
                                  .ToHashSet();
        var added = 0;
        foreach (var choice in inputs)
        {
            if (existingBindings.Contains((choice.ChildId, choice.InputId)))
                continue;

            AddBoundControl(composition, layout, inputs, choice);
            existingBindings.Add((choice.ChildId, choice.InputId));
            added++;
        }

        _status = added == 0 ? "All scalar inputs from this node are already bound." : $"Added {added} fader(s).";
    }

    private void AddBoundControl(Instance composition,
                                 ControlSurfaceLayout layout,
                                 IReadOnlyList<FloatInputChoice> inputs,
                                 FloatInputChoice? requestedChoice = null)
    {
        FloatInputChoice choice;
        if (requestedChoice is { } requested)
        {
            choice = requested;
        }
        else
        {
            if (inputs.Count == 0)
            {
                _status = "Select a graph node with scalar float inputs first.";
                return;
            }

            choice = inputs[0];
        }

        var page = GetSelectedPage(layout) ?? layout.Pages.FirstOrDefault();
        if (page == null)
        {
            page = new ControlSurfacePage();
            layout.Pages.Add(page);
        }

        if (!TryFindPosition(page, 3, 2, out var x, out var y))
        {
            page = new ControlSurfacePage { Name = $"Page {layout.Pages.Count + 1}" };
            layout.Pages.Add(page);
            _selectedPageId = page.Id;
            TryFindPosition(page, 3, 2, out x, out y);
        }

        var control = new ControlSurfaceControl
        {
            Label = choice.Label[(choice.Label.LastIndexOf('/') + 1)..].Trim(),
            Type = ControlSurfaceControlType.Fader,
            X = x,
            Y = y,
            Width = 3,
            Height = 2,
            Binding = new ControlSurfaceBinding
            {
                CompositionChildId = choice.ChildId,
                InputId = choice.InputId,
                Mode = ControlSurfaceBindingMode.Continuous,
                Minimum = MathF.Min(0, choice.Value),
                Maximum = MathF.Max(1, choice.Value),
            },
        };
        page.Controls.Add(control);
        _selectedControlId = control.Id;
        _selectedPageId = page.Id;
        RecentlyAddedControlIds.Add(control.Id);
        MarkCompositionModified(composition);
    }

    private void AddLabel(Instance composition, ControlSurfaceLayout layout)
    {
        var page = GetSelectedPage(layout) ?? layout.Pages.FirstOrDefault();
        if (page == null)
        {
            page = new ControlSurfacePage();
            layout.Pages.Add(page);
        }

        if (!TryFindPosition(page, 3, 2, out var x, out var y))
        {
            page = new ControlSurfacePage { Name = $"Page {layout.Pages.Count + 1}" };
            layout.Pages.Add(page);
            _selectedPageId = page.Id;
            TryFindPosition(page, 3, 2, out x, out y);
        }

        var control = new ControlSurfaceControl
        {
            Label = "Label",
            Type = ControlSurfaceControlType.Label,
            X = x,
            Y = y,
            Width = 3,
            Height = 2,
        };
        page.Controls.Add(control);
        _selectedPageId = page.Id;
        _selectedControlId = control.Id;
        RecentlyAddedControlIds.Add(control.Id);
        MarkCompositionModified(composition);
    }

    private static bool TryFindPosition(ControlSurfacePage page, int width, int height, out int x, out int y)
    {
        return TryFindPosition(page, width, height, page.GridRows, out x, out y);
    }

    private static bool TryFindPosition(ControlSurfacePage page, int width, int height, int rowCount, out int x, out int y)
    {
        for (var candidateY = 0; candidateY + height <= rowCount; candidateY++)
        {
            for (var candidateX = 0; candidateX + width <= page.GridColumns; candidateX++)
            {
                var overlaps = page.Controls.Any(control => candidateX < control.X + control.Width
                                                           && candidateX + width > control.X
                                                           && candidateY < control.Y + control.Height
                                                           && candidateY + height > control.Y);
                if (!overlaps)
                {
                    x = candidateX;
                    y = candidateY;
                    return true;
                }
            }
        }

        x = 0;
        y = 0;
        return false;
    }

    /// <summary>
    /// Finds a slot for a widget by extending the page downwards. A full page must grow
    /// instead of stacking a new widget onto an existing one at the centred fallback spot.
    /// </summary>
    private static bool TryGrowToFit(ControlSurfacePage page, int width, int height, out int x, out int y, out int rows)
    {
        var maximumRows = ControlSurfaceLayoutValidator.MaximumGridSize;
        for (var candidateRows = page.GridRows + 1; candidateRows <= maximumRows; candidateRows++)
        {
            if (TryFindPosition(page, width, height, candidateRows, out x, out y))
            {
                rows = candidateRows;
                return true;
            }
        }

        x = 0;
        y = 0;
        rows = page.GridRows;
        return false;
    }

    /// <summary>Undoable reflow of the page's grid widgets into a tight packed layout.</summary>
    private void ArrangePage(Instance composition, ControlSurfaceLayout layout, ControlSurfacePage page)
    {
        if (page.Controls.Count == 0)
        {
            _status = "Nothing to arrange.";
            return;
        }

        ExecuteLayoutChange(composition, layout, () =>
        {
            // Tidying grids everything: free-placed cards fold back into the grid so the
            // packing can remove overlaps that the free coordinates allowed.
            foreach (var control in page.Controls)
                control.Bounds = null;

            var neededRows = ControlSurfaceGridPacking.Arrange(page.Controls,
                                                               page.GridColumns,
                                                               page.GridRows,
                                                               ControlSurfaceLayoutValidator.MaximumGridSize);
            if (neededRows != page.GridRows)
                page.GridRows = neededRows;
        });

        MarkCompositionModified(composition);
        _status = $"Arranged {page.Controls.Count} widgets.";
    }

    private static ControlSurfaceLayout CreateLayout(string name)
    {
        return new ControlSurfaceLayout
        {
            Name = name,
            Pages = [new ControlSurfacePage { Name = "Performance" }],
        };
    }

    private static CompositionSettings GetOrCreateSettings(Instance composition)
    {
        return composition.Symbol.CompositionSettings ??= new CompositionSettings();
    }

    private static void MarkCompositionModified(Instance composition)
    {
        composition.Symbol.GetSymbolUi().FlagAsModified();
    }

    private ControlSurfacePage? GetSelectedPage(ControlSurfaceLayout layout)
    {
        return layout.Pages.FirstOrDefault(page => page.Id == _selectedPageId);
    }

    private static List<FloatInputChoice> GetSelectedFloatInputs(Instance? selectedNode)
    {
        if (selectedNode == null)
            return [];

        var choices = new List<FloatInputChoice>();
        var child = selectedNode.SymbolChild;
        foreach (var input in child.Inputs.Values
                                       .Where(input => input.Value is InputValue<float> or InputValue<Vector2> or InputValue<Vector3> or InputValue<Vector4>)
                                       .OrderBy(input => input.Name, StringComparer.Ordinal))
        {
            switch (input.Value)
            {
                case InputValue<float> { Value: var scalar }:
                    if (float.IsFinite(scalar))
                        choices.Add(new FloatInputChoice(selectedNode.SymbolChildId, input.Id, $"{child.ReadableName} / {input.Name}", scalar));
                    break;
                case InputValue<Vector2> { Value: var vector2 }:
                    AppendComponentChoices(choices, selectedNode.SymbolChildId, input, child.ReadableName, vector2.X, vector2.Y);
                    break;
                case InputValue<Vector3> { Value: var vector3 }:
                    AppendComponentChoices(choices, selectedNode.SymbolChildId, input, child.ReadableName, vector3.X, vector3.Y, vector3.Z);
                    break;
                case InputValue<Vector4> { Value: var vector4 }:
                    AppendComponentChoices(choices, selectedNode.SymbolChildId, input, child.ReadableName, vector4.X, vector4.Y, vector4.Z, vector4.W);
                    break;
            }
        }

        return choices;
    }

    /// <summary>Expands one vector input into per-component picker entries so widgets can bind X/Y/Z/W individually.</summary>
    private static void AppendComponentChoices(List<FloatInputChoice> choices,
                                               Guid childId,
                                               Symbol.Child.Input input,
                                               string readableName,
                                               params float[] components)
    {
        for (var index = 0; index < components.Length; index++)
        {
            if (!float.IsFinite(components[index]))
                continue;

            choices.Add(new FloatInputChoice(childId,
                                             input.Id,
                                             $"{readableName} / {input.Name} / {"XYZW"[index]}",
                                             components[index],
                                             index));
        }
    }

    private static string GetBindingName(Instance composition, ControlSurfaceBinding binding)
    {
        if (composition.Symbol.Children.TryGetValue(binding.CompositionChildId, out var child)
            && child.Inputs.TryGetValue(binding.InputId, out var input))
        {
            return binding.ComponentIndex >= 0
                       ? $"{child.ReadableName} / {input.Name} / {"XYZW"[binding.ComponentIndex]}"
                       : $"{child.ReadableName} / {input.Name}";
        }

        return "Missing composition input";
    }

    private static IReadOnlyList<ControlSurfaceBindingMode> GetCompatibleModes(ControlSurfaceControlType type)
    {
        return ControlSurfaceWidgetInfo.TryGet(type, out var info)
                   ? info.AllowedModes
                   : [ControlSurfaceBindingMode.ReadOnly];
    }

    private static void NormalizeChannelMode(ControlSurfaceControlType type, ControlSurfaceBinding binding)
    {
        var compatible = GetCompatibleModes(type);
        if (!compatible.Contains(binding.Mode))
            binding.Mode = compatible[0];
    }

    private static void NormalizeBindingForType(ControlSurfaceControl control)
    {
        control.Options ??= [];
        if (!ControlSurfaceWidgetInfo.TryGet(control.Type, out var widgetInfo) || !widgetInfo.UsesOptions)
            control.Options.Clear();

        // Display-only widgets carry no values at all.
        if (widgetInfo is { Shape: ControlSurfaceComponentShape.None })
        {
            control.Binding = null;
            control.XBinding = null;
            control.YBinding = null;
            control.Channels.Clear();
            return;
        }

        if (control.Type == ControlSurfaceControlType.XYPad)
        {
            if (control.Binding != null)
                control.XBinding ??= control.Binding;
            control.Binding = null;
            control.Channels.Clear();
            return;
        }

        if (widgetInfo is { Shape: ControlSurfaceComponentShape.ChannelList })
        {
            var previousBinding = control.Binding ?? control.XBinding ?? control.YBinding;
            control.Binding = null;
            control.XBinding = null;
            control.YBinding = null;

            if (control.Channels.Count == 0 && previousBinding != null)
            {
                control.Channels.Add(new ControlSurfaceChannel
                {
                    Label = "Channel 1",
                    Binding = previousBinding,
                });
            }

            foreach (var channel in control.Channels)
            {
                if (channel?.Binding != null)
                    NormalizeChannelMode(control.Type, channel.Binding);
            }

            return;
        }

        if (widgetInfo is { Shape: ControlSurfaceComponentShape.FixedSlots })
        {
            var previousBinding = control.Binding ?? control.XBinding ?? control.YBinding;
            control.Binding = null;
            control.XBinding = null;
            control.YBinding = null;

            // Slot widgets always carry a full set of channels, and every channel needs a real
            // binding (the dashboard server dereferences it), so the migrated binding seeds the
            // first slot and missing slots get editable copies or neutral placeholders.
            if (control.Channels.Count == 0 && previousBinding != null)
            {
                control.Channels.Add(new ControlSurfaceChannel
                {
                    Label = SlotLabelFor(widgetInfo, 0),
                    Binding = previousBinding,
                });
            }

            while (control.Channels.Count < widgetInfo.DefaultComponents)
            {
                var slotIndex = control.Channels.Count;
                control.Channels.Add(new ControlSurfaceChannel
                {
                    Label = SlotLabelFor(widgetInfo, slotIndex),
                    Binding = CloneBindingForSlot(control.Channels.Count > 0 ? control.Channels[0].Binding : null),
                });
            }

            foreach (var channel in control.Channels)
            {
                if (channel?.Binding != null)
                    NormalizeChannelMode(control.Type, channel.Binding);
            }

            return;
        }

        control.Channels.Clear();

        if (control.XBinding != null || control.YBinding != null)
        {
            control.Binding ??= control.XBinding ?? control.YBinding;
            control.XBinding = null;
            control.YBinding = null;
        }

        if (control.Binding == null)
            return;

        if (control.Type == ControlSurfaceControlType.Selector && control.Options.Count == 0)
        {
            control.Options.Add(new ControlSurfaceSelectorOption
            {
                Label = "Low",
                Value = control.Binding.Minimum,
            });
            if (control.Binding.Maximum != control.Binding.Minimum)
            {
                control.Options.Add(new ControlSurfaceSelectorOption
                {
                    Label = "High",
                    Value = control.Binding.Maximum,
                });
            }
        }

        var compatibleModes = GetCompatibleModes(control.Type);
        if (!compatibleModes.Contains(control.Binding.Mode))
            control.Binding.Mode = compatibleModes[0];
    }

    private static string SlotLabelFor(ControlSurfaceWidgetInfo widgetInfo, int slotIndex)
    {
        if (widgetInfo.SlotLabels is { Length: > 0 } && slotIndex < widgetInfo.SlotLabels.Length)
            return widgetInfo.SlotLabels[slotIndex];

        return slotIndex < FallbackSlotLabels.Length ? FallbackSlotLabels[slotIndex] : $"Slot {slotIndex + 1}";
    }

    private static readonly string[] FallbackSlotLabels = ["X", "Y", "Z", "W"];

    private static ControlSurfaceBinding CloneBindingForSlot(ControlSurfaceBinding? binding)
    {
        if (binding == null)
            return new ControlSurfaceBinding();

        return new ControlSurfaceBinding
        {
            CompositionChildId = binding.CompositionChildId,
            InputId = binding.InputId,
            Mode = binding.Mode,
            Curve = binding.Curve,
            Minimum = binding.Minimum,
            Maximum = binding.Maximum,
            Step = binding.Step,
            OscOutputAddress = binding.OscOutputAddress,
        };
    }

    /// <summary>Dashboard server state and preferences shared with Settings → Dashboard.</summary>
    internal bool DashboardIsRunning => _server is not null || _serverTransition is not null;

    /// <summary>The surface the window shows, and every surface of the focused composition.</summary>
    internal Guid? DashboardLayoutId => _layout?.Id;
    internal string DashboardLayoutName => _layout?.Name ?? "";
    internal IReadOnlyList<ControlSurfaceLayout> DashboardLayouts =>
        ProjectView.Focused?.CompositionInstance?.Symbol.CompositionSettings?.ControlSurfaces ?? [];

    internal int DashboardPort
    {
        get => _port;
        set => _port = Math.Clamp(value, 1, 65535);
    }

    internal bool DashboardAllowLanClients
    {
        get => _allowLanClients;
        set
        {
            _allowLanClients = value;
            if (!value)
                _accessToken = "";
        }
    }

    internal string DashboardAccessToken => _accessToken;

    internal string DashboardStatus => _status;

    /// <summary>Null when the dashboard can start; otherwise the reason it is blocked.</summary>
    internal string? DashboardStartBlocker
    {
        get
        {
            if (DashboardIsRunning)
                return null;

            var layouts = ProjectView.Focused?.CompositionInstance?.Symbol.CompositionSettings?.ControlSurfaces;
            if (layouts is not { Count: > 0 })
                return "Open a composition with a control surface first.";

            var layout = _layout != null && layouts.Any(candidate => candidate.Id == _layout.Id)
                             ? _layout
                             : layouts[0];
            var issues = ControlSurfaceLayoutValidator.Validate(layout);
            return issues.Count > 0
                       ? "Fix the validation issues in the Control Surfaces window first."
                       : null;
        }
    }

    internal void StartDashboard()
    {
        EnsureLayoutForFocusedComposition();
        StartServer();
    }

    internal void StopDashboard() => StopServer("Dashboard stopped.");

    /// <summary>Debug tooling: switches the surface the window shows (and the dashboard serves).</summary>
    internal bool SelectDashboardLayout(Guid layoutId)
    {
        var layout = ProjectView.Focused?.CompositionInstance?.Symbol.CompositionSettings?.ControlSurfaces
                           ?.FirstOrDefault(candidate => candidate.Id == layoutId);
        if (layout is null)
            return false;

        SelectSurface(layout);
        return true;
    }

    /// <summary>The dashboard serves the layout that the window shows. When the window has not been
    /// drawn yet (Settings started it first), adopt the focused composition's first layout.</summary>
    private void EnsureLayoutForFocusedComposition()
    {
        var layouts = ProjectView.Focused?.CompositionInstance?.Symbol.CompositionSettings?.ControlSurfaces;
        if (layouts is not { Count: > 0 })
            return;

        if (_layout != null && layouts.Any(candidate => candidate.Id == _layout.Id))
            return;

        _layout = layouts[0];
        _selectedLayoutId = _layout.Id;
        _selectedPageId = _layout.Pages.FirstOrDefault()?.Id ?? Guid.Empty;
        _selectedControlId = Guid.Empty;
        RefreshLookupCaches();
    }

    // Layout editing stays available while the web dashboard runs: the server reads the live
    // layout object and new/renamed widgets simply become addressable after a dashboard reload.

    private readonly record struct FloatInputChoice(Guid ChildId, Guid InputId, string Label, float Value, int ComponentIndex = -1);

    private void StartServer()
    {
        if (_layout is null)
            return;

        var composition = ProjectView.Focused?.CompositionInstance;
        if (composition is null
            || composition.Symbol.CompositionSettings?.ControlSurfaces.Any(layout => layout.Id == _layout.Id) != true)
        {
            _status = "Focus the composition that owns this control surface before starting the dashboard.";
            return;
        }

        // Token policy (Settings → Dashboard): None = open dashboard, Generated = 6-digit pairing
        // code (no leading-zero ambiguity when typed into a phone), Custom = a user-set password.
        var tokenMode = UserSettings.Config.ControlSurfaceTokenMode;
        if (!_allowLanClients || tokenMode == "None")
        {
            _accessToken = "";
        }
        else if (tokenMode == "Custom")
        {
            _accessToken = UserSettings.Config.ControlSurfaceCustomToken?.Trim() ?? "";
            if (_accessToken.Length < 6)
            {
                _accessToken = "";
                _status = "Set a dashboard password of at least 6 characters in Settings → Dashboard first.";
                return;
            }
        }
        else
        {
            _accessToken = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        }

        _pendingChanges.Clear();
        _targetCompositionId = composition.Symbol.Id;
        _targetLayoutId = _layout.Id;
        _oscInputPort = Math.Clamp(UserSettings.Config.ControlSurfaceOscInputPort, 1, 65535);
        RefreshLookupCaches();
        var options = new ControlSurfaceWebServerOptions
        {
            BindAddress = _allowLanClients ? IPAddress.Any : IPAddress.Loopback,
            Port = _port,
            AccessToken = _allowLanClients && _accessToken.Length > 0 ? _accessToken : null,
            OscOutputTarget = ResolveOscOutputTarget(),
            RealtimeTransport = UserSettings.Config.ControlSurfaceUseWebRtc ? _realtimeTransport ??= new DashboardRtcTransport() : null,
            LayoutModified = () => MarkCompositionModified(composition),
        };

        try
        {
            if (_layout.InputMappings.Count > 0)
            {
                var router = new ControlSurfaceInputRouter(_layout,
                                                           change => _pendingChanges[(change.ControlId, change.Axis, change.Channel)] = change);
                router.Start(_oscInputPort);
                _inputRouter = router;
            }

            var server = new ControlSurfaceWebServer(_layout,
                                                     options,
                                                     change => _pendingChanges[(change.ControlId, change.Axis, change.Channel)] = change);
            foreach (var page in _layout.Pages)
            {
                foreach (var control in page.Controls)
                {
                    foreach (var (binding, axis, channel) in GetControlBindings(control))
                    {
                        var value = FindInputValue(composition, binding.CompositionChildId, binding.InputId, binding.ComponentIndex);
                        if (!value.HasValue)
                            continue;

                        if (channel >= 0)
                            server.SetValue(control.Id, channel, value.Value);
                        else
                            server.SetValue(control.Id, axis, value.Value);
                    }
                }
            }

            _server = server;
            // The feedback-mirror dedup cache belongs to the previous server instance: keeping it
            // would suppress the SetGradient seeding of the fresh server (its _gradientValues
            // starts empty), so browser pages loaded after a restart would render default ramps
            // until the gradient next changes.
            _lastFeedbackGradients.Clear();
            _isStopping = false;
            _serverTransition = server.StartAsync();
            _status = _allowLanClients
                          ? (tokenMode == "None" ? "Starting open LAN dashboard (no token)." : "Starting protected LAN dashboard.")
                          : "Starting loopback-only dashboard.";
        }
        catch (Exception exception)
        {
            _inputRouter?.Dispose();
            _inputRouter = null;
            _server = null;
            _status = $"Could not start dashboard: {exception.GetBaseException().Message}";
        }
    }

    private void StopServer(string status)
    {
        var server = _server;
        if (server is null)
            return;

        _pendingChanges.Clear();
        _inputRouter?.Dispose();
        _inputRouter = null;
        ReleaseRealtimeTransport();
        _isStopping = true;
        _status = status;
        _serverTransition = server.StopAsync();
    }

    /// <summary>
    /// Disposes the WebRTC data-channel transport created for the last dashboard session so the
    /// native peer connection and its ICE sockets never outlive the dashboard.
    /// </summary>
    private void ReleaseRealtimeTransport()
    {
        if (_realtimeTransport == null)
            return;

        try
        {
            _realtimeTransport.Dispose();
        }
        catch (Exception exception)
        {
            Log.Debug($"Control-surface realtime transport did not close cleanly: {exception.Message}");
        }
        _realtimeTransport = null;
    }

    private void CompleteServerTransition()
    {
        if (_serverTransition is not { IsCompleted: true } transition)
            return;

        _serverTransition = null;
        if (transition.IsFaulted)
        {
            _inputRouter?.Dispose();
            _inputRouter = null;
            _status = $"Dashboard server error: {transition.Exception?.GetBaseException().Message}";
            _server = null;
        }
        else if (_isStopping)
        {
            _inputRouter?.Dispose();
            _inputRouter = null;
            _server = null;
            _isStopping = false;
        }
        else
        {
            _status = "Dashboard server is running.";
        }
    }

    private void StopIfBindingContextChanged()
    {
        if (_server is not { IsRunning: true } || _isStopping)
            return;

        var composition = ProjectView.Focused?.CompositionInstance;
        var layoutStillExists = composition?.Symbol.CompositionSettings?.ControlSurfaces
                                    .Any(layout => layout.Id == _targetLayoutId) == true;
        if (composition?.Symbol.Id != _targetCompositionId
            || _selectedLayoutId != _targetLayoutId
            || !layoutStillExists)
        {
            StopServer("Dashboard stopped because the focused composition or selected surface changed.");
        }
    }

    /// <summary>
    /// Follows a navigation link: http(s) URLs open in the system browser, any other text switches
    /// to the page with that name.
    /// </summary>
    private void NavigateLink(ControlSurfaceControl control)
    {
        var link = control.Link?.Trim() ?? "";
        if (link.Length == 0)
        {
            _status = "Navigation link has no target.";
            return;
        }

        if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            CoreUi.Instance.OpenWithDefaultApplication(link);
            _status = $"Opened {link}.";
            return;
        }

        var target = _layout?.Pages.FirstOrDefault(page => string.Equals(page.Name, link, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            _status = $"No page named \"{link}\".";
            return;
        }

        _selectedPageId = target.Id;
        _status = $"Switched to page \"{target.Name}\".";
    }

    private void ApplyRemoteChange(ControlSurfaceValueChange change)
    {
        var composition = ProjectView.Focused?.CompositionInstance;
        if (composition is null || composition.Symbol.Id != _targetCompositionId)
        {
            return;
        }

        ControlSurfaceBinding? binding = null;
        var isControl = _controlsById.TryGetValue(change.ControlId, out var control);
        if (!isControl)
        {
            // The caches only refresh on layout-object swaps, but the editor mutates the layout in
            // place (widget add/delete and their undos): a browser that reloads after such a change
            // would find its new widget unaddressable forever. Refresh once and retry before
            // treating the id as unknown.
            RefreshLookupCaches();
            isControl = _controlsById.TryGetValue(change.ControlId, out control);
        }
        if (isControl && control!.Type == ControlSurfaceControlType.NavigationLink)
        {
            // Navigation links carry no binding: a press navigates instead of writing a value.
            if (change.Value > 0.5f)
                NavigateLink(control);
            return;
        }

        if (isControl && control!.Type == ControlSurfaceControlType.FilePicker)
        {
            ApplyRemoteFilePickerChange(control, change);
            return;
        }

        if (isControl && control!.Type == ControlSurfaceControlType.Gradient && change.Text is not null)
        {
            ApplyRemoteGradientChange(control, change);
            return;
        }

        if (isControl)
            binding = change.Channel >= 0
                          ? GetBindingForChannel(control!, change.Channel)
                          : GetBindingForAxis(control!, change.Axis);
        else if (change.Axis == ControlSurfaceAxis.Value
                 && _inputMappingsById.TryGetValue(change.ControlId, out var mapping))
            binding = mapping.TargetBinding;

        if (binding is null
            || binding.Mode == ControlSurfaceBindingMode.ReadOnly
            || binding.CompositionChildId != change.CompositionChildId
            || binding.InputId != change.InputId
            || !composition.Symbol.Children.TryGetValue(change.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(change.InputId, out var input)
            || !IsWritableBindingInput(input.Value, binding.ComponentIndex)
            || !composition.Children.TryGetChildInstance(change.CompositionChildId, out var childInstance, allowCreate: false))
        {
            return;
        }

        _applyingRemoteChange = true;
        try
        {
            var clampedValue = Math.Clamp(change.Value, binding.Minimum, binding.Maximum);

            // Browser writes honor the same soft-takeover rules as the editor surface: Catch holds
            // writes until the movement interval crosses the live value (the slot state carries the
            // drag's previous value, so the browser's request stream forms the intervals). Override
            // has no active-drag notion on the request path and behaves like Latest there.
            if (binding.TakeoverMode != ControlSurfaceTakeoverMode.Latest)
            {
                var slot = GetSlotState((change.ControlId, change.Axis, change.Channel));
                // The documented Catch contract: a drag that starts on the displayed position
                // catches immediately. A slot with no drag history has no displayed position, so
                // the first move competes against the live value itself.
                var previousRaw = slot.HasWidgetValue ? slot.LastWidgetValue : ReadBoundValue(composition, binding);
                var filtered = ControlSurfaceTakeover.FilterWrite(binding.TakeoverMode,
                                                                  caught: false,
                                                                  previousRaw,
                                                                  clampedValue,
                                                                  ReadBoundValue(composition, binding));
                if (filtered is not { } writeValue)
                    return;

                clampedValue = writeValue;
                slot.Caught = true;
                slot.LastWidgetValue = clampedValue;
                slot.HasWidgetValue = true;
            }

            var newValue = binding.ComponentIndex >= 0 && input.Value is not InputValue<float>
                               ? CreateComponentInput(input.Value, binding.ComponentIndex, clampedValue)
                               : new InputValue<float>(clampedValue);
            if (newValue == null)
                return;

            UndoRedoStack.AddAndExecute(new ChangeInputValueCommand(composition.Symbol,
                                                                    change.CompositionChildId,
                                                                    input,
                                                                    newValue,
                                                                    childInstance));
            if (isControl)
            {
                if (change.Channel >= 0)
                    _server?.SetValue(change.ControlId, change.Channel, clampedValue);
                else
                    _server?.SetValue(change.ControlId, change.Axis, clampedValue);
            }
        }
        catch (Exception exception)
        {
            _status = $"Could not apply browser control change: {exception.GetBaseException().Message}";
        }
        finally
        {
            _applyingRemoteChange = false;
        }
    }

    /// <summary>
    /// Applies a browser file-picker text change to the bound string input. The server already
    /// validated ownership, but the editor re-checks the binding identity before writing.
    /// </summary>
    private void ApplyRemoteFilePickerChange(ControlSurfaceControl control, ControlSurfaceValueChange change)
    {
        var binding = control.Binding;
        if (binding is null
            || binding.Mode == ControlSurfaceBindingMode.ReadOnly
            || binding.CompositionChildId != change.CompositionChildId
            || binding.InputId != change.InputId)
        {
            _status = $"File Picker \"{control.Label}\" must be bound to a string parameter first.";
            return;
        }

        ApplyStringToBinding(binding, change.Text ?? string.Empty);
    }

    /// <summary>
    /// Writes a string value to the input a control-surface binding points at (file picker paths).
    /// Undoable like every other bound write; silently ignores non-string inputs.
    /// </summary>
    private void ApplyStringToBinding(ControlSurfaceBinding binding, string text)
    {
        var composition = ProjectView.Focused?.CompositionInstance;
        if (composition is null
            || composition.Symbol.Id != _targetCompositionId
            || string.IsNullOrEmpty(text)
            || !composition.Symbol.Children.TryGetValue(binding.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(binding.InputId, out var input)
            || !composition.Children.TryGetChildInstance(binding.CompositionChildId, out var childInstance, allowCreate: false))
        {
            return;
        }

        if (input.Value is not InputValue<string>)
        {
            _status = $"\"{binding.InputId:B}\" is not a text input - bind the File Picker to a string/path parameter.";
            return;
        }

        _applyingRemoteChange = true;
        try
        {
            UndoRedoStack.AddAndExecute(new ChangeInputValueCommand(composition.Symbol,
                                                                    binding.CompositionChildId,
                                                                    input,
                                                                    new InputValue<string>(text),
                                                                    childInstance));
        }
        catch (Exception exception)
        {
            _status = $"Could not apply file-picker change: {exception.GetBaseException().Message}";
        }
        finally
        {
            _applyingRemoteChange = false;
        }
    }

    /// <summary>
    /// Applies a browser gradient edit to the bound gradient input. The server already validated
    /// ownership, but the editor re-checks the binding identity before writing (undoable).
    /// </summary>
    private void ApplyRemoteGradientChange(ControlSurfaceControl control, ControlSurfaceValueChange change)
    {
        var binding = control.Binding;
        if (binding is null
            || binding.Mode == ControlSurfaceBindingMode.ReadOnly
            || binding.CompositionChildId != change.CompositionChildId
            || binding.InputId != change.InputId)
        {
            _status = $"Gradient \"{control.Label}\" must be bound to a gradient parameter first.";
            return;
        }

        var composition = ProjectView.Focused?.CompositionInstance;
        if (composition is null
            || composition.Symbol.Id != _targetCompositionId
            || !composition.Symbol.Children.TryGetValue(binding.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(binding.InputId, out var input)
            || !composition.Children.TryGetChildInstance(binding.CompositionChildId, out var childInstance, allowCreate: false))
        {
            return;
        }

        if (input.Value is not InputValue<T3.Core.DataTypes.Gradient>)
        {
            _status = $"Gradient \"{control.Label}\" is bound to a non-gradient input - bind it to a gradient parameter.";
            return;
        }

        var gradient = T3.Editor.ControlSurfaces.ControlSurfaceGradients.TryParse(change.Text);
        _applyingRemoteChange = true;
        try
        {
            UndoRedoStack.AddAndExecute(new ChangeInputValueCommand(composition.Symbol,
                                                                    binding.CompositionChildId,
                                                                    input,
                                                                    new InputValue<T3.Core.DataTypes.Gradient>(gradient),
                                                                    childInstance));
        }
        catch (Exception exception)
        {
            _status = $"Could not apply gradient change: {exception.GetBaseException().Message}";
        }
        finally
        {
            _applyingRemoteChange = false;
        }
    }

    /// <summary>
    /// Reads the bound gradient input and serializes it for the browser mirror. False when the
    /// binding is missing or does not point at a gradient input.
    /// </summary>
    private bool TryReadBoundGradientJson(Instance composition, ControlSurfaceBinding binding, out string gradientJson)
    {
        gradientJson = string.Empty;
        if (!composition.Symbol.Children.TryGetValue(binding.CompositionChildId, out var symbolChild)
            || !symbolChild.Inputs.TryGetValue(binding.InputId, out var input)
            || input.Value is not InputValue<T3.Core.DataTypes.Gradient> gradientValue
            || gradientValue.Value == null)
        {
            return false;
        }

        gradientJson = T3.Editor.ControlSurfaces.ControlSurfaceGradients.ToJson(gradientValue.Value);
        return true;
    }

    private void UpdateBrowserFeedback()
    {
        var composition = ProjectView.Focused?.CompositionInstance;
        if (composition is null || composition.Symbol.Id != _targetCompositionId || _layout is null)
            return;

        // Only report actual value changes: pushing every frame would serialize + broadcast the
        // whole state 60x per second and drown the browser in redundant renders.
        foreach (var page in _layout.Pages)
        {
            foreach (var control in page.Controls)
            {
                if (control.Type == ControlSurfaceControlType.Gradient
                    && control.Binding is { } gradientBinding
                    && control.Channels.Count < 2)
                {
                    // Gradient widgets mirror the whole bound gradient instead of scalar values.
                    if (TryReadBoundGradientJson(composition, gradientBinding, out var gradientJson)
                        && (!_lastFeedbackGradients.TryGetValue(control.Id, out var lastGradient)
                            || _lastFeedbackGradients[control.Id] != gradientJson))
                    {
                        _lastFeedbackGradients[control.Id] = gradientJson;
                        _server?.SetGradient(control.Id, gradientJson);
                    }

                    continue;
                }

                foreach (var (binding, axis, channel) in GetControlBindings(control))
                {
                    var value = FindInputValue(composition, binding.CompositionChildId, binding.InputId, binding.ComponentIndex);
                    if (value is not { } current)
                        continue;

                    var key = $"{control.Id}:{axis}:{channel}";
                    if (_lastFeedbackValues.TryGetValue(key, out var lastSent)
                        && MathF.Abs(current - lastSent) < 0.0001f)
                    {
                        continue;
                    }

                    _lastFeedbackValues[key] = current;
                    if (channel >= 0)
                        _server?.SetValue(control.Id, channel, current);
                    else
                        _server?.SetValue(control.Id, axis, current);
                }

                if (control.SyncToTransport
                    && control.Type == ControlSurfaceControlType.StepSequencer
                    && control.Channels.Count > 0)
                {
                    var playback = T3.Core.Animation.Playback.Current;
                    if (playback != null)
                    {
                        var stepsPerBeat = Math.Max(1, control.StepsPerBeat);
                        var beatPosition = playback.TimeInBars * 4.0;
                        var currentStep = (int)Math.Floor(beatPosition * stepsPerBeat);
                        currentStep = ((currentStep % control.Channels.Count) + control.Channels.Count) % control.Channels.Count;
                        _server?.SetPlayheadStep(control.Id, currentStep);
                    }
                }

                UpdateVideoTextureFeed(control);
            }
        }
    }

    /// <summary>
    /// Encodes and pushes the video-texture feed while at least one browser client watches.
    /// The GPU readback runs on this thread, so the pass is throttled to ~20 fps and skipped
    /// entirely when nobody is watching.
    /// </summary>
    private void UpdateVideoTextureFeed(ControlSurfaceControl control)
    {
        if (control.Binding is not { } binding)
            return;

        var isViewer = control.Type == ControlSurfaceControlType.Viewer;
        if (control.Type != ControlSurfaceControlType.VideoTexture && !isViewer)
            return;

        if (!(_server?.HasTextureWatchers(control.Id) ?? false))
        {
            _lastTextureFeed.Remove(control.Id);
            return;
        }

        var composition = ProjectView.Focused?.CompositionInstance;
        T3.Core.DataTypes.Texture2D? texture = null;
        if (composition is not null
            && composition.Children.TryGetChildInstance(binding.CompositionChildId, out var childInstance, allowCreate: false))
        {
            if (isViewer)
            {
                // Viewers are bound to an operator's OUTPUT (the output-view style feed): texture
                // outputs read directly, command outputs render through CommandOutputUi.
                var outputSlot = childInstance.Outputs.FirstOrDefault(output => output.Id == binding.InputId);
                if (outputSlot != null && TryRenderViewerOutput(outputSlot, out var viewerTexture))
                    texture = viewerTexture;
            }
            else if (childInstance.GetInput(binding.InputId) is InputSlot<T3.Core.DataTypes.Texture2D> textureSlot)
            {
                texture = textureSlot.Value;
            }
        }

        if (texture is null)
            return;

        if (_lastTextureFeed.TryGetValue(control.Id, out var last)
            && (DateTime.UtcNow - last).TotalMilliseconds < 50)
            return;

        _lastTextureFeed[control.Id] = DateTime.UtcNow;
        if (ControlSurfaceVideoFeed.TryEncodeFrame(texture, 960, 70, out var jpeg))
            _server?.SetTextureFrame(control.Id, jpeg);
    }

    private static IEnumerable<(ControlSurfaceBinding Binding, ControlSurfaceAxis Axis, int Channel)> GetControlBindings(ControlSurfaceControl control)
    {
        // Channel-bearing shapes (ChannelList and FixedSlots) all keep per-slot bindings in Channels;
        // deriving this from the widget descriptor keeps new widget types automatically covered.
        var shape = ControlSurfaceWidgetInfo.TryGet(control.Type, out var widgetInfo)
                        ? widgetInfo.Shape
                        : ControlSurfaceComponentShape.Scalar;

        if (shape is ControlSurfaceComponentShape.ChannelList or ControlSurfaceComponentShape.FixedSlots
            || (control.Channels.Count > 0 && control.Binding == null))
        {
            for (var channelIndex = 0; channelIndex < control.Channels.Count; channelIndex++)
            {
                var channel = control.Channels[channelIndex];
                if (channel?.Binding != null)
                    yield return (channel.Binding, ControlSurfaceAxis.Value, channelIndex);
            }

            yield break;
        }

        if (control.Type is ControlSurfaceControlType.XYPad or ControlSurfaceControlType.PolarPad)
        {
            if (control.XBinding != null)
                yield return (control.XBinding, ControlSurfaceAxis.X, -1);
            if (control.YBinding != null)
                yield return (control.YBinding, ControlSurfaceAxis.Y, -1);
        }
        else if (control.Binding != null)
        {
            yield return (control.Binding, ControlSurfaceAxis.Value, -1);
        }
    }

    private static ControlSurfaceBinding? GetBindingForChannel(ControlSurfaceControl control, int channel)
    {
        return channel >= 0 && channel < control.Channels.Count
                   ? control.Channels[channel]?.Binding
                   : null;
    }

    private static ControlSurfaceBinding? GetBindingForAxis(ControlSurfaceControl control, ControlSurfaceAxis axis)
    {
        return axis switch
        {
            ControlSurfaceAxis.Value when control.Type != ControlSurfaceControlType.XYPad => control.Binding,
            ControlSurfaceAxis.X when control.Type == ControlSurfaceControlType.XYPad => control.XBinding,
            ControlSurfaceAxis.Y when control.Type == ControlSurfaceControlType.XYPad => control.YBinding,
            _ => null,
        };
    }

    private static float? FindInputValue(Instance composition, Guid childId, Guid inputId, int componentIndex = -1)
    {
        if (!composition.Children.TryGetChildInstance(childId, out var childInstance, allowCreate: false))
            return null;

        var inputSlot = childInstance.GetInput(inputId);
        float value;
        if (inputSlot is InputSlot<float> scalarSlot)
        {
            value = scalarSlot.GetCurrentValue();
        }
        else
        {
            // Vector inputs are bound component by component: X/Y/Z/W pick one channel of
            // the current vector so pads and sliders can drive vector-typed operators.
            value = componentIndex switch
            {
                0 when inputSlot is InputSlot<Vector2> v2 => v2.GetCurrentValue().X,
                1 when inputSlot is InputSlot<Vector2> v2 => v2.GetCurrentValue().Y,
                0 when inputSlot is InputSlot<Vector3> v3 => v3.GetCurrentValue().X,
                1 when inputSlot is InputSlot<Vector3> v3 => v3.GetCurrentValue().Y,
                2 when inputSlot is InputSlot<Vector3> v3 => v3.GetCurrentValue().Z,
                0 when inputSlot is InputSlot<Vector4> v4 => v4.GetCurrentValue().X,
                1 when inputSlot is InputSlot<Vector4> v4 => v4.GetCurrentValue().Y,
                2 when inputSlot is InputSlot<Vector4> v4 => v4.GetCurrentValue().Z,
                3 when inputSlot is InputSlot<Vector4> v4 => v4.GetCurrentValue().W,
                _ => float.NaN,
            };
        }

        return float.IsFinite(value) ? value : null;
    }

    internal static IEnumerable<IPAddress> GetLocalIpv4Addresses()
    {
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up)
                continue;

            foreach (var address in networkInterface.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(address.Address))
                {
                    yield return address.Address;
                }
            }
        }
    }

    private void OnCommandAddedForLearn(ICommand command)
    {
        if (!_learnArmed || command is not ChangeInputValueCommand change || _applyingRemoteChange)
            return;

        try
        {
            var composition = ProjectView.Focused?.CompositionInstance;
            if (composition is null || _layout is null)
            {
                _learnArmed = false;
                _status = "Learn cancelled: no open composition.";
                return;
            }

            if (!SymbolUiRegistry.TryGetSymbolUi(change.CompositionSymbolIdForCollab, out var symbolUi)
                || !symbolUi.Symbol.Children.TryGetValue(change.ChildIdForCollab, out var symbolChild)
                || !symbolChild.Inputs.TryGetValue(change.InputIdForCollab, out var input))
            {
                _learnArmed = false;
                _status = "Learn cancelled: could not resolve the changed parameter.";
                return;
            }

            var currentValue = 0f;
            ControlSurfaceLearnMapper.LearnValueType valueType;
            if (input.Value is InputValue<float> floatValue)
            {
                valueType = ControlSurfaceLearnMapper.LearnValueType.Float;
                currentValue = floatValue.Value;
            }
            else if (input.Value is InputValue<bool>)
            {
                valueType = ControlSurfaceLearnMapper.LearnValueType.Bool;
            }
            else
            {
                _learnArmed = false;
                _status = "Learn cancelled: only float and bool parameters can be mapped.";
                return;
            }

            var plan = ControlSurfaceLearnMapper.Plan(valueType, currentValue, input.Name);
            if (plan is null)
            {
                _learnArmed = false;
                _status = "Learn cancelled: parameter type is not supported.";
                return;
            }

            var binding = new ControlSurfaceBinding
                          {
                              CompositionChildId = change.ChildIdForCollab,
                              InputId = change.InputIdForCollab,
                              Mode = plan.Mode,
                              Minimum = plan.Minimum,
                              Maximum = plan.Maximum,
                          };

            if (_learnTarget is { } target)
            {
                var targetControl = _layout.Pages
                                           .SelectMany(candidate => candidate.Controls)
                                           .FirstOrDefault(control => control.Id == target.ControlId);
                if (targetControl is null)
                {
                    _learnArmed = false;
                    _learnTarget = null;
                    _status = "Learn cancelled: the target widget no longer exists.";
                    return;
                }

                ExecuteLayoutChange(composition, _layout, () =>
                {
                    switch (target.Axis)
                    {
                        case ControlSurfaceAxis.X:
                            targetControl.XBinding = binding;
                            break;
                        case ControlSurfaceAxis.Y:
                            targetControl.YBinding = binding;
                            break;
                        case ControlSurfaceAxis.Value when target.ChannelIndex >= 0
                                                           && target.ChannelIndex < targetControl.Channels.Count
                                                           && targetControl.Channels[target.ChannelIndex] is { } channel:
                            channel.Binding = binding;
                            NormalizeChannelMode(targetControl.Type, binding);
                            break;
                        default:
                            targetControl.Binding = binding;
                            NormalizeBindingForType(targetControl);
                            break;
                    }
                });

                MarkCompositionModified(composition);
                _selectedControlId = targetControl.Id;
                _learnArmed = false;
                _learnTarget = null;
                _status = $"Bound \"{plan.Label}\" to {targetControl.Label}.";
                return;
            }

            ControlSurfaceControl? created = null;
            ControlSurfacePage? createdPage = null;
            ExecuteLayoutChange(composition, _layout, () =>
            {
                var page = GetSelectedPage(_layout) ?? _layout.Pages.FirstOrDefault();
                if (page is null)
                {
                    page = new ControlSurfacePage();
                    _layout.Pages.Add(page);
                }

                if (!TryFindPosition(page, plan.Width, plan.Height, out var x, out var y))
                {
                    page = new ControlSurfacePage { Name = $"Page {_layout.Pages.Count + 1}" };
                    _layout.Pages.Add(page);
                    x = 0;
                    y = 0;
                }

                var control = new ControlSurfaceControl
                                  {
                                      Label = plan.Label,
                                      Type = plan.Type,
                                      X = x,
                                      Y = y,
                                      Width = plan.Width,
                                      Height = plan.Height,
                                      Binding = binding,
                                  };
                page.Controls.Add(control);
                NormalizeBindingForType(control);
                created = control;
                createdPage = page;
            });

            if (created is not { } createdControl || createdPage is not { } learnedPage)
            {
                _learnArmed = false;
                _status = "Learn cancelled: could not create the control.";
                return;
            }

            _selectedPageId = learnedPage.Id;
            _selectedControlId = createdControl.Id;
            RecentlyAddedControlIds.Add(createdControl.Id);
            MarkCompositionModified(composition);

            _learnArmed = false;
            _status = $"Mapped \"{plan.Label}\" to a new {plan.Type} control.";
        }
        catch (Exception exception)
        {
            _learnArmed = false;
            _status = $"Learn failed: {exception.Message}";
        }
    }

    /// <summary>
    /// Where an armed learn binds the next changed parameter. Null means a new widget is created;
    /// otherwise an existing widget slot identified by control id, axis and channel index.
    /// </summary>
    private sealed record LearnTarget(Guid ControlId, ControlSurfaceAxis Axis, int ChannelIndex);

    private bool _learnArmed;
    private LearnTarget? _learnTarget;
    private bool _applyingRemoteChange;
    private readonly ConcurrentDictionary<(Guid ControlId, ControlSurfaceAxis Axis, int Channel), ControlSurfaceValueChange> _pendingChanges = new();

    /// <summary>Last serialized gradient per gradient control, so the browser mirror only pushes real changes.</summary>
    private readonly Dictionary<Guid, string> _lastFeedbackGradients = new();
    private Dictionary<Guid, ControlSurfaceControl> _controlsById = [];
    private Dictionary<Guid, ControlSurfaceInputMapping> _inputMappingsById = [];
    private Guid _canvasDragControlId;
    private bool _canvasResizing;
    private Vector2 _canvasDragStartMouse;
    private ControlSurfaceBounds _canvasDragStartBounds = new();
    private bool _canvasDragMoved;
    private ControlSurfaceControlType? _paletteDragType;
    private bool _searchWidgetOpen;
    private string _searchWidgetString = "";
    private Vector2 _searchWidgetPos;
    private int _searchWidgetSelectedIndex;
    private string _paletteSearch = "";
    private int _paletteTileIndex;
    private ControlSurfaceLayout? _cacheLayout;
    private ControlSurfaceLayout? _layout;
    private ControlSurfaceWebServer? _server;
    private DashboardRtcTransport? _realtimeTransport;
    private ControlSurfaceInputRouter? _inputRouter;
    private bool _midiLearnActive;
    private MidiLearnConsumer? _midiLearnConsumer;
    private Task? _serverTransition;
    private Guid _targetCompositionId;
    private Guid _targetLayoutId;
    private Guid _selectedLayoutId;
    private Guid _selectedPageId;
    private Guid _selectedControlId;
    private Guid _integrationTestLayoutId;
    private string _accessToken = "";
    private string _status = "";
    private int _port = 44100;
    private int _oscInputPort = 9000;
    private bool _allowLanClients;
    private bool _pendingLanRestart;
    private bool _isStopping;
}
