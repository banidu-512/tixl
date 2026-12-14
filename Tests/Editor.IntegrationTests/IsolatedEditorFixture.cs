using System.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TiXL.DebugClient;

namespace Editor.IntegrationTests;

/// <summary>
/// Owns a fresh editor profile and disposable project for tests that must not attach to a user's
/// already-running editor or depend on their installed projects.
/// </summary>
internal sealed class IsolatedEditorFixture : IDisposable
{
    public IsolatedEditorFixture()
    {
        var editorPath = FindEditorExe();
        var editorDirectory = Path.GetDirectoryName(editorPath)!;
        var corePath = Path.Combine(editorDirectory, "Core.dll");
        if (!File.Exists(corePath))
            throw new FileNotFoundException("The editor Core.dll is required to locate its isolated profile.", corePath);

        var version = FileVersionInfo.GetVersionInfo(corePath).FileVersion;
        if (!Version.TryParse(version, out var parsedVersion))
            throw new InvalidOperationException($"Could not determine the editor Core version from '{version}'.");

        var id = "ControlSurfaceTest-" + Guid.NewGuid().ToString("N");
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
            appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

        var versionedFolderName = $"TiXL{parsedVersion.Major}.{parsedVersion.Minor}-{id}";
        _profileDirectory = Path.Combine(appData, versionedFolderName);
        _projectsDirectory = Path.Combine(Path.GetTempPath(), "opencode", id);

        // TiXL derives its shader cache and working temp folder from the same versioned name. Nothing
        // else removes them, and the cache can reach gigabytes, so the fixture owns them explicitly.
        _cacheDirectory = ResolveCacheDirectory(versionedFolderName);
        _temporaryDirectory = Path.Combine(Path.GetTempPath(), versionedFolderName);
        if (Directory.Exists(_profileDirectory) || Directory.Exists(_projectsDirectory))
            throw new IOException("A unique isolated editor test directory already exists.");

        Directory.CreateDirectory(_profileDirectory);
        Directory.CreateDirectory(_projectsDirectory);

        // Optional probe hook: import a COPY of an existing project so a test can open it by name
        // without touching the original. Must happen before the editor starts so the package scan
        // finds it; Dispose removes the whole projects root including the copy.
        var importSource = Environment.GetEnvironmentVariable("TIXL_TEST_IMPORT_PROJECT");
        if (!string.IsNullOrWhiteSpace(importSource))
        {
            var sourceDirectory = importSource.TrimEnd(Path.DirectorySeparatorChar);
            if (!Directory.Exists(sourceDirectory))
                throw new DirectoryNotFoundException($"TIXL_TEST_IMPORT_PROJECT source not found: {sourceDirectory}");

            var importTarget = Path.Combine(_projectsDirectory, Path.GetFileName(sourceDirectory));
            if (Directory.Exists(importTarget))
                throw new IOException($"An imported project directory already exists: {importTarget}");

            CopyDirectory(sourceDirectory, importTarget);
        }

        File.WriteAllText(Path.Combine(_profileDirectory, "userSettings.json"),
                          JsonConvert.SerializeObject(new
                          {
                              ProjectDirectories = new[] { _projectsDirectory },
                              EnableUsbProjectDetection = false,
                              ReopenLastProjectOnStartup = false,
                              ShowWelcomeOnStartup = false,
                              ShowMissingSymbolsWarningOnStartup = false,
                              EnableAutoBackup = false,
                              ControlSurfaceAllowLanClients = Environment.GetEnvironmentVariable("TIXL_TEST_ALLOW_LAN") == "1",
        ControlSurfaceTokenMode = Environment.GetEnvironmentVariable("TIXL_TEST_TOKEN_MODE") ?? "Generated",
        ControlSurfaceCustomToken = Environment.GetEnvironmentVariable("TIXL_TEST_CUSTOM_TOKEN") ?? "",
                          }));

        var port = GetFreePort();
        var startInfo = new ProcessStartInfo(editorPath)
        {
            WorkingDirectory = editorDirectory,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("--debug-server");
        startInfo.ArgumentList.Add(port.ToString());
        startInfo.ArgumentList.Add("--window");
        startInfo.ArgumentList.Add("1280x720");
        startInfo.ArgumentList.Add("--no-splash");
        startInfo.ArgumentList.Add("--no-reopen");
        startInfo.ArgumentList.Add($"--override-version-id={id}");

        _editorProcess = Process.Start(startInfo)
                         ?? throw new InvalidOperationException("Failed to start the isolated TiXL editor.");

        if (!DebugProtocolClient.TryConnect(port, TimeSpan.FromMinutes(2), out var client))
        {
            _editorProcess.Kill();
            _editorProcess.WaitForExit(30_000);
            throw new InvalidOperationException($"Isolated editor did not open debug port {port} within 2 minutes.");
        }

        Client = client!;
        try
        {
            Client.PumpFrames(30);
            var name = "ControlSurfaceTest_" + Guid.NewGuid().ToString("N");
            var created = Client.Call("newProject", new { name = $"tixl.{name}" }).Require("newProject");
            ProjectName = created["displayName"]!.Value<string>()!;

            if (!Directory.Exists(Path.Combine(_projectsDirectory, name)))
            {
                throw new InvalidOperationException(
                    $"The newly created project was not written under the isolated directory '{_projectsDirectory}'.");
            }

            Client.OpenProject(ProjectName).Require("openProject " + ProjectName);
            Client.PumpFrames(10);
            Client.Call("resetView").Require("resetView");
            Client.PumpFrames(5);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public DebugProtocolClient Client { get; }
    public string ProjectName { get; }

    public void Dispose()
    {
        try
        {
            Client.Shutdown();
            Client.Dispose();
        }
        catch (Exception)
        {
            // The editor may already have exited after an initialization failure.
        }

        if (!_editorProcess.HasExited && !_editorProcess.WaitForExit(30_000))
        {
            _editorProcess.Kill();
            _editorProcess.WaitForExit(30_000);
        }

        DeleteOwnedDirectory(_projectsDirectory);
        DeleteOwnedDirectory(_profileDirectory);
        DeleteOwnedDirectory(_cacheDirectory);
        DeleteOwnedDirectory(_temporaryDirectory);
    }

    private static void DeleteOwnedDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Project compilation or shutdown may leave a file briefly locked; retain it rather than
            // attempting broader cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Retain any locked profile data rather than attempting broader cleanup.
        }
    }

    private static string FindEditorExe()
    {
        if (Environment.GetEnvironmentVariable("TIXL_EXE") is { } fromEnv && File.Exists(fromEnv))
            return Path.GetFullPath(fromEnv);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "Editor", "bin", "Debug", "net10.0",
                                         OperatingSystem.IsWindows() ? "TiXL.exe" : "TiXL");
            if (File.Exists(candidate))
                return candidate;

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Can't locate TiXL.exe - set TIXL_EXE or build Editor first");
    }

    private static string ResolveCacheDirectory(string versionedFolderName)
    {
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
            return Path.Combine(localAppData, versionedFolderName);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Caches", versionedFolderName);

        // Mirrors FileLocations.ResolveCacheDirectory: the XDG base directory spec, falling back to ~/.cache.
        var configured = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        var cacheRoot = !string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured)
                            ? configured
                            : Path.Combine(home, ".cache");
        return Path.Combine(cacheRoot, versionedFolderName);
    }

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(directory.Replace(source, target));

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(source, target), overwrite: true);
    }

    private readonly string _profileDirectory;
    private readonly string _projectsDirectory;
    private readonly string _cacheDirectory;
    private readonly string _temporaryDirectory;
    private readonly Process _editorProcess;
}
