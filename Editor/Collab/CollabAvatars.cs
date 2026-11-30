#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using T3.Core.Logging;
using T3.Core.Resource;
using T3.Graphics.Compat;

namespace T3.Editor.Collab;

/// <summary>
/// Downloads Discord avatars once and keeps their shader resource views for ImGui. Files are
/// cached on disk per URL hash so a restart doesn't refetch them. Failing URLs are remembered
/// and not retried this run.
/// <para>GetTexture is called every frame on the UI thread while a pool task fills the
/// collections — they are concurrent, and the GPU objects are created on the UI thread.</para>
/// </summary>
internal static class CollabAvatars
{
    private static readonly ConcurrentDictionary<string, ShaderResourceView> _textures = new();
    private static readonly ConcurrentDictionary<string, byte> _failed = new();
    private static readonly ConcurrentDictionary<string, byte> _loading = new();
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly string _cacheFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                                               "TiXL", "avatars");

    /// <summary>The downloaded avatar's view for ImGui, or null while it loads (or when there is none).</summary>
    public static ShaderResourceView? GetTexture(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        // The URL arrives from other participants over the wire: only the legit Discord-CDN
        // prefix may be fetched, anything else (or any non-https URL) is ignored.
        if (!url.StartsWith("https://cdn.discordapp.com/", StringComparison.Ordinal))
            return null;

        if (_textures.TryGetValue(url, out var texture))
            return texture;

        if (_failed.ContainsKey(url) || !_loading.TryAdd(url, 0))
            return null;

        _ = Task.Run(async () =>
                         {
                             try
                             {
                                 var cachePath = CachePath(url);
                                 if (!File.Exists(cachePath))
                                 {
                                     var bytes = await _http.GetByteArrayAsync(url);
                                     Directory.CreateDirectory(_cacheFolder);
                                     File.WriteAllBytes(cachePath, bytes);
                                 }

                                 // Decode off-thread (GPU upload too, as before); only the SRV
                                 // creation is marshalled to the UI thread.
                                 var compat = await T3.Editor.Gui.UiHelpers.Thumbnails.ThumbnailManager.LoadImageTexture(cachePath);
                                 if (compat == null)
                                 {
                                     _failed.TryAdd(url, 0);
                                     _loading.TryRemove(url, out _);
                                     return;
                                 }

                                 CollabManager.Instance.RunOnUi(() =>
                                                                    {
                                                                        var srv = SrvManager.GetSrvForTexture(compat);
                                                                        if (srv != null)
                                                                            _textures[url] = srv;
                                                                        else
                                                                            _failed.TryAdd(url, 0);

                                                                        _loading.TryRemove(url, out _);
                                                                    });
                             }
                             catch (Exception e)
                             {
                                 Log.Debug($"Collab avatars: could not load '{url}': {e.Message}");
                                 _failed.TryAdd(url, 0);
                                 _loading.TryRemove(url, out _);
                             }
                         });
        return null;
    }

    private static string CachePath(string url)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)));
        return Path.Combine(_cacheFolder, hash[..24] + ".png");
    }
}
