#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using Newtonsoft.Json;
using T3.Core.IO;
using T3.Core.Logging;

namespace T3.Core.Utils;

/// <summary>
/// The persisted, per-machine interface bindings for the network protocols — edited on the Settings
/// window's Networking page. Each protocol maps to the set of adapters it may use, so a multi-homed
/// show machine can keep every protocol socket on its show network without touching operators, and
/// because the bindings live here instead of in operator inputs, a composition shared by collaboration,
/// boygrouping or failover never carries the machine that edited it — every machine binds its own
/// adapters.
/// </summary>
[JsonConverter(typeof(ProtocolInterfaceDataJsonConverter))]
public sealed class ProtocolInterfaceData
{
    /// <summary>Protocol key → the adapters the protocol may bind to: <see cref="ProtocolInterfaces.LoopbackKey"/>
    /// and/or <see cref="LanInterface.Name"/> entries. An absent or empty set leaves the protocol unrestricted —
    /// every adapter may serve it and the sockets follow the OS route.</summary>
    public Dictionary<string, List<string>> Interfaces = new();
}

/// <summary>
/// Serializes the per-protocol adapter sets. A protocol's binding value is accepted as a single adapter
/// name or as a list — both normalize into the list shape this store persists, so a settings file
/// written by any build of this store loads into every later build.
/// </summary>
internal sealed class ProtocolInterfaceDataJsonConverter : JsonConverter
{
    public override bool CanConvert(Type objectType) => objectType == typeof(ProtocolInterfaceData);

    public override object ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
    {
        var data = new ProtocolInterfaceData();
        if (reader.TokenType == JsonToken.Null)
            return data;

        if (reader.TokenType != JsonToken.StartObject)
            throw new JsonSerializationException($"Unexpected token {reader.TokenType} for protocol interfaces.");

        while (reader.Read() && reader.TokenType != JsonToken.EndObject)
        {
            if (reader.TokenType != JsonToken.PropertyName)
                continue;

            if ((string?)reader.Value != nameof(ProtocolInterfaceData.Interfaces))
            {
                reader.Skip();
                continue;
            }

            if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
            {
                reader.Skip();
                continue;
            }

            while (reader.Read() && reader.TokenType != JsonToken.EndObject)
            {
                if (reader.TokenType != JsonToken.PropertyName)
                    continue;

                var protocolKey = (string?)reader.Value;
                if (protocolKey == null || !reader.Read())
                    break;

                var allowed = ReadAdapterSet(reader);
                if (allowed.Count > 0)
                    data.Interfaces[protocolKey] = allowed;
            }
        }

        return data;
    }

    /// <summary>One protocol's adapter set: read as a single adapter name or as a list of names.</summary>
    private static List<string> ReadAdapterSet(JsonReader reader)
    {
        var allowed = new List<string>();
        if (reader.TokenType == JsonToken.String)
        {
            ProtocolInterfaces.AddAllowedName(allowed, (string?)reader.Value);
            return allowed;
        }

        if (reader.TokenType != JsonToken.StartArray)
        {
            reader.Skip();
            return allowed;
        }

        while (reader.Read() && reader.TokenType != JsonToken.EndArray)
        {
            if (reader.TokenType == JsonToken.String)
                ProtocolInterfaces.AddAllowedName(allowed, (string?)reader.Value);
            else
                reader.Skip();
        }

        return allowed;
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
    {
        var data = (ProtocolInterfaceData?)value ?? new ProtocolInterfaceData();
        writer.WriteStartObject();
        writer.WritePropertyName(nameof(ProtocolInterfaceData.Interfaces));
        writer.WriteStartObject();
        foreach (var (protocolKey, allowed) in data.Interfaces)
        {
            var normalized = ProtocolInterfaces.NormalizeAllowed(allowed);
            if (normalized.Count == 0)
                continue;

            writer.WritePropertyName(protocolKey);
            writer.WriteStartArray();
            foreach (var adapterName in normalized)
                writer.WriteValue(adapterName);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}

internal sealed class ProtocolInterfaceSettings : Settings<ProtocolInterfaceData>
{
    public ProtocolInterfaceSettings() : base("protocolInterfaces.json", saveOnQuit: true)
    {
    }
}

public static class ProtocolInterfaces
{
    /// <summary>Selection meaning "loopback only" — 127.0.0.1, for protocols talking to the same machine.</summary>
    public const string LoopbackKey = "Loopback";

    /// <summary>Stable keys the operators reference. Order defines the settings page's row order.</summary>
    public static class Keys
    {
        public const string Udp = "Udp";
        public const string Tcp = "Tcp";
        public const string Osc = "Osc";
        public const string ArtNet = "ArtNet";
        public const string Sacn = "Sacn";
        public const string PosiStageNet = "PosiStageNet";
        public const string FreeD = "FreeD";
        public const string WebSocket = "WebSocket";
        public const string WebServer = "WebServer";
        public const string Visca = "Visca";
        public const string Onvif = "Onvif";
        public const string Ponk = "Ponk";
        public const string ShowNet = "ShowNet";
        public const string LaserCube = "LaserCube";
        public const string Idn = "Idn";
        public const string Citp = "Citp";
    }

    /// <summary>The protocols with a bindable local interface, in settings-page order.</summary>
    public static IReadOnlyList<(string Key, string Label)> Protocols { get; } =
        [
            (Keys.Udp, "UDP"),
            (Keys.Tcp, "TCP"),
            (Keys.Osc, "OSC"),
            (Keys.ArtNet, "ArtNet"),
            (Keys.Sacn, "sACN"),
            (Keys.PosiStageNet, "PosiStageNet"),
            (Keys.FreeD, "FreeD"),
            (Keys.WebSocket, "WebSocket"),
            (Keys.WebServer, "Web Server"),
            (Keys.Visca, "Visca"),
            (Keys.Onvif, "ONVIF"),
            (Keys.Ponk, "PONK"),
            (Keys.ShowNet, "showNET"),
            (Keys.LaserCube, "LaserCube"),
            (Keys.Idn, "IDN"),
            (Keys.Citp, "CITP"),
        ];

    /// <summary>The adapters a protocol may use, as a snapshot list: <see cref="LoopbackKey"/> and/or
    /// adapter names. An empty list means the protocol is unrestricted — every adapter may serve it.</summary>
    public static IReadOnlyList<string> GetAllowed(string protocolKey)
    {
        lock (_dataLock)
        {
            return ProtocolInterfaceSettings.Config.Interfaces.TryGetValue(protocolKey, out var allowed)
                       ? [.. allowed]
                       : [];
        }
    }

    /// <summary>True when the stored adapter set of a protocol contains the adapter — the state the
    /// Networking page's checkboxes render.</summary>
    public static bool IsAllowed(string protocolKey, string adapterName)
    {
        lock (_dataLock)
        {
            return ProtocolInterfaceSettings.Config.Interfaces.TryGetValue(protocolKey, out var allowed)
                   && ContainsAdapter(allowed, adapterName);
        }
    }

    /// <summary>Adds or removes one adapter from a protocol's set and saves the settings file
    /// immediately, so a crash cannot undo what the user ticked on the Networking page.</summary>
    public static void SetAllowed(string protocolKey, string adapterName, bool allowed)
    {
        lock (_dataLock)
        {
            var store = ProtocolInterfaceSettings.Config.Interfaces;
            store.TryGetValue(protocolKey, out var current);
            var updated = NormalizeAllowed(current);
            if (allowed)
            {
                if (!ContainsAdapter(updated, adapterName))
                    updated.Add(adapterName);
            }
            else
            {
                updated.RemoveAll(name => string.Equals(name, adapterName, StringComparison.OrdinalIgnoreCase));
            }

            Store(protocolKey, updated);
        }

        ProtocolInterfaceSettings.Save();
    }

    /// <summary>Replaces a protocol's whole adapter set and saves the settings file immediately.</summary>
    public static void SetAllowed(string protocolKey, IEnumerable<string>? allowed)
    {
        lock (_dataLock)
        {
            Store(protocolKey, NormalizeAllowed(allowed));
        }

        ProtocolInterfaceSettings.Save();
    }

    /// <summary>
    /// Address a protocol's sockets bind to, as the operator bind code expects it: "0.0.0.0" for any
    /// adapter, "127.0.0.1" for loopback, the pinned adapter's current address otherwise. Cheap enough
    /// to call every frame: reads a dictionary and a cached adapter list.
    /// </summary>
    public static string ResolveAddressString(string protocolKey)
    {
        return ResolveAddressStringForSelection(GetStoredAllowed(protocolKey), CachedUsableInterfaces());
    }

    /// <summary>
    /// The same address, or null when the protocol should bind all adapters and let the OS route. Call
    /// sites that can tell "bind everything" apart from a literal address (for example the DMX outputs,
    /// which pick an adapter from the target's subnet when none is pinned) use this overload.
    /// </summary>
    public static string? ResolveOptionalAddress(string protocolKey)
    {
        return ResolveAddressForSelection(GetStoredAllowed(protocolKey), CachedUsableInterfaces())?.ToString();
    }

    /// <summary>Address a protocol's sockets bind to, or <see cref="IPAddress.Any"/> for "bind all".</summary>
    public static IPAddress ResolveAddress(string protocolKey)
    {
        return ResolveAddressForSelection(GetStoredAllowed(protocolKey), CachedUsableInterfaces()) ?? IPAddress.Any;
    }

    /// <summary>
    /// Starts filling the adapter cache on a worker thread. The editor calls this once after its
    /// window is up: laser transports resolve their bind from this cache, and the first resolve of a
    /// session must not enumerate adapters (a call that can stall for hundreds of milliseconds) on a
    /// render frame.
    /// </summary>
    public static void WarmUpAdapters()
    {
        ThreadPool.QueueUserWorkItem(_ => CachedUsableInterfaces());
    }

    /// <summary>Re-enumerates this machine's adapters as soon as possible. Adapters normally refresh in
    /// the background every few seconds; the Networking page's Refresh button calls this so a freshly
    /// attached Ethernet interface appears without waiting for the next periodic pass. The enumeration
    /// runs on the worker thread — the page keeps showing the previous list until it completes.</summary>
    public static void RefreshAdapters()
    {
        Volatile.Write(ref _adaptersRefreshedTicks, Environment.TickCount64 - AdapterRefreshIntervalMs - 1);
    }

    /// <summary>Resolves an adapter set against an adapter list. Public because the Networking page
    /// previews the effective bind address from its own adapter snapshot; pure and allocation-free, so
    /// callers can resolve against their own list without touching the machine's real adapters.</summary>
    public static string ResolveAddressStringForSelection(IReadOnlyList<string>? allowed, IReadOnlyList<LanInterface> adapters)
    {
        var address = ResolveAddressForSelection(allowed, adapters);
        return address?.ToString() ?? AnyAddress;
    }

    internal static IPAddress? ResolveAddressForSelection(IReadOnlyList<string>? allowed, IReadOnlyList<LanInterface> adapters)
    {
        if (allowed is null || allowed.Count == 0)
            return null;

        if (allowed.Count == 1)
            return ResolveAddressForAdapter(allowed[0], adapters);

        // One socket binds one address: with several adapters allowed, binding every adapter is the
        // only superset that keeps all of them reachable, so the sockets follow the OS route.
        return null;
    }

    private static IPAddress? ResolveAddressForAdapter(string? selection, IReadOnlyList<LanInterface> adapters)
    {
        if (string.IsNullOrEmpty(selection))
            return null;

        if (selection == LoopbackKey)
            return IPAddress.Loopback;

        for (var i = 0; i < adapters.Count; i++)
        {
            if (string.Equals(adapters[i].Name, selection, StringComparison.OrdinalIgnoreCase))
                return adapters[i].Address;
        }

        // The adapter is gone (unplugged, renamed, or the settings were copied from another machine):
        // binding nothing would silence the protocol, so fall back to all interfaces.
        return null;
    }

    private const string AnyAddress = "0.0.0.0";

    /// <summary>The stored adapter set of a protocol, without copying — resolve paths call this every
    /// frame, and the stored lists are never mutated after publication, so the reference is stable.</summary>
    private static IReadOnlyList<string> GetStoredAllowed(string protocolKey)
    {
        lock (_dataLock)
        {
            return ProtocolInterfaceSettings.Config.Interfaces.TryGetValue(protocolKey, out var allowed)
                       ? allowed
                       : [];
        }
    }

    private static void Store(string protocolKey, List<string> allowed)
    {
        if (allowed.Count == 0)
            ProtocolInterfaceSettings.Config.Interfaces.Remove(protocolKey);
        else
            ProtocolInterfaceSettings.Config.Interfaces[protocolKey] = allowed;
    }

    internal static List<string> NormalizeAllowed(IEnumerable<string>? allowed)
    {
        var result = new List<string>();
        if (allowed == null)
            return result;

        foreach (var name in allowed)
        {
            AddAllowedName(result, name);
        }

        return result;
    }

    internal static void AddAllowedName(List<string> target, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        var trimmed = name.Trim();
        if (target.Exists(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
            return;

        target.Add(trimmed);
    }

    private static bool ContainsAdapter(List<string> allowed, string adapterName)
        => allowed.Exists(existing => string.Equals(existing, adapterName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The usable adapters, refreshed in the background every few seconds. Enumerating the OS adapters
    /// can stall for hundreds of milliseconds, which must never land on the render thread — the first
    /// call enumerates inline (editor start-up, where the stall is invisible) and later refreshes run
    /// on a worker thread while callers keep using the previous list.
    /// </summary>
    internal static IReadOnlyList<LanInterface> CachedUsableInterfaces()
    {
        var now = Environment.TickCount64;
        var refreshedTicks = Volatile.Read(ref _adaptersRefreshedTicks);
        if (refreshedTicks >= 0 && now - refreshedTicks <= AdapterRefreshIntervalMs)
            return _adapters;

        // Cold start: fill the cache before the first bind instead of letting sockets come up on
        // "any" and restart once the worker catches up. A second thread asking while the first one
        // enumerates waits here instead of receiving the empty list, which would make a protocol
        // (or a resolver call) believe this machine has no adapters at all.
        if (Volatile.Read(ref _adaptersRefreshedTicks) < 0)
        {
            lock (_coldStartLock)
            {
                if (Volatile.Read(ref _adaptersRefreshedTicks) < 0)
                {
                    try
                    {
                        _adapters = LanInterfaces.GetUsable();
                    }
                    catch (Exception e)
                    {
                        Log.Warning($"Could not enumerate network adapters: {e.Message}");
                        _adapters = [];
                    }

                    Volatile.Write(ref _adaptersRefreshedTicks, Environment.TickCount64);
                }
            }

            return _adapters;
        }

        if (Interlocked.Exchange(ref _refreshInProgress, 1) != 0)
            return _adapters;

        ThreadPool.QueueUserWorkItem(_ =>
                         {
                             try
                             {
                                 var adapters = LanInterfaces.GetUsable();
                                 _adapters = adapters;
                                 _adaptersRefreshedTicks = Environment.TickCount64;
                             }
                             catch (Exception e)
                             {
                                 Log.Warning($"Could not refresh network adapters: {e.Message}");
                             }
                             finally
                             {
                                 Interlocked.Exchange(ref _refreshInProgress, 0);
                             }
                         });

        return _adapters;
    }

    private const int AdapterRefreshIntervalMs = 5000;
    private static IReadOnlyList<LanInterface> _adapters = [];
    private static long _adaptersRefreshedTicks = -1;
    private static int _refreshInProgress;
    private static readonly object _coldStartLock = new();
    private static readonly object _dataLock = new();
    private static readonly ProtocolInterfaceSettings _settings = new();
}
