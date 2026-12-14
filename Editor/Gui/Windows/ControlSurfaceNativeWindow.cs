#nullable enable
using System;
using System.Numerics;
using ImGuiNET;
using SDL;
using T3.Editor.App;

namespace T3.Editor.Gui.Windows;

/// <summary>
/// Native detach for the control-surface window: redirects its ImGui draw lists into a second OS
/// window so the surface can live on another screen, and maps that window's pointer events back
/// onto the control-surface window's ImGui rect so the detached surface is fully operable.
/// </summary>
internal static class ControlSurfaceNativeWindow
{
    /// <summary>Set from the Detach pill or the debug hook; consumed on the next drawn frame.</summary>
    internal static bool PendingToggleDetach;

    /// <summary>
    /// True while the pointer is operating the detached window (set from its SDL events, cleared on
    /// main-window events). The source window stays frontmost only then, so the main editor regains
    /// input as soon as the mouse returns to it.
    /// </summary>
    internal static bool KeepFrontmost;

    /// <summary>True while the control-surface draw lists are redirected to the second window.</summary>
    internal static bool IsDetached { get; private set; }

    /// <summary>Native pointer of the control-surface window's draw list, captured each detached frame.</summary>
    internal static IntPtr CapturedDrawListPtr { get; private set; }

    /// <summary>ImGui-space position of the control-surface window (origin of the detached projection).</summary>
    internal static Vector2 CapturedPos { get; private set; }

    /// <summary>ImGui-space size of the control-surface window.</summary>
    internal static Vector2 CapturedSize { get; private set; }

    private const string WindowTitle = "TiXL Control Surface";
    private static AppWindow? _nativeWindow;
    private static readonly List<IntPtr> SubLists = new();

    /// <summary>
    /// Set by the control-surface window while it draws a popup, so the popup (and its child panes)
    /// are captured into the detached surface too. Popups opened from elsewhere must not leak in.
    /// </summary>
    internal static bool RegisterPopups;

    /// <summary>
    /// The draw list a popup's canvas content should go to. Popups opened from the detached
    /// control-surface window must draw into their own (registered) window list — the foreground
    /// list is never routed to the second window. No-op change for every other window.
    /// </summary>
    internal static ImDrawListPtr PopupCanvasList
        => IsDetached && RegisterPopups ? ImGui.GetWindowDrawList() : ImGui.GetForegroundDrawList();

    /// <summary>
    /// Registers the current ImGui draw list (e.g. a BeginChild pane of the control-surface window)
    /// as part of the detached surface. Child lists are captured by pointer so the renderer can
    /// route them exactly, without heuristics that leak other windows' content.
    /// </summary>
    internal static unsafe void RegisterCurrentList()
    {
        if (!IsDetached)
            return;

        SubLists.Add((IntPtr)ImGui.GetWindowDrawList().NativePtr);
    }

    /// <summary>True when the draw list belongs to the control-surface window's subtree.</summary>
    internal static bool IsOwnList(IntPtr listPtr)
        => listPtr == CapturedDrawListPtr || SubLists.Contains(listPtr);

    /// <summary>
    /// A tooltip that also renders when the surface is detached: a tooltip is its own ImGui
    /// window, and the detached renderer only copies draw lists registered with the surface
    /// subtree — so open the tooltip explicitly and register its list there.
    /// </summary>
    internal static void SurfaceTooltip(string text)
    {
        if (!ImGui.IsItemHovered())
            return;

        if (!IsDetached)
        {
            ImGui.SetTooltip(text);
            return;
        }

        ImGui.BeginTooltip();
        RegisterCurrentList();
        ImGui.TextUnformatted(text);
        ImGui.EndTooltip();
    }

    /// <summary>
    /// Live logical (density-scaled) client size of the detached window. The control-surface window
    /// sizes itself to this every detached frame, so the captured surface maps 1:1 onto the second
    /// window instead of being stretched over it.
    /// </summary>
    internal static bool TryGetDetachedLogicalSize(out Vector2 size)
    {
        size = default;
        if (!IsDetached || _nativeWindow == null)
            return false;

        var pixels = _nativeWindow.Size;
        var density = _nativeWindow.PixelDensity;
        if (pixels.X <= 0 || pixels.Y <= 0 || density <= 0)
            return false;

        size = new Vector2(pixels.X / density, pixels.Y / density);
        return true;
    }

    /// <summary>
    /// Raises the detached window to the front (and un-minimizes it) so the user sees the flash on
    /// a freshly quick-added widget instead of adding into an unnoticed second screen.
    /// </summary>
    internal static void RaiseDetachedWindow()
    {
        if (!IsDetached || _nativeWindow == null)
            return;

        _nativeWindow.Raise();
    }

    /// <summary>
    /// Captures the draw-list identity and window rect for the renderer's second pass. Must be called
    /// from inside the control-surface window's DrawContent, while its ImGui window is current. The
    /// pointer matches the ImDrawListPtr.NativePtr entries in the frame's draw data because ImGui
    /// appends directly to the window's own draw list.
    /// </summary>
    internal static unsafe void CaptureFrameInfo()
    {
        SubLists.Clear();
        if (!IsDetached)
        {
            CapturedDrawListPtr = IntPtr.Zero;
            return;
        }

        CapturedDrawListPtr = (IntPtr)ImGui.GetWindowDrawList().NativePtr;
        CapturedPos = ImGui.GetWindowPos();
        CapturedSize = ImGui.GetWindowSize();
    }

    /// <summary>True when the renderer has a captured list to render into the second window.</summary>
    internal static bool HasCapturedFrame => IsDetached && CapturedDrawListPtr != IntPtr.Zero && _nativeWindow != null;

    /// <summary>
    /// Toggles the detached window. Must run on the main thread; window-creation callers go through
    /// <see cref="PendingToggleDetach"/> consumed by the control-surface window's next frame.
    /// </summary>
    internal static bool TryToggleDetach(out string error)
    {
        error = "";
        if (!IsDetached)
        {
            var size = ControlSurfaceWindow.LastWindowSize;
            var width = Math.Clamp((int)size.X, 480, 1920);
            var height = Math.Clamp((int)size.Y, 320, 1200);
            try
            {
                _nativeWindow = ProgramWindows.CreateOutputWindow(WindowTitle, width, height);
            }
            catch (Exception exception)
            {
                _nativeWindow = null;
                error = $"Creating the window failed: {exception.Message}";
                return false;
            }

            if (_nativeWindow == null)
            {
                error = "The platform does not support a second window.";
                return false;
            }

            // SDL windows are created hidden; output windows get shown when a display binds them.
            _nativeWindow.Show();
            InstallCloseHook();
            // Clear the detached window with the surface's near-black stage color, not the
            // editor's light window background - uncovered areas otherwise glow grey at night.
            _nativeWindow.ClearColorOverride = new System.Numerics.Vector4(0.039f, 0.039f, 0.047f, 1f);
            IsDetached = true;
            return true;
        }

        IsDetached = false;
        CapturedDrawListPtr = IntPtr.Zero;
        CapturedPos = default;
        CapturedSize = default;
        SubLists.Clear();
        try
        {
            if (_nativeWindow != null)
                _nativeWindow.ClearColorOverride = null;
            _nativeWindow?.Release();
        }
        catch (Exception exception)
        {
            Log.Debug($"Releasing the detached window failed: {exception.Message}");
        }

        _nativeWindow = null;
        return true;
    }

    /// <summary>Consumed by the control-surface window's DrawContent (main thread only).</summary>
    internal static void HandlePendingToggle()
    {
        if (!PendingToggleDetach)
            return;

        PendingToggleDetach = false;
        if (TryToggleDetach(out var error))
        {
            Log.Debug($"ControlSurfaceNativeWindow: toggle ok, IsDetached={IsDetached}");
            return;
        }

        Log.Debug($"Toggling the native control-surface window failed: {error}");
    }

    /// <summary>The second window to render into, or null when detached rendering is inactive.</summary>
    internal static AppWindow? NativeWindow => HasCapturedFrame ? _nativeWindow : null;

    /// <summary>True when the given SDL window is the detached control-surface window.</summary>
    internal static bool OwnsWindow(SDL_WindowID windowId) => IsDetached && _nativeWindow != null && windowId == _nativeWindow.Id;

    /// <summary>
    /// Maps a point from the detached window's logical coordinates onto the control-surface window's
    /// ImGui rect. The renderer letterboxes the captured surface into the second window with a
    /// uniform scale, so the inverse mapping must apply the same scale and centering.
    /// </summary>
    internal static bool TryMapDetachedPoint(float x, float y, out Vector2 imguiPos)
    {
        imguiPos = default;
        if (!IsDetached || _nativeWindow == null || !HasCapturedFrame || CapturedSize.X <= 0 || CapturedSize.Y <= 0)
            return false;

        var size = _nativeWindow.Size;
        var density = _nativeWindow.PixelDensity;
        if (size.X <= 0 || size.Y <= 0 || density <= 0)
            return false;

        var windowLogical = new Vector2(size.X / density, size.Y / density);
        // Mirror the renderer exactly (WindowsUiContentDrawer.RenderDrawData): scale to fit only
        // when the window is smaller than the surface, never zoom past 1:1; native size pins the
        // surface to the window's top-left, shrink-to-fit centers it. Anything else desynchronises
        // the pointer from the pixels and clicks land in the wrong place.
        var scale = Math.Clamp(MathF.Min(windowLogical.X / CapturedSize.X, windowLogical.Y / CapturedSize.Y), 0.05f, 1f);
        var origin = scale < 1f ? (windowLogical - CapturedSize * scale) * 0.5f : Vector2.Zero;
        imguiPos = new Vector2(CapturedPos.X + (x - origin.X) / scale,
                               CapturedPos.Y + (y - origin.Y) / scale);
        return true;
    }

    /// <summary>
    /// True when a pointer position reported for the MAIN window actually lies over the detached
    /// control-surface window. SDL only delivers pointer events to the top window, so when the main
    /// editor is stacked above the detached surface its events arrive as main-window events and the
    /// surface would stay dead. The caller can raise the window and treat the press as a surface
    /// press; the returned point is in detached-window coordinates (points).
    /// </summary>
    internal static bool MainPointOverDetachedWindow(System.Numerics.Vector2 mainRelativePoint, out System.Numerics.Vector2 detachedPoint)
    {
        detachedPoint = default;
        if (!IsDetached || _nativeWindow == null || ProgramWindows.Main == null || !TryGetDetachedLogicalSize(out var logicalSize))
            return false;

        var screenPoint = ProgramWindows.Main.ScreenPosition + mainRelativePoint;
        var surfaceMin = _nativeWindow.ScreenPosition;
        var surfaceMax = surfaceMin + logicalSize;
        if (screenPoint.X < surfaceMin.X || screenPoint.Y < surfaceMin.Y
            || screenPoint.X >= surfaceMax.X || screenPoint.Y >= surfaceMax.Y)
            return false;

        detachedPoint = screenPoint - surfaceMin;
        return true;
    }

    /// <summary>Confines the pointer to the detached window while a drag from it is active.</summary>
    internal static void SetMouseCapture(bool capture) => _nativeWindow?.SetMouseCapture(capture);

    private static bool _closeHookInstalled;

    /// <summary>
    /// The X button must fold the surface back into the editor, not discard it. Only the main
    /// window runs the SDL loop, so close requests for the detached window arrive on the static
    /// dispatch — picked up once and turned into a re-attach toggle.
    /// </summary>
    private static void InstallCloseHook()
    {
        if (_closeHookInstalled)
            return;

        _closeHookInstalled = true;
        AppWindow.CloseRequestedForWindow += windowId =>
        {
            if (OwnsWindow(windowId))
                PendingToggleDetach = true;
        };
    }
}
