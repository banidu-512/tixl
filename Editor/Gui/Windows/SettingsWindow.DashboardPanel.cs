#nullable enable
using ImGuiNET;
using T3.Core.SystemUi;
using T3.Editor.ControlSurfaces;
using T3.Editor.Gui.Input;
using T3.Editor.Gui.Styling;
using T3.Editor.Gui.UiHelpers;
using T3.Editor.Gui.Windows.Layouts;

namespace T3.Editor.Gui.Windows;

/// <summary>
/// Settings → Dashboard: hosting preferences and lifecycle of the control-surface browser dashboard.
/// The layouts themselves stay with their compositions and are edited in the Control Surfaces window.
/// </summary>
internal sealed partial class SettingsWindow
{
    private void DrawDashboardPanel(ref bool changed)
    {
        var dashboard = WindowManager.ControlSurfaceWindow;
        var running = dashboard.DashboardIsRunning;

        FormInputs.AddSectionSubHeader("Browser dashboard");
        CustomComponents.HelpText(
            "Serves the control surfaces of the focused composition to a web browser. "
            + "The layouts are stored with their projects; the options on this page belong to this editor profile.");

        FormInputs.AddVerticalSpace();

        ImGui.BeginDisabled(running);

        var port = dashboard.DashboardPort;
        if (FormInputs.AddInt("Dashboard port", ref port, 1, 65535,
                              tooltip: "HTTP port of the dashboard. Open http://127.0.0.1:<port>/ in a browser."))
        {
            dashboard.DashboardPort = port;
            UserSettings.Config.ControlSurfaceDashboardPort = port;
            changed = true;
        }

        var allowLan = dashboard.DashboardAllowLanClients;
        if (FormInputs.AddCheckBox("Allow LAN clients", ref allowLan,
                                   "Binds to all network interfaces so phones and tablets on the same network can open the dashboard. "
                                   + "Requires an access token (mode below); traffic is plain HTTP without TLS."))
        {
            dashboard.DashboardAllowLanClients = allowLan;
            UserSettings.Config.ControlSurfaceAllowLanClients = allowLan;
            changed = true;
        }

        var tokenModes = new[] { "No token (open dashboard)", "Generated 6-digit code", "Custom password" };
        var tokenModeIndex = UserSettings.Config.ControlSurfaceTokenMode switch
                             {
                                 "None" => 0,
                                 "Custom" => 2,
                                 _ => 1,
                             };
        if (ImGui.Combo("##dashboard-token-mode", ref tokenModeIndex, tokenModes, tokenModes.Length))
        {
            UserSettings.Config.ControlSurfaceTokenMode = tokenModeIndex switch
                                                          {
                                                              0 => "None",
                                                              2 => "Custom",
                                                              _ => "Generated",
                                                          };
            changed = true;
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNone))
            ImGui.SetTooltip("What browsers must type to open the dashboard. \"No token\" is only for trusted networks.");

        if (tokenModeIndex == 2)
        {
            var customToken = UserSettings.Config.ControlSurfaceCustomToken;
            if (FormInputs.AddStringInput("Custom password", ref customToken,
                                          tooltip: "The password each browser must type. At least 6 characters; applies when LAN access is on."))
            {
                UserSettings.Config.ControlSurfaceCustomToken = customToken.Trim();
                changed = true;
            }

            if (customToken.Trim().Length > 0 && customToken.Trim().Length < 6)
                FormInputs.AddHint("Use at least 6 characters.");
        }

        var useWebRtc = UserSettings.Config.ControlSurfaceUseWebRtc;
        if (FormInputs.AddCheckBox("Use WebRTC realtime", ref useWebRtc,
                                   tooltip: "Streams values over the WebRTC data channel for the lowest latency. The native WebRTC library has crashed on this machine; HTTP polling (off) is the stable fallback. Applies on the next dashboard start.",
                                   defaultValue: false,
                                   isFlushLeft: true))
        {
            UserSettings.Config.ControlSurfaceUseWebRtc = useWebRtc;
            changed = true;
        }

        ImGui.EndDisabled();

        if (running)
            FormInputs.AddHint("Stop the dashboard to change the port or LAN access.");

        if (dashboard.DashboardAllowLanClients)
            FormInputs.AddHint(UserSettings.Config.ControlSurfaceTokenMode == "None"
                                   ? "No token: every device on this network can open and drive the dashboard. Trusted networks only."
                                   : "LAN access is only safe on a trusted network. Every browser session must enter the token shown below.");

        FormInputs.AddVerticalSpace();

        var blocker = dashboard.DashboardStartBlocker;
        if (running)
        {
            ImGui.Text($"Running on port {dashboard.DashboardPort}");

            if (ImGui.Button("Open app window"))
            {
                // Chromeless Chromium window for a second screen; falls back to the default browser.
                if (!ControlSurfaceAppWindow.TryOpenInAppWindow($"http://127.0.0.1:{dashboard.DashboardPort}/", out var appWindowError))
                    CoreUi.Instance.OpenWithDefaultApplication($"http://127.0.0.1:{dashboard.DashboardPort}/");
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNone))
                ImGui.SetTooltip("Opens the dashboard as a separate window without browser UI, e.g. on a second screen.");

            ImGui.SameLine();
            if (ImGui.Button("Open browser"))
                CoreUi.Instance.OpenWithDefaultApplication($"http://127.0.0.1:{dashboard.DashboardPort}/");

            ImGui.SameLine();
            if (ImGui.Button("Stop dashboard"))
                dashboard.StopDashboard();
        }
        else
        {
            ImGui.BeginDisabled(blocker != null);
            if (ImGui.Button("Start dashboard"))
                dashboard.StartDashboard();
            ImGui.EndDisabled();

            if (blocker != null)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(blocker);
            }
        }

        if (!string.IsNullOrEmpty(dashboard.DashboardStatus))
            ImGui.TextWrapped(dashboard.DashboardStatus);

        if (dashboard.DashboardIsRunning)
        {
            ImGui.TextDisabled($"Local URL: http://127.0.0.1:{dashboard.DashboardPort}/");

            if (dashboard.DashboardAllowLanClients)
            {
                foreach (var address in ControlSurfaceWindow.GetLocalIpv4Addresses())
                    ImGui.TextDisabled($"LAN URL: http://{address}:{dashboard.DashboardPort}/");

                var token = dashboard.DashboardAccessToken;
                if (!string.IsNullOrEmpty(token))
                {
                    ImGui.TextUnformatted("Access token (enter this in each browser session):");
                    ImGui.InputText("##dashboard-token", ref token, 256, ImGuiInputTextFlags.ReadOnly);
                }
                else
                {
                    FormInputs.AddHint("No token is required; the dashboard is open to everyone on this network.");
                }
            }
        }

        FormInputs.AddVerticalSpace();
        FormInputs.AddSectionSubHeader("OSC");
        FormInputs.AddHint("OSC input and feedback are shared by all control-surface layouts of this editor profile.");

        var oscPort = UserSettings.Config.ControlSurfaceOscInputPort;
        if (FormInputs.AddInt("OSC input port", ref oscPort, 1, 65535,
                              tooltip: "Local UDP port that listens for OSC input mappings while the dashboard runs."))
        {
            UserSettings.Config.ControlSurfaceOscInputPort = oscPort;
            changed = true;
        }

        var feedbackHost = UserSettings.Config.ControlSurfaceOscOutputHost;
        if (FormInputs.AddStringInput("OSC feedback host", ref feedbackHost,
                                      tooltip: "Destination for OSC feedback of bound values."))
        {
            UserSettings.Config.ControlSurfaceOscOutputHost = feedbackHost.Trim();
            changed = true;
        }

        var feedbackPort = UserSettings.Config.ControlSurfaceOscOutputPort;
        if (FormInputs.AddInt("OSC feedback port", ref feedbackPort, 0, 65535,
                              tooltip: "Port of the OSC destination that receives bound values. Set to 0 to disable feedback."))
        {
            UserSettings.Config.ControlSurfaceOscOutputPort = feedbackPort;
            changed = true;
        }

        FormInputs.AddHint("Feedback mirrors bound values to an external OSC destination. The address for each control is stored with its project.");
    }
}
