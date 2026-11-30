#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using Newtonsoft.Json;
using T3.Core.Utils;
using Xunit;

namespace Core.Tests;

/// <summary>
/// Resolution rules for the per-protocol adapter matrix picked on the Networking settings page. The
/// pure resolver is tested against synthetic adapters, so no real network enumeration is involved.
/// </summary>
public class ProtocolInterfacesTests
{
    private static readonly LanInterface Ethernet = new("Ethernet 2",
                                                        "Realtek PCIe GbE",
                                                        IPAddress.Parse("10.0.0.69"),
                                                        IPAddress.Parse("255.255.255.0"),
                                                        IPAddress.Parse("10.0.0.255"),
                                                        true);

    private static readonly LanInterface Wifi = new("Wi-Fi",
                                                    "Intel AX210",
                                                    IPAddress.Parse("192.168.1.42"),
                                                    IPAddress.Parse("255.255.255.0"),
                                                    IPAddress.Parse("192.168.1.255"),
                                                    true);

    private static readonly List<LanInterface> Adapters = [Ethernet, Wifi];

    [Fact]
    public void EmptyOrMissingSetResolvesToBindAllAddress()
    {
        Assert.Equal("0.0.0.0", ProtocolInterfaces.ResolveAddressStringForSelection([], Adapters));
        Assert.Equal("0.0.0.0", ProtocolInterfaces.ResolveAddressStringForSelection(null, Adapters));
    }

    [Fact]
    public void LoopbackSetResolvesToLoopbackAddress()
    {
        Assert.Equal("127.0.0.1", ProtocolInterfaces.ResolveAddressStringForSelection([ProtocolInterfaces.LoopbackKey], Adapters));
    }

    [Fact]
    public void SingleAdapterSetResolvesToAdapterAddressCaseInsensitive()
    {
        Assert.Equal("10.0.0.69", ProtocolInterfaces.ResolveAddressStringForSelection(["ethernet 2"], Adapters));
        Assert.Equal("192.168.1.42", ProtocolInterfaces.ResolveAddressStringForSelection(["Wi-Fi"], Adapters));
    }

    [Fact]
    public void MissingAdapterFallsBackToBindAll()
    {
        Assert.Equal("0.0.0.0", ProtocolInterfaces.ResolveAddressStringForSelection(["Ethernet 5"], Adapters));
        Assert.Equal("0.0.0.0", ProtocolInterfaces.ResolveAddressStringForSelection(["Wi-Fi"], []));
    }

    [Fact]
    public void SeveralAllowedAdaptersResolveToBindAll()
    {
        Assert.Equal("0.0.0.0", ProtocolInterfaces.ResolveAddressStringForSelection(["Ethernet 2", "Wi-Fi"], Adapters));
        Assert.Equal("0.0.0.0", ProtocolInterfaces.ResolveAddressStringForSelection(["Ethernet 2", "Ethernet 5"], Adapters));
        Assert.Null(ProtocolInterfaces.ResolveAddressForSelection(["Ethernet 2", "Wi-Fi"], Adapters));
    }

    [Fact]
    public void IPAddressVariantReturnsNullForUnrestrictedAndAdapterForSinglePins()
    {
        Assert.Null(ProtocolInterfaces.ResolveAddressForSelection(null, Adapters));
        Assert.Null(ProtocolInterfaces.ResolveAddressForSelection([], Adapters));
        Assert.Equal(IPAddress.Loopback, ProtocolInterfaces.ResolveAddressForSelection([ProtocolInterfaces.LoopbackKey], Adapters));
        Assert.Equal(IPAddress.Parse("10.0.0.69"), ProtocolInterfaces.ResolveAddressForSelection(["Ethernet 2"], Adapters));
        Assert.Null(ProtocolInterfaces.ResolveAddressForSelection(["Gone"], Adapters));
    }

    [Fact]
    public void NormalizeAllowedTrimsAndDedupesCaseInsensitive()
    {
        Assert.Equal(["Wi-Fi"], ProtocolInterfaces.NormalizeAllowed([" Wi-Fi ", "wi-fi", "", null!, "Wi-Fi"]));
        Assert.Empty(ProtocolInterfaces.NormalizeAllowed(null));
    }

    [Fact]
    public void EveryLaserTransportProtocolHasAMatrixRow()
    {
        var keys = new HashSet<string>();
        foreach (var (key, _) in ProtocolInterfaces.Protocols)
            keys.Add(key);

        // Each of these is read by a laser transport's bind; a missing row would silently bind every
        // adapter with no way to pin it from the settings window.
        foreach (var key in new[]
                     {
                         ProtocolInterfaces.Keys.Ponk, ProtocolInterfaces.Keys.ShowNet,
                         ProtocolInterfaces.Keys.LaserCube, ProtocolInterfaces.Keys.Idn,
                         ProtocolInterfaces.Keys.Citp,
                     })
        {
            Assert.Contains(key, keys);
        }
    }

    [Fact]
    public void ConverterReadsSingleNamesAndListsAlike()
    {
        const string json = """
                            {"Interfaces":{"ArtNet":"Ethernet 2","Udp":"","Osc":["Loopback","Wi-Fi"]}}
                            """;
        var data = JsonConvert.DeserializeObject<ProtocolInterfaceData>(json)!;

        var artNet = Assert.Single(data.Interfaces["ArtNet"]);
        Assert.Equal("Ethernet 2", artNet);
        Assert.False(data.Interfaces.ContainsKey("Udp"));

        Assert.Equal(["Loopback", "Wi-Fi"], data.Interfaces["Osc"]);
    }

    [Fact]
    public void ConverterWritesListsAndRoundTrips()
    {
        var data = new ProtocolInterfaceData();
        data.Interfaces["ArtNet"] = ["Ethernet 2", "Wi-Fi"];
        data.Interfaces["Sacn"] = [];

        var json = JsonConvert.SerializeObject(data);

        Assert.Contains("\"ArtNet\":[\"Ethernet 2\",\"Wi-Fi\"]", json);
        Assert.DoesNotContain("Sacn", json);

        var roundTripped = JsonConvert.DeserializeObject<ProtocolInterfaceData>(json)!;
        Assert.Equal(["Ethernet 2", "Wi-Fi"], roundTripped.Interfaces["ArtNet"]);
        Assert.False(roundTripped.Interfaces.ContainsKey("Sacn"));
    }
}
