#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Opens the dashboard URL in a separate, chromeless "app window" (Chromium's --app mode) so the
/// control surfaces can live on a second screen, detached from the editor. Falls back gracefully
/// when no Chromium-based browser is installed; the caller then opens the default application.
/// </summary>
public static class ControlSurfaceAppWindow
{
    /// <summary>
    /// Opens <paramref name="url"/> in a standalone app window. Returns false when no suitable
    /// browser was found or launching failed; <paramref name="error"/> describes the reason.
    /// </summary>
    public static bool TryOpenInAppWindow(string url, out string error)
    {
        var lastError = "No Chrome or Edge installation found.";
        foreach (var executable in GetCandidateExecutables())
        {
            if (!File.Exists(executable))
                continue;

            try
            {
                Process.Start(new ProcessStartInfo
                              {
                                  FileName = executable,
                                  Arguments = FormatAppArguments(url),
                                  UseShellExecute = true,
                              });
                error = "";
                return true;
            }
            catch (Exception exception)
            {
                lastError = $"{executable}: {exception.Message}";
            }
        }

        error = lastError;
        return false;
    }

    /// <summary>Chromium app-mode argument: a chromeless window without tabs or address bar.</summary>
    public static string FormatAppArguments(string url)
    {
        return $"--app=\"{url}\"";
    }

    /// <summary>Ordered browser candidates for the current OS (paths are checked for existence later).</summary>
    public static IReadOnlyList<string> GetCandidateExecutables()
    {
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return
            [
                Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe"),
            ];
        }

        if (OperatingSystem.IsMacOS())
        {
            return
            [
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
                "/Applications/Chromium.app/Contents/MacOS/Chromium",
            ];
        }

        return
        [
            "/usr/bin/google-chrome",
            "/usr/bin/google-chrome-stable",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser",
        ];
    }
}
