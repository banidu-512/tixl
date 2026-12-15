#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using T3.Core.Utils;

namespace T3.Core.Show;

/// <summary>
/// Chooses the network adapter a DMX output binds to. A project shared by a failover pair or a boygroup stores one
/// local address, but every machine has its own, so a machine that does not hold the stored address binds the
/// adapter in the same subnet instead (then one in the target's subnet, then the first usable one).
/// </summary>
public sealed class LocalAdapterResolver
{
    /// <summary>The address to bind: the stored one when this machine has it, otherwise the substitute.</summary>
    public string? EffectiveIp { get; private set; }

    /// <summary>Subnet mask of the chosen adapter, or null when none was found.</summary>
    public IPAddress? SubnetMask { get; private set; }

    /// <summary>
    /// Re-evaluates when the stored or target address changed, and every two seconds while the stored address is
    /// missing here (an adapter may come up later). Cheap otherwise: no allocations per call.
    /// </summary>
    public void Update(string? configured, string? target, double time)
    {
        if (configured == _configured && target == _target && (_isExact || time - _lastRefreshTime <= RetryIntervalSeconds))
            return;

        _configured = configured;
        _target = target;
        _lastRefreshTime = time;

        EffectiveIp = configured;
        SubnetMask = null;
        _isExact = false;
        if (string.IsNullOrEmpty(configured))
            return;

        var adapters = ListAdapters();
        var adapter = adapters.FirstOrDefault(a => a.Ip.ToString() == configured);
        _isExact = adapter != null;
        adapter ??= FindInSubnetOf(adapters, configured)
                    ?? FindInSubnetOf(adapters, target)
                    ?? PickLastResort(adapters);
        if (adapter == null)
            return;

        EffectiveIp = adapter.Ip.ToString();
        SubnetMask = adapter.Mask;
    }

    private static Adapter? FindInSubnetOf(Adapter[] adapters, string? address)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var bytes = ip.GetAddressBytes();
        foreach (var adapter in adapters)
        {
            if (IPAddress.IsLoopback(adapter.Ip))
                continue;

            var adapterBytes = adapter.Ip.GetAddressBytes();
            var mask = adapter.Mask.GetAddressBytes();
            var same = true;
            for (var i = 0; i < 4 && same; i++)
                same = (bytes[i] & mask[i]) == (adapterBytes[i] & mask[i]);

            if (same)
                return adapter;
        }

        return null;
    }

    /// <summary>
    /// The fallback of last resort, reached when neither the stored address nor the target's subnet
    /// matches any adapter here. A virtual adapter (WSL, Hyper-V, VMware, VPN taps) cannot reach the
    /// show network, so a plausible physical NIC wins; the plain first-usable pick remains the
    /// answer when only virtual adapters exist.
    /// </summary>
    internal static Adapter? PickLastResort(Adapter[] adapters)
    {
        return adapters.FirstOrDefault(a => !IPAddress.IsLoopback(a.Ip) && !IsLikelyVirtualAdapter(a.Name, a.Description))
               ?? adapters.FirstOrDefault(a => !IPAddress.IsLoopback(a.Ip));
    }

    /// <summary>
    /// Name/description markers of virtual network adapters. Only the fallback of last resort
    /// consults this: an adapter in the target's subnet is always the right pick, virtual or not.
    /// </summary>
    internal static bool IsLikelyVirtualAdapter(string name, string description)
    {
        var haystack = $"{name} {description}";
        foreach (var marker in VirtualAdapterMarkers)
        {
            if (haystack.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static readonly string[] VirtualAdapterMarkers =
    [
        "vEthernet",
        "Hyper-V",
        "WSL",
        "VMware",
        "VirtualBox",
        "Virtual Adapter",
        "Virtual Ethernet",
        "TAP-",
        "TAP Adapter",
        "OpenVPN",
        "WireGuard",
        "VPN",
    ];

    private static Adapter[] ListAdapters()
    {
        try
        {
            // Through the shared 5 s background cache: this is called from the DMX operators' Update
            // whenever the stored address is not local (the normal case on a second machine), and
            // enumerating adapters with GetIPProperties stalls for hundreds of milliseconds — too
            // much for a per-frame path (the direct call used to hitch the frame every 2 s).
            return ProtocolInterfaces.CachedUsableInterfaces()
                                    .Select(i => new Adapter(i.Address, i.SubnetMask ?? IPAddress.Parse("255.255.255.255"), i.Name, i.Description))
                                    .Prepend(new Adapter(IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), "Loopback", "Loopback"))
                                    .ToArray();
        }
        catch
        {
            return [new Adapter(IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), "Loopback", "Loopback")];
        }
    }

    internal sealed record Adapter(IPAddress Ip, IPAddress Mask, string Name, string Description);

    private const double RetryIntervalSeconds = 2.0;
    private string? _configured;
    private string? _target;
    private double _lastRefreshTime;
    private bool _isExact;
}
