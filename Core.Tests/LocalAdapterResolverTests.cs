#nullable enable
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using T3.Core.Show;
using T3.Core.Utils;
using Xunit;

namespace Core.Tests;

public class LocalAdapterResolverTests
{
    [Fact]
    public void EmptyAddressIsLeftAlone()
    {
        var resolver = new LocalAdapterResolver();
        resolver.Update("", null, 0);

        Assert.Equal("", resolver.EffectiveIp);
        Assert.Null(resolver.SubnetMask);
    }

    [Fact]
    public void LoopbackIsKept()
    {
        var resolver = new LocalAdapterResolver();
        resolver.Update("127.0.0.1", null, 0);

        Assert.Equal("127.0.0.1", resolver.EffectiveIp);
    }

    [Fact]
    public void OwnAddressIsKept()
    {
        var own = FirstOwnAddress();
        if (own == null)
            return;

        var resolver = new LocalAdapterResolver();
        resolver.Update(own.ToString(), null, 0);

        Assert.Equal(own.ToString(), resolver.EffectiveIp);
        Assert.NotNull(resolver.SubnetMask);
    }

    [Fact]
    public void AddressOfAnotherMachineFallsBackToAnOwnAdapter()
    {
        // The last-resort pick is the first usable adapter in LanInterfaces' wired-first order, which on
        // machines with virtual Ethernet adapters (WSL, Hyper-V) need not carry a /24 mask: assert against
        // the resolver's own adapter source instead of a stricter /24-only set.
        var usable = LanInterfaces.GetUsable()
                                  .Where(i => !IPAddress.IsLoopback(i.Address))
                                  .Select(i => i.Address.ToString())
                                  .ToArray();
        if (usable.Length == 0)
            return; // no usable adapter anywhere: the resolver keeps the foreign address

        // 203.0.113.0/24 is documentation space: no machine here holds it, so the pick must be one of ours.
        var resolver = new LocalAdapterResolver();
        resolver.Update("203.0.113.77", null, 0);

        Assert.NotEqual("203.0.113.77", resolver.EffectiveIp);
        Assert.Contains(resolver.EffectiveIp, usable);
        Assert.NotNull(resolver.SubnetMask);
    }

    [Fact]
    public void NeighbourInTheSameSubnetResolvesToTheOwnAdapterOfThatSubnet()
    {
        var own = FirstOwnAddress();
        if (own == null)
            return;

        var bytes = own.GetAddressBytes();
        bytes[3] = (byte)(bytes[3] == 250 ? 249 : 250);
        var neighbour = new IPAddress(bytes);
        var resolver = new LocalAdapterResolver();
        resolver.Update(neighbour.ToString(), null, 0);

        Assert.Equal(own.ToString(), resolver.EffectiveIp);
    }

    [Fact]
    public void LastResortPrefersAPlausiblePhysicalAdapterOverAVirtualOne()
    {
        var adapters = new[]
                           {
                               new LocalAdapterResolver.Adapter(IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), "Loopback", "Loopback"),
                               new LocalAdapterResolver.Adapter(IPAddress.Parse("172.28.64.1"), IPAddress.Parse("255.255.240.0"),
                                                                "vEthernet (WSL (Hyper-V hypervisor))", "Hyper-V Virtual Ethernet Adapter"),
                               new LocalAdapterResolver.Adapter(IPAddress.Parse("10.0.0.233"), IPAddress.Parse("255.255.255.0"),
                                                                "Ethernet", "Realtek PCIe GbE Family Controller"),
                           };

        var pick = LocalAdapterResolver.PickLastResort(adapters);

        Assert.NotNull(pick);
        Assert.Equal(IPAddress.Parse("10.0.0.233"), pick!.Ip);
    }

    [Fact]
    public void LastResortKeepsTheFirstUsablePickWhenOnlyVirtualAdaptersExist()
    {
        var adapters = new[]
                           {
                               new LocalAdapterResolver.Adapter(IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), "Loopback", "Loopback"),
                               new LocalAdapterResolver.Adapter(IPAddress.Parse("172.28.64.1"), IPAddress.Parse("255.255.240.0"),
                                                                "vEthernet (WSL (Hyper-V hypervisor))", "Hyper-V Virtual Ethernet Adapter"),
                           };

        var pick = LocalAdapterResolver.PickLastResort(adapters);

        Assert.NotNull(pick);
        Assert.Equal(IPAddress.Parse("172.28.64.1"), pick!.Ip);
    }

    [Fact]
    public void VirtualAdapterMarkersAreRecognized()
    {
        Assert.True(LocalAdapterResolver.IsLikelyVirtualAdapter("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter"));
        Assert.True(LocalAdapterResolver.IsLikelyVirtualAdapter("Ethernet 2", "VMware Virtual Ethernet Adapter for VMnet8"));
        Assert.True(LocalAdapterResolver.IsLikelyVirtualAdapter("OpenVPN Wintun", "Wintun Userspace Tunnel"));

        Assert.False(LocalAdapterResolver.IsLikelyVirtualAdapter("Ethernet", "Realtek PCIe GbE Family Controller"));
        Assert.False(LocalAdapterResolver.IsLikelyVirtualAdapter("Wi-Fi", "Intel(R) Wi-Fi 6 AX200 160MHz"));
        Assert.False(LocalAdapterResolver.IsLikelyVirtualAdapter("Ethernet 2", "Intel(R) I211 Gigabit Network Connection"));
    }

    private static IPAddress? FirstOwnAddress() => OwnAddresses().FirstOrDefault();

    // Only /24 or wider-prefix adapters make the neighbour test meaningful, so keep to ordinary LAN adapters.
    private static IPAddress[] OwnAddresses()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
                               .Where(ni => ni.OperationalStatus == OperationalStatus.Up
                                            && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                               .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                               .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork
                                           && a.IPv4Mask.ToString() == "255.255.255.0")
                               .Select(a => a.Address)
                               .ToArray();
    }
}
