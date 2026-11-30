#nullable enable
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using T3.Core.Resource.ShaderCompiling;

namespace T3.Editor.Gui.Interaction.StartupCheck;

/// <summary>
/// Installs the pinned Slang compiler into the user's own folder.
/// </summary>
/// <remarks>
/// Of the things TiXL needs and cannot bundle, this is the one it can fetch itself: the release is a plain
/// archive and <see cref="SlangShaderCompiler.PinnedInstallDirectory"/> is under the user's home, so no
/// package manager and no root are involved. The Vulkan loader and the .NET SDK both need elevation, so for
/// those TiXL can only say what to run.
/// </remarks>
internal static class SlangInstaller
{
    /// <summary>
    /// SHA-256 of the pinned release assets (from the GitHub release metadata), so the compiler
    /// download is pinned like every other automated fetch: this installer writes an executable
    /// that later compiles all shaders, and a corrupted or substituted archive must not run.
    /// Update together with <see cref="SlangShaderCompiler.PinnedVersion"/>.
    /// </summary>
    private static readonly Dictionary<string, string> PinnedSha256 = new(StringComparer.Ordinal)
                                                                         {
                                                                             ["slang-2026.18-windows-x86_64.zip"] = "6ffa4827b519fd0a85b38407049d87ab0c1f045fe2289cb1e6831f965169f8a1",
                                                                             ["slang-2026.18-macos-x86_64.tar.gz"] = "8d27b7020b102beecaa769c1ff7342dd2534c14cfae505a36e1b71d595208739",
                                                                             ["slang-2026.18-linux-x86_64-glibc-2.27.tar.gz"] = "e45ea4f117d51b8c1e84fa49f562081e73a9f29d02bd4f7fad20678603282829",
                                                                             ["slang-2026.18-linux-aarch64-glibc-2.28.tar.gz"] = "5ab662d24241a963ccf7433198d8b89483721407398f035102a8dad5fc6dd501",
                                                                         };
    /// <summary>True when there is a release build for this platform and architecture.</summary>
    public static bool CanInstall => AssetName != null;

    public static string TargetDirectory => SlangShaderCompiler.PinnedInstallDirectory;

    /// <summary>
    /// Downloads and unpacks the pinned release. Blocking: it runs before the main window exists, and the
    /// editor has nothing useful to do until it finishes.
    /// </summary>
    /// <returns>Null on success, otherwise why it failed.</returns>
    public static string? TryInstall()
    {
        var assetName = AssetName;
        if (assetName == null)
        {
            return $"There is no Slang {SlangShaderCompiler.PinnedVersion} build for this system.";
        }

        var url = $"https://github.com/shader-slang/slang/releases/download/v{SlangShaderCompiler.PinnedVersion}/{assetName}";
        var staging = TargetDirectory + ".incoming";
        // A unique archive path: a predictable one could be planted by another process between
        // download and extract, and two editors installing at once would fight over the file.
        var archive = Path.Combine(Path.GetTempPath(), $"tixl-slang-{Guid.NewGuid():N}-{assetName}");
        var expectedHash = PinnedSha256.GetValueOrDefault(assetName);

        try
        {
            Log.Info($"Downloading {url} ...");
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(DownloadTimeoutMinutes) })
            using (var response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                response.EnsureSuccessStatusCode();
                using var target = File.Create(archive);
                response.Content.CopyToAsync(target).GetAwaiter().GetResult();
            }

            // The archive is about to become an executable on this machine: verify it against the
            // pinned hash before anything unpacks it. Refuses to install when the hash is unknown
            // (a new pinned release must ship with its digest).
            if (expectedHash == null)
            {
                return $"No pinned checksum for {assetName} — refusing to install an unverified archive.";
            }

            using (var stream = File.OpenRead(archive))
            {
                var actualHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return $"The downloaded archive of {assetName} does not match its pinned checksum — refusing to install it.";
                }
            }

            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, true);
            }

            Directory.CreateDirectory(staging);
            Extract(archive, staging);

            // The compiler has to be in place as a whole or not at all, so unpack beside the target and
            // swap at the end: a half-extracted folder would look like a working install.
            if (Directory.Exists(TargetDirectory))
            {
                Directory.Delete(TargetDirectory, true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(TargetDirectory)!);
            Directory.Move(staging, TargetDirectory);

            var compiler = SlangShaderCompiler.FindCompiler();
            if (compiler == null)
            {
                return $"The archive unpacked, but no slangc turned up in {TargetDirectory}.";
            }

            var version = SlangShaderCompiler.QueryVersion(compiler);
            Log.Info($"Installed slangc {version ?? "?"} in {TargetDirectory}.");
            return null;
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            TryDelete(archive);
            TryDeleteDirectory(staging);
        }
    }

    private static void Extract(string archivePath, string targetDirectory)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, targetDirectory, overwriteFiles: true);
            return;
        }

        // Not System.Formats.Tar: the macOS release carries code-signature xattrs as binary PAX values, which
        // TarReader rejects as "invalid records". The system tar reads them and restores the executable bit.
        var startInfo = new ProcessStartInfo("tar")
                            {
                                RedirectStandardError = true,
                                UseShellExecute = false,
                                CreateNoWindow = true,
                            };
        startInfo.ArgumentList.Add("-xzf");
        startInfo.ArgumentList.Add(archivePath);
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(targetDirectory);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start tar.");
        var errors = process.StandardError.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidDataException($"tar exited with {process.ExitCode}: {errors}");
    }

    /// <summary>
    /// The release asset for this machine, or null where upstream publishes none.
    /// </summary>
    private static string? AssetName
    {
        get
        {
            var version = SlangShaderCompiler.PinnedVersion;
            var architecture = RuntimeInformation.OSArchitecture switch
                                   {
                                       Architecture.X64   => "x86_64",
                                       Architecture.Arm64 => "aarch64",
                                       _                  => null,
                                   };

            if (architecture == null)
            {
                return null;
            }

            if (OperatingSystem.IsWindows())
            {
                return $"slang-{version}-windows-{architecture}.zip";
            }

            if (OperatingSystem.IsMacOS())
            {
                return $"slang-{version}-macos-{architecture}.tar.gz";
            }

            if (!OperatingSystem.IsLinux())
            {
                return null;
            }

            // Upstream also ships a build without a glibc suffix, but these are linked against an older
            // glibc and so run on more distributions.
            return architecture == "x86_64"
                       ? $"slang-{version}-linux-x86_64-glibc-2.27.tar.gz"
                       : $"slang-{version}-linux-aarch64-glibc-2.28.tar.gz";
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // Leftovers in the temp folder are not worth a failure.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception)
        {
        }
    }

    private const int DownloadTimeoutMinutes = 10;
}
