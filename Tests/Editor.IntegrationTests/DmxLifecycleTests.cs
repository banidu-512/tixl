using System.Linq;
using System.Net;
using System.Net.Sockets;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Editor.IntegrationTests;

[Collection("Editor")]
public sealed class DmxLifecycleTests(EditorFixture editor)
{
    [Theory]
    [InlineData("ArtnetOutput", 6454)]
    [InlineData("SacnOutput", 5568)]
    [InlineData("SacnInput", 5568)]
    public void DeleteActiveOperator_ReleasesPort_AndAllowsRecreation(string symbolName, int port)
    {
        editor.OpenPlayground();
        var client = editor.Client;
        Assert.True(PortIsFree(port), $"Close other DMX applications using UDP port {port} before running this test.");

        for (var cycle = 0; cycle < 2; cycle++)
        {
            Guid? child = client.AddOp(symbolName);
            try
            {
                // The bind address comes from Settings → Networking per machine; the op defaults
                // to all interfaces, which is exactly what the port-release check needs.
                if (symbolName == "SacnInput")
                {
                    client.SetInput(child.Value, "Active", JToken.FromObject(true));
                }
                else
                {
                    client.SetInput(child.Value, "TargetIpAddress", JToken.FromObject("127.0.0.1"));
                    client.SetInput(child.Value, "SendUnicast", JToken.FromObject(true));
                    client.SetInput(child.Value, "SendTrigger", JToken.FromObject(true));
                    client.SetInput(child.Value, symbolName == "SacnOutput" ? "DiscoverSources" : "PrintArtnetPoll",
                                    JToken.FromObject(true));
                }

                client.Call("getOutput", new { childId = child.Value, update = true }).Require("evaluate DMX operator");
                Assert.True(SpinWait.SpinUntil(() => !PortIsFree(port), TimeSpan.FromSeconds(5)),
                            $"{symbolName} did not bind UDP port {port}.");

                client.DeleteOp(child.Value);
                child = null;
                Assert.True(SpinWait.SpinUntil(() => PortIsFree(port), TimeSpan.FromSeconds(5)),
                            $"Deleting {symbolName} did not release UDP port {port}.");
            }
            finally
            {
                if (child.HasValue)
                    client.DeleteOp(child.Value);
            }
        }
    }

    /// <summary>True when no UDP listener holds the port on any local address. The ops bind the
    /// adapter chosen by Settings → Networking, so a loopback bind probe would report a free port
    /// while the op correctly holds it on the LAN address.</summary>
    private static bool PortIsFree(int port)
    {
        var listeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                            .GetActiveUdpListeners()
                            .Where(l => l.Port == port);
        return !listeners.Any();
    }
}
