#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using T3.Core.Utils;
using T3.Editor.Collab;
using T3.Editor.Gui.Input;
using T3.Editor.Gui.Styling;
using T3.Editor.Gui.UiHelpers;
using T3.Editor.Show;

namespace T3.Editor.Gui.Windows;

/// <summary>
/// One page binds every network protocol and show service to adapters on this machine. Bind addresses
/// used to be inputs on the operators, which meant a composition shared by collaboration, boygrouping
/// or failover carried the editor's own Ethernet address to every other machine. Here the choices are
/// per-machine state: operators and services read them, the project never contains them, and a
/// multi-homed show machine keeps every socket on its show network while its Wi-Fi, VPN and Hyper-V
/// adapters idle.
/// </summary>
internal sealed partial class SettingsWindow
{
    private static void DrawNetworkingPanel(ref bool changed)
    {
        FormInputs.AddVerticalSpace();
        DrawProtocolBindings(ref changed);
        FormInputs.AddVerticalSpace();
        DrawSessionAdapters(ref changed);
        FormInputs.AddVerticalSpace();
        DrawServiceSettings(ref changed);
    }

    /// <summary>
    /// The network settings the show services cannot run without — the values every machine of a
    /// session must agree on. The session controls, discovery, and the behavior options live in the
    /// Collab window; this page stays the one place that decides who talks over which network.
    /// </summary>
    private static void DrawServiceSettings(ref bool changed)
    {
        var config = UserSettings.Config;

        PanelLayout.BeginSection("Collaboration",
                                 "The values host and guests must agree on. Hosts and joiners are configured here and run their sessions from the Collab window.");

        changed |= FormInputs.AddStringInput("Relay server",
                                             ref config.CollabRelayAddress,
                                             $"{CollabProtocol.DefaultRelayHost}:{CollabProtocol.DefaultRelayPort}",
                                             null,
                                             """
                                             Address of a TiXLCollabRelay server, e.g. relay.example.com:44710.
                                             Hosts and joiners must use the same relay. Empty uses the default relay.
                                             """);

        changed |= FormInputs.AddStringInput("Party backend",
                                             ref config.CollabBackendUrl,
                                             null,
                                             null,
                                             """
                                             URL of a TiXL party backend (join tickets, session list, remote
                                             management), e.g. https://example.com/tixl/party.php. Hosts,
                                             joiners and paired controllers must use the same URL. Empty
                                             turns backend sessions and remote management off — direct,
                                             LAN and relay sessions are unaffected.
                                             """);

        changed |= FormInputs.AddStringInput("Password",
                                             ref config.CollabPassword,
                                             null,
                                             null,
                                             "Also required by boygroup servers and clients. Empty lets anyone with the session ID or server address join.");

        changed |= FormInputs.AddInt("Port",
                                     ref config.CollabPort,
                                     1024, 65535, 1,
                                     "TCP port used by direct and LAN collaboration sessions. Must match between host and guests.",
                                     CollabProtocol.DefaultTcpPort);

        PanelLayout.EndSection();

        PanelLayout.BeginSection("Boygrouping",
                                 "The values master and render nodes must agree on. Start, join, deploy and playback live in the Collab window's Boygroup tab.");

        changed |= FormInputs.AddInt("Port",
                                     ref config.BoygroupPort,
                                     1024, 65535, 1,
                                     "TCP port for boygroup sessions. Must match between server and clients.",
                                     44720);

        PanelLayout.EndSection();

        PanelLayout.BeginSection("Failover",
                                 "The values that pair two machines into an active/standby team. Heartbeat timing and the session controls live in the Collab window's Failover tab.");

        changed |= FormInputs.AddStringInput("Show Id",
                                             ref config.FailoverShowId,
                                             null,
                                             null,
                                             "Isolates failover pairs on one network. Both machines of a pair must use the same Show Id.");

        changed |= FormInputs.AddInt("Priority",
                                     ref config.FailoverPriority,
                                     0, 255, 1,
                                     "Higher priority wins. Give your preferred master a higher value (e.g. 100 vs 50). Ties break by lower IP / lower node id.",
                                     100);

        PanelLayout.EndSection();
    }

    /// <summary>The protocol × adapter matrix: every row ticks the adapters its protocol may use.</summary>
    private static void DrawProtocolBindings(ref bool changed)
    {
        var adapters = CachedUsableInterfaces();

        PanelLayout.BeginSection("Protocol Bindings");

        CustomComponents.HelpText("""
                                  The adapters each protocol may use. Stored per computer and never saved
                                  with the project, so collaboration, boygrouping and failover always run
                                  on every machine's own adapter.
                                  An unticked row binds every adapter and follows the OS route; one tick
                                  pins the protocol to that adapter; several ticks on a row also bind
                                  every adapter, because one socket binds one address and cannot claim
                                  a subset of the machine's interfaces.
                                  """);

        ImGui.NewLine();

        if (ImGui.SmallButton("Refresh adapters"))
            ProtocolInterfaces.RefreshAdapters();

        CustomComponents.TooltipForLastItem("""
                                            Re-scan this machine's network adapters. Attach or replug an
                                            Ethernet interface and its column appears once the scan completes.
                                            Tick state is stored per adapter name, so unplugging an adapter
                                            keeps its ticks and replugging restores the column unchanged.
                                            """);

        FormInputs.AddVerticalSpace(8);

        DrawProtocolMatrix(adapters, ref changed);

        PanelLayout.EndSection();
    }

    private static void DrawProtocolMatrix(IReadOnlyList<LanInterface> adapters, ref bool changed)
    {
        var columnCount = 3 + adapters.Count;

        // Protocol | Loopback | one column per adapter | Binds to. The protocol column and both header
        // rows stay frozen so the matrix reads while many adapters scroll horizontally.
        const ImGuiTableFlags tableFlags = ImGuiTableFlags.RowBg
                                         | ImGuiTableFlags.BordersInnerH
                                         | ImGuiTableFlags.ScrollX
                                         | ImGuiTableFlags.ScrollY
                                         | ImGuiTableFlags.SizingFixedFit;
        if (!ImGui.BeginTable("protocol_matrix", columnCount, tableFlags, new Vector2(0, MatrixHeight())))
            return;

        ImGui.TableSetupColumn("Protocol", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 130);
        ImGui.TableSetupColumn("Loopback", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 95);
        foreach (var adapter in adapters)
            ImGui.TableSetupColumn(adapter.Name, ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 115);
        ImGui.TableSetupColumn("Binds to", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 185);

        ImGui.TableSetupScrollFreeze(1, 2);
        ImGui.TableHeadersRow();

        // Second frozen row: each column names its current address.
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextDisabled("addresses");
        ImGui.TableNextColumn();
        ImGui.TextDisabled("127.0.0.1");
        foreach (var adapter in adapters)
        {
            ImGui.TableNextColumn();
            ImGui.TextDisabled(adapter.Address.ToString());
        }

        ImGui.TableNextColumn();
        ImGui.TextDisabled(string.Empty);

        foreach (var (key, label) in ProtocolInterfaces.Protocols)
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.Selectable(label);
            if (ImGui.BeginPopupContextItem($"##proto_menu_{key}"))
            {
                if (ImGui.MenuItem("Allow every adapter"))
                {
                    ProtocolInterfaces.SetAllowed(key, EveryAdapterName(adapters));
                    changed = true;
                }

                if (ImGui.MenuItem("Reset to automatic"))
                {
                    ProtocolInterfaces.SetAllowed(key, (IEnumerable<string>?)null);
                    changed = true;
                }

                ImGui.EndPopup();
            }

            ImGui.TableNextColumn();
            var loopback = ProtocolInterfaces.IsAllowed(key, ProtocolInterfaces.LoopbackKey);
            if (ImGui.Checkbox($"##bind_{key}_loopback", ref loopback))
            {
                ProtocolInterfaces.SetAllowed(key, ProtocolInterfaces.LoopbackKey, loopback);
                changed = true;
            }

            foreach (var adapter in adapters)
            {
                ImGui.TableNextColumn();
                var enabled = ProtocolInterfaces.IsAllowed(key, adapter.Name);
                if (ImGui.Checkbox($"##bind_{key}_{adapter.Name}", ref enabled))
                {
                    ProtocolInterfaces.SetAllowed(key, adapter.Name, enabled);
                    changed = true;
                }
            }

            ImGui.TableNextColumn();
            DrawResolvedBinding(key, adapters);
        }

        ImGui.EndTable();
    }

    /// <summary>The effective bind state of one protocol row: the pinned adapter's address, loopback,
    /// or "all adapters" with the reason — unticked row or several ticks binding a superset.</summary>
    private static void DrawResolvedBinding(string protocolKey, IReadOnlyList<LanInterface> adapters)
    {
        var allowed = ProtocolInterfaces.GetAllowed(protocolKey);
        var address = ProtocolInterfaces.ResolveAddressStringForSelection(allowed, CachedUsableInterfaces());

        if (allowed.Count == 1 && allowed[0] != ProtocolInterfaces.LoopbackKey && FindAdapter(adapters, allowed[0]) == null)
        {
            ImGui.TextDisabled("not connected");
            CustomComponents.TooltipForLastItem($"The saved adapter '{allowed[0]}' is missing, so the protocol binds all adapters until it returns.");
            return;
        }

        switch (address)
        {
            case "127.0.0.1":
                ImGui.TextUnformatted("Loopback");
                break;

            case "0.0.0.0":
                ImGui.TextDisabled(allowed.Count > 1 ? "All adapters" : "All adapters (automatic)");
                CustomComponents.TooltipForLastItem(allowed.Count > 1
                                                        ? "Several adapters ticked — one socket binds one address, so the protocol binds every adapter and follows the OS route. Tick exactly one adapter to pin the protocol."
                                                        : "Unticked row — the protocol binds every adapter and follows the OS route.");
                break;

            default:
                ImGui.TextUnformatted(address);
                break;
        }
    }

    /// <summary>Every adapter a row can allow: loopback plus the currently connected adapters.</summary>
    private static IEnumerable<string> EveryAdapterName(IReadOnlyList<LanInterface> adapters)
    {
        yield return ProtocolInterfaces.LoopbackKey;
        foreach (var adapter in adapters)
            yield return adapter.Name;
    }

    /// <summary>Table height fits every protocol row plus both frozen header rows, so the matrix reads
    /// at a glance and never scrolls a row behind the frozen headers; with more adapters than fit
    /// horizontally, the frozen protocol column stays put.</summary>
    private static float MatrixHeight()
    {
        var rowHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().CellPadding.Y * 2;
        return rowHeight * (ProtocolInterfaces.Protocols.Count + 2) + rowHeight * 0.5f;
    }

    /// <summary>
    /// Boygrouping, collaboration and failover each pin their hosting adapter: one machine can serve
    /// its boygroup nodes on the show LAN while a collaboration session runs over another network, and
    /// a failover pair can use a dedicated heartbeat link. Rendered as its own matrix — a service hosts
    /// on one adapter, so a row holds at most one tick, and an unticked row hosts on every adapter.
    /// Stored in the user settings like the protocol bindings, so nothing of it travels with the
    /// project.
    /// </summary>
    private static void DrawSessionAdapters(ref bool changed)
    {
        var adapters = CachedUsableInterfaces();

        PanelLayout.BeginSection("Session Adapters");

        CustomComponents.HelpText("""
                                  The adapter each show service pins when it hosts — one tick per row, stored
                                  per computer, never saved with the project. An unticked row uses all
                                  adapters and follows the OS route; a change takes effect the next time the
                                  service starts.
                                  """);

        ImGui.NewLine();

        NetworkPeerCheck.CollectPeers(_networkPeers);

        DrawSessionMatrix(adapters, ref changed);

        PanelLayout.EndSection();
    }

    private static void DrawSessionMatrix(IReadOnlyList<LanInterface> adapters, ref bool changed)
    {
        var columnCount = 2 + adapters.Count;

        // Service | one column per adapter | Binds to — same shape as the protocol matrix, without the
        // Loopback column: a hosting service talks to remote machines, loopback cannot serve them.
        // No vertical scrolling: the fixed three-row matrix must keep every service visible, because
        // a scrolled row hides behind the frozen headers.
        const ImGuiTableFlags tableFlags = ImGuiTableFlags.RowBg
                                         | ImGuiTableFlags.BordersInnerH
                                         | ImGuiTableFlags.ScrollX
                                         | ImGuiTableFlags.SizingFixedFit;
        if (!ImGui.BeginTable("session_matrix", columnCount, tableFlags, new Vector2(0, SessionMatrixHeight())))
            return;

        ImGui.TableSetupColumn("Service", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 130);
        foreach (var adapter in adapters)
            ImGui.TableSetupColumn(adapter.Name, ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 115);
        ImGui.TableSetupColumn("Binds to", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 185);

        ImGui.TableSetupScrollFreeze(1, 2);
        ImGui.TableHeadersRow();

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextDisabled("addresses");
        foreach (var adapter in adapters)
        {
            ImGui.TableNextColumn();
            ImGui.TextDisabled(adapter.Address.ToString());
        }

        ImGui.TableNextColumn();
        ImGui.TextDisabled(string.Empty);

        DrawSessionRow("Boygrouping",
                       """
                       The adapter boygroup hosting and LAN discovery bind to. The render nodes must
                       reach this address, so pick the adapter that shares their network.
                       """,
                       adapters, ref UserSettings.Config.BoygroupInterface, ref changed);

        DrawSessionRow("Collaboration",
                       """
                       The adapter collaboration hosting binds to for direct LAN sessions. Sessions
                       relayed through a server are unaffected: only the host's local bind changes.
                       """,
                       adapters, ref UserSettings.Config.CollabInterface, ref changed);

        DrawSessionRow("Failover",
                       """
                       The adapter the failover heartbeats bind to. Both machines of a pair must use
                       the same network for the heartbeat; a dedicated adapter survives a show-network
                       outage that would silence a shared one.
                       """,
                       adapters, ref UserSettings.Config.FailoverInterface, ref changed);

        ImGui.EndTable();
    }

    /// <summary>One hosting service as a matrix row: at most one tick — the adapter the service pins
    /// when it hosts; unticking the pinned adapter returns the row to automatic.</summary>
    private static void DrawSessionRow(string serviceName, string tooltip, IReadOnlyList<LanInterface> adapters, ref string adapterField, ref bool changed)
    {
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.Selectable(serviceName);
        FormInputs.AppendTooltip(tooltip);
        if (ImGui.BeginPopupContextItem($"##session_menu_{serviceName}"))
        {
            if (ImGui.MenuItem("Reset to automatic"))
            {
                adapterField = "";
                UserSettings.Save();
                changed = true;
            }

            ImGui.EndPopup();
        }

        foreach (var adapter in adapters)
        {
            ImGui.TableNextColumn();
            var pinned = !string.IsNullOrWhiteSpace(adapterField)
                         && string.Equals(adapterField, adapter.Name, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Checkbox($"##host_{serviceName}_{adapter.Name}", ref pinned))
            {
                adapterField = pinned ? adapter.Name : "";
                UserSettings.Save();
                changed = true;
            }
        }

        ImGui.TableNextColumn();
        DrawSessionBinding(serviceName, adapterField, adapters);
    }

    /// <summary>The effective host bind of one session service, with the linked-machine check: peers
    /// on another adapter's network turn the cell amber with the reason on the tooltip.</summary>
    private static void DrawSessionBinding(string serviceName, string adapterField, IReadOnlyList<LanInterface> adapters)
    {
        NetworkPeerCheck.FindProblems(adapterField, adapters, _networkPeers, _networkFindings);

        var pinned = !string.IsNullOrWhiteSpace(adapterField) ? FindAdapter(adapters, adapterField) : null;
        var missingSaved = !string.IsNullOrWhiteSpace(adapterField) && pinned == null;
        var hasFindings = _networkFindings.Count > 0;

        if (pinned != null)
            ImGui.TextUnformatted(pinned.Address.ToString());
        else if (missingSaved)
            ImGui.TextDisabled("not connected");
        else
            ImGui.TextDisabled("All adapters (automatic)");

        if (missingSaved)
        {
            CustomComponents.TooltipForLastItem($"The saved adapter '{adapterField}' is missing, so the service binds all adapters until it returns.");
            return;
        }

        if (!hasFindings)
        {
            if (_networkPeers.Count > 0)
                CustomComponents.TooltipForLastItem($"{_networkPeers.Count} linked machine(s) can be reached on this network setup.");

            return;
        }

        ImGui.TextUnformatted("  peer mismatch");
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, UiColors.StatusWarning.Rgba);
        ImGui.TextUnformatted("(!)");
        ImGui.PopStyleColor();

        var message = string.Join("\n", _networkFindings.Select(f => DescribePeerFinding(serviceName, f)));
        CustomComponents.TooltipForLastItem(message);
    }

    private static string DescribePeerFinding(string serviceName, NetworkPeerCheck.Finding finding)
    {
        return finding.Kind switch
                   {
                       NetworkPeerCheck.Kind.WrongAdapter
                           => $"{finding.Peer.Source} {finding.Peer.Address} is on the network of {finding.Suggested.Name}, not of the selected {serviceName} adapter.",
                       NetworkPeerCheck.Kind.SavedAdapterMissing
                           => $"{finding.Peer.Source} {finding.Peer.Address} is on the network of {finding.Suggested.Name}; the saved {serviceName} adapter does not exist on this machine.",
                       _ => $"{finding.Peer.Source} {finding.Peer.Address} is on the network of {finding.Suggested.Name}; this machine has several adapters and none is selected for {serviceName}.",
                   };
    }

    /// <summary>Table height fits the three service rows plus both frozen header rows. Measured from
    /// the real frame height — checkbox rows are taller than a text line, and a line-height estimate
    /// grows a scrollbar that lets a service row hide behind the frozen headers.</summary>
    private static float SessionMatrixHeight()
    {
        var rowHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().CellPadding.Y * 2;
        return rowHeight * 5 + rowHeight * 0.5f;
    }

    private static LanInterface? FindAdapter(IReadOnlyList<LanInterface> adapters, string name)
    {
        foreach (var adapter in adapters)
        {
            if (string.Equals(adapter.Name, name, StringComparison.OrdinalIgnoreCase))
                return adapter;
        }

        return null;
    }
}
