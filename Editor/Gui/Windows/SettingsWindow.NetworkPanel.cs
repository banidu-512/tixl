#nullable enable
using System;
using System.Collections.Generic;
using ImGuiNET;
using T3.Core.Utils;
using T3.Editor.Gui.Input;
using T3.Editor.Gui.Styling;
using T3.Editor.Gui.UiHelpers;
using T3.Editor.Show;

namespace T3.Editor.Gui.Windows;

/// <summary>
/// Shared helpers of the Networking settings page: the cached adapter list, and the peer lists that
/// the session-matrix rows check against the adapters their service is pinned to. The adapter advice
/// ("Use ...") moved with the session controls into the Collab window — ticking the suggested adapter
/// in the matrix row is the fix.
/// </summary>
internal sealed partial class SettingsWindow
{
    private static readonly List<NetworkPeer> _networkPeers = [];
    private static readonly List<NetworkPeerCheck.Finding> _networkFindings = [];

    /// <summary>The usable adapter list, refreshed on a short interval: enumerating the OS
    /// adapters every frame costs a system call and a pile of allocations in draw code.</summary>
    private static List<LanInterface> CachedUsableInterfaces()
    {
        var now = Environment.TickCount64;
        if (_usableInterfaces == null || now - _interfacesRefreshedTicks > InterfaceRefreshIntervalMs)
        {
            _usableInterfaces = LanInterfaces.GetUsable();
            _interfacesRefreshedTicks = now;
        }

        return _usableInterfaces!;
    }

    private const int InterfaceRefreshIntervalMs = 5000;
    private static List<LanInterface>? _usableInterfaces;
    private static long _interfacesRefreshedTicks;
}
