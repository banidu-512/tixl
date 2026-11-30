#nullable enable
using ImGuiNET;
using System.Net;
using System.Net.Sockets;
using T3.Core.DataTypes.Vector;
using T3.Core.Show;
using T3.Core.Utils;
using T3.Editor.Collab;
using T3.Editor.Gui.Styling;
using T3.Editor.Show;
using T3.Editor.Gui.UiHelpers;
using T3.Editor.Gui.Windows;

namespace T3.Editor.Gui;

/// <summary>
/// The compact show-control indicator drawn centered in the menu bar: one small LED per active
/// feature (failover, boygroup, collab, remote management). A plain editor draws nothing.
/// Hovering an LED opens a detail tooltip — mode, role, addresses, group/room, peers — in the
/// style of the GPU memory monitor.
/// </summary>
internal static class ShowControlBarStatus
{
    private readonly record struct Segment(string Label, Color Color, string[] DetailLines, bool Breathes = false, bool Blinks = false,
                                          string? Tab = null);

    private static readonly List<string> _peerAddresses = [];

    /// <summary>
    /// Draws one small LED per active show-control feature, centered where the mode pill used to
    /// sit. Nothing is drawn when the editor runs plain: no enabled feature, no session, no remote
    /// pairing. Hovering an LED shows that feature's live details.
    /// </summary>
    public static void DrawMenuBarIndicator()
    {
        var segments = CollectSegments();
        if (segments.Count == 0)
            return;

        ImGui.SameLine(0, 14 * T3Ui.UiScaleFactor);

        // Center the LED cluster where the mode pill used to sit.
        var ledSize = new System.Numerics.Vector2(9, 9) * T3Ui.UiScaleFactor;
        var spacing = 7 * T3Ui.UiScaleFactor;
        var totalWidth = segments.Count * ledSize.X + (segments.Count - 1) * spacing;
        var startX = (ImGui.GetWindowWidth() - totalWidth) * 0.5f;
        if (startX > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(startX);

        var drawList = ImGui.GetWindowDrawList();
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var pos = ImGui.GetCursorScreenPos();
            var center = pos + ledSize * 0.5f;
            var radius = ledSize.X * 0.5f;

            // LEDs breathe while establishing a session and blink on attention states (errors,
            // restart pending, handovers); steady when everything is fine.
            var phase = segment.Blinks
                            ? MathF.Pow(0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 7f), 2f)
                            : MathF.Pow(0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 2.2f), 2f);
            var color = segment.Blinks
                            ? segment.Color.Fade(0.25f + 0.75f * phase)
                            : segment.Color.Fade(0.55f + 0.45f * (segment.Breathes ? phase : 0.35f));
            var glow = segment.Blinks ? 0.16f + 0.14f * phase : 0.08f + 0.06f * phase;
            drawList.AddCircleFilled(center, radius * 2.4f, ImGui.ColorConvertFloat4ToU32(color.Fade(glow).Rgba));
            drawList.AddCircleFilled(center, radius, ImGui.ColorConvertFloat4ToU32(color.Rgba));

            ImGui.InvisibleButton($"##showLed{i}", ledSize);
            if (ImGui.IsItemClicked() && segment.Tab != null)
                CollabWindow.OpenWindow(segment.Tab);

            if (ImGui.IsItemHovered() && segment.DetailLines.Length > 0)
            {
                CustomComponents.BeginTooltip(360);
                ImGui.PushStyleColor(ImGuiCol.Text, segment.Color.Rgba);
                ImGui.TextUnformatted(segment.Label);
                ImGui.PopStyleColor();
                foreach (var line in segment.DetailLines)
                {
                    if (string.IsNullOrEmpty(line))
                        ImGui.TextUnformatted("");
                    else
                        ImGui.TextUnformatted(line);
                }

                if (segment.Tab != null)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, UiColors.TextMuted.Rgba);
                    ImGui.TextUnformatted("Click to open the collaboration window.");
                    ImGui.PopStyleColor();
                }

                CustomComponents.EndTooltip();
            }

            if (i < segments.Count - 1)
                ImGui.SameLine(0, spacing);
        }
    }

    private static List<Segment> CollectSegments()
    {
        var segments = new List<Segment>(3);

        // Failover first: when enabled it owns the streaming role.
        if (FailoverArbiter.IsEnabled)
        {
            var role = FailoverArbiter.RoleText;
            _peerAddresses.Clear();
            FailoverArbiter.GetLivePeerAddresses(_peerAddresses);
            var peerAddress = _peerAddresses.Count > 0 ? _peerAddresses[0] : "—";

            // Green = this machine is live; blue = ready and following; magenta = a handover is happening.
            var (label, color, breathes, blinks) = role switch
                                      {
                                          "ACTIVE (streaming)" => ("Active", UiColors.StatusOkay, false, false),
                                          "Standby"            => ("Standby", UiColors.StatusActivated, false, false),
                                          "Handover"           => ("Handover", UiColors.StatusAttention, false, true),
                                          "Probing"            => ("Probing", UiColors.TextMuted, true, false),
                                          _                    => ("Failover", UiColors.TextMuted, true, false),
                                      };

            var config = UserSettings.Config;
            segments.Add(new Segment(label, color,
                                     [
                                         $"Show Failover — {role}",
                                         $"Show: {config.FailoverShowId} · Priority: {config.FailoverPriority}",
                                         $"Peer: {peerAddress}",
                                         FailoverArbiter.PeerSummary,
                                         $"Takeovers so far: {FailoverArbiter.TakeoverCount}",
                                     ],
                                     breathes, blinks, "Failover"));
        }

        var boygroup = BoygroupManager.Instance;
        if (boygroup.State == BoygroupManager.BoygroupState.Server)
        {
            var ip = LocalAddress(FirstAddress(boygroup.Clients), UserSettings.Config.BoygroupInterface) ?? "any";
            var detail = new List<string>
                             {
                                 "Boygrouping — Master (server)",
                                 $"Address: {ip} · Port: {UserSettings.Config.BoygroupPort}",
                                 $"Group: {boygroup.GroupName}",
                                 $"Nodes: {boygroup.Clients.Count} connected",
                             };
            foreach (var client in boygroup.Clients)
                detail.Add($"  · {client.Name} ({client.Address}) — {client.StatusText}");

            if (!string.IsNullOrEmpty(boygroup.DeploySummary))
                detail.Add(boygroup.DeploySummary);
            if (boygroup.RestartPending)
                detail.Add("Restart pending on the nodes");

            var masterColor = boygroup.RestartPending
                                  ? UiColors.StatusAttention
                                  : UiColors.StatusActivated;
            segments.Add(new Segment("Master", masterColor, [.. detail],
                                     Blinks: boygroup.RestartPending, Tab: "Boygroup"));
        }
        else if (boygroup.State == BoygroupManager.BoygroupState.Client)
        {
            var detail = new List<string>
                             {
                                 "Boygrouping — Slave (render node)",
                                 $"Master: {boygroup.ConnectedMasterAddress ?? "?"}",
                                 $"Group: {boygroup.GroupName}",
                                 boygroup.DeploySummary.Length > 0 ? $"Deploy: {boygroup.DeploySummary}" : "",
                                 boygroup.TimeFollowSummary,
                             };
            if (!string.IsNullOrEmpty(boygroup.ErrorText))
                detail.Add(boygroup.ErrorText);

            // Green once the show files are on the node; magenta while a restart is pending or
            // something went wrong.
            var slaveColor = !string.IsNullOrEmpty(boygroup.ErrorText) || boygroup.RestartPending
                                 ? UiColors.StatusAttention
                                 : boygroup.DeploySummary.Contains("complete", StringComparison.OrdinalIgnoreCase)
                                     ? UiColors.StatusOkay
                                     : UiColors.TextMuted;
            segments.Add(new Segment("Slave", slaveColor, [.. detail],
                                     Blinks: !string.IsNullOrEmpty(boygroup.ErrorText) || boygroup.RestartPending,
                                     Breathes: slaveColor == UiColors.TextMuted, Tab: "Boygroup"));
        }
        else if (UserSettings.Config.BoygroupEnabled)
        {
            segments.Add(new Segment("Boygroup", UiColors.TextMuted,
                                     ["Boygrouping is enabled, but no session is running yet."],
                                     Breathes: true, Tab: "Boygroup"));
        }

        var collab = CollabManager.Instance;
        if (collab.IsEnabled && collab.IsSessionActive)
        {
            if (collab.State == CollabManager.SessionState.Hosting)
            {
                var ip = LocalAddress(FirstAddress(collab.Peers), UserSettings.Config.CollabInterface) ?? "any";
                var detail = new List<string>
                                 {
                                     "Collaboration — Hosting",
                                     collab.RoomCode.Length > 0
                                         ? $"Session ID: {collab.RoomCode} · Relay: {collab.RelayEndpoint}"
                                         : $"Address: {ip} · Port: {UserSettings.Config.CollabPort}",
                                     $"Participants: {collab.Peers.Count}",
                                     $"Signed in as {collab.LocalIdentity.DisplayName}",
                                 };
                var hostColor = string.IsNullOrEmpty(collab.ErrorText)
                                    ? UiColors.StatusActivated
                                    : UiColors.StatusAttention;
                segments.Add(new Segment("Host", hostColor, [.. detail],
                                         Blinks: !string.IsNullOrEmpty(collab.ErrorText), Tab: "Chat"));
            }
            else
            {
                var host = collab.ConnectedHostAddress;
                var detail = host != null
                                 ? new List<string>
                                       {
                                           "Collaboration — Connected",
                                           $"Host: {host}",
                                           $"Signed in as {collab.LocalIdentity.DisplayName}",
                                       }
                                 : new List<string>
                                       {
                                           "Collaboration — Connected via relay",
                                           $"Room: {UserSettings.Config.CollabLastRelayRoom} · Relay: {collab.RelayEndpoint}",
                                           $"Signed in as {collab.LocalIdentity.DisplayName}",
                                       };
                var joinedColor = string.IsNullOrEmpty(collab.ErrorText)
                                      ? UiColors.StatusOkay
                                      : UiColors.StatusAttention;
                segments.Add(new Segment("Joined", joinedColor, [.. detail],
                                         Blinks: !string.IsNullOrEmpty(collab.ErrorText), Tab: "Chat"));
            }
        }

        if (collab.State == CollabManager.SessionState.Connecting)
        {
            segments.Add(new Segment("Connecting…", UiColors.StatusActivated,
                                     [
                                         "Collaboration — Connecting…",
                                         $"Relay: {collab.RelayEndpoint}",
                                     ],
                                     Breathes: true, Tab: "Chat"));
        }
        else if (UserSettings.Config.CollabEnabled && !collab.IsSessionActive)
        {
            segments.Add(new Segment("Collab", UiColors.TextMuted,
                                     ["Collaboration is enabled, but no session is running yet."],
                                     Breathes: true, Tab: "Matching"));
        }

        // Remote management: this installation beats a heartbeat to the backend and can be
        // reached by its owner from anywhere.
        if (CollabRemote.IsPaired && UserSettings.Config.CollabRemoteAllow && CollabWebLobby.IsConfigured)
        {
            var troubled = CollabRemote.InstallationStatus.Contains("Could not reach", StringComparison.Ordinal)
                               || CollabRemote.InstallationStatus.Contains("disabled", StringComparison.OrdinalIgnoreCase);
            segments.Add(new Segment("Remote", troubled ? UiColors.StatusAttention : UiColors.StatusControlled,
                                     [
                                         "Remote management — paired",
                                         CollabRemote.InstallationStatus,
                                     ],
                                     Blinks: troubled, Tab: "Remote"));
        }

        return segments;
    }

    private static string? FirstAddress(IReadOnlyList<CollabPeerConnection> peers) =>
        peers.Count > 0 ? peers[0].RemoteAddress?.ToString() : null;

    private static string? FirstAddress(IReadOnlyList<BoygroupManager.ClientInfo> clients) =>
        clients.Count > 0 ? clients[0].Peer.RemoteAddress?.ToString() : null;

    /** Memo for the adapter resolve below: enumerating the OS adapters can stall for hundreds of
        milliseconds, and the status bar draws per frame. UI-thread only. */
    private static string? _memoAdapterName;
    private static string? _memoResolved;
    private static long _memoTicks = long.MinValue;

    private const int AddressMemoMs = 2000;

    /// <summary>
    /// The address the serving side is reached on: the adapter pinned for that service (Settings →
    /// Networking), otherwise the local interface a UDP probe toward the first connected peer would
    /// use — the same route the real show traffic takes. Resolved at most every 2 s (see memo above).
    /// </summary>
    private static string? LocalAddress(string? towardAddress, string adapterName)
    {
        var now = Environment.TickCount64;
        if (adapterName == _memoAdapterName && now - _memoTicks < AddressMemoMs)
            return _memoResolved;

        var resolved = ResolveLocalAddress(towardAddress, adapterName);
        _memoAdapterName = adapterName;
        _memoResolved = resolved;
        _memoTicks = now;
        return resolved;
    }

    private static string? ResolveLocalAddress(string? towardAddress, string adapterName)
    {
        var pinned = LanInterfaces.ResolveAddress(adapterName)?.ToString();
        if (!string.IsNullOrEmpty(pinned))
            return pinned;

        if (!string.IsNullOrEmpty(towardAddress) && IPAddress.TryParse(towardAddress, out var target))
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(target, 9);
                return ((IPEndPoint)socket.LocalEndPoint!).Address.ToString();
            }
            catch
            {
                // No route to that peer; the detail tooltip then shows "any".
            }
        }

        return null;
    }
}
