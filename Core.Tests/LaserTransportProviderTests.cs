using System;
using System.Collections.Generic;
using T3.Core.Operator.Interfaces;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// The transport-provider seam: an optional package registers a transport for a plug kind and the
/// stream creation consults it before Core's built-in switch. The tests pin the contract the
/// package system relies on - registration order, kind matching, and that a broken package costs
/// one plug's stream instead of the editor.
/// </summary>
public class LaserTransportProviderTests
{
    private sealed class StubProvider : ILaserTransportProvider
    {
        private readonly bool _throws;
        private readonly ILaserTransport? _transport;

        public StubProvider(string kind, ILaserTransport? transport, bool throws = false)
        {
            PlugKind = kind;
            _transport = transport;
            _throws = throws;
        }

        public string PlugKind { get; }
        public int CreateCalls { get; private set; }

        public ILaserTransport? Create(LaserPlug plug)
        {
            CreateCalls++;
            if (_throws)
                throw new InvalidOperationException("boom");
            return _transport;
        }
    }

    private sealed class StubTransport : ILaserTransport
    {
        public void SubmitFrame(in LaserFrame frame) { }
        public bool IsConnected => true;
        public IStatusProvider.StatusLevel StatusLevel => IStatusProvider.StatusLevel.Success;
        public string StatusMessage => "stub";
        public string? DescribeMismatch(LaserPlug plug) => null;
        public void Dispose() { }
    }

    private static LaserPlug Plug(string kind) => new() { Name = "test", Kind = kind, Address = "127.0.0.1" };

    [Fact]
    public void RegisteredProvider_IsReturnedForItsKind()
    {
        var transport = new StubTransport();
        var provider = new StubProvider("Custom", transport);
        LaserTransportProviders.Register(provider);
        try
        {
            var found = LaserTransportProviders.TryCreateExternal(Plug("Custom"));
            Assert.Same(transport, found);
        }
        finally
        {
            LaserTransportProviders.Unregister(provider);
        }
    }

    [Fact]
    public void KindMatching_IsCaseInsensitive()
    {
        var transport = new StubTransport();
        var provider = new StubProvider("custom", transport);
        LaserTransportProviders.Register(provider);
        try
        {
            Assert.Same(transport, LaserTransportProviders.TryCreateExternal(Plug("CUSTOM")));
        }
        finally
        {
            LaserTransportProviders.Unregister(provider);
        }
    }

    [Fact]
    public void OtherKinds_AreNotServiced()
    {
        var transport = new StubTransport();
        var provider = new StubProvider("Custom", transport);
        LaserTransportProviders.Register(provider);
        try
        {
            Assert.Null(LaserTransportProviders.TryCreateExternal(Plug("EtherDream")));
            Assert.Equal(0, provider.CreateCalls); // never even asked
        }
        finally
        {
            LaserTransportProviders.Unregister(provider);
        }
    }

    [Fact]
    public void ThrowingProvider_DoesNotEscape_AndFallsThrough()
    {
        var throwing = new StubProvider("Shared", null, throws: true);
        var working = new StubTransport();
        var good = new StubProvider("Shared", working);

        LaserTransportProviders.Register(throwing);
        LaserTransportProviders.Register(good);
        try
        {
            // A package that throws must not break the editor, and the next provider still runs.
            Assert.Same(working, LaserTransportProviders.TryCreateExternal(Plug("Shared")));
        }
        finally
        {
            LaserTransportProviders.Unregister(throwing);
            LaserTransportProviders.Unregister(good);
        }
    }

    [Fact]
    public void NullTransport_FallsThroughToTheNextProvider()
    {
        var working = new StubTransport();
        var empty = new StubProvider("Shared2", null);
        var good = new StubProvider("Shared2", working);

        LaserTransportProviders.Register(empty);
        LaserTransportProviders.Register(good);
        try
        {
            Assert.Same(working, LaserTransportProviders.TryCreateExternal(Plug("Shared2")));
        }
        finally
        {
            LaserTransportProviders.Unregister(empty);
            LaserTransportProviders.Unregister(good);
        }
    }

    [Fact]
    public void UnregisteredProvider_IsNoLongerAsked()
    {
        var transport = new StubTransport();
        var provider = new StubProvider("Gone", transport);
        LaserTransportProviders.Register(provider);
        LaserTransportProviders.Unregister(provider);

        Assert.Null(LaserTransportProviders.TryCreateExternal(Plug("Gone")));
        Assert.Equal(0, provider.CreateCalls);
    }

    [Fact]
    public void Snapshot_IsImmutableWhileEnumerating()
    {
        var provider = new StubProvider("Snap", new StubTransport());
        LaserTransportProviders.Register(provider);
        try
        {
            var snapshot = LaserTransportProviders.All;
            LaserTransportProviders.Unregister(provider);

            // The earlier snapshot keeps its contents: enumerating it can never throw mid-change.
            Assert.Contains(provider, snapshot);
        }
        finally
        {
            LaserTransportProviders.Unregister(provider);
        }
    }
}
