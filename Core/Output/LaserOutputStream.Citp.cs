#nullable enable
using System;
using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LaserCore.EtherDream.Net.Device;
using LaserCore.EtherDream.Net.Discovery;
using LaserCore.EtherDream.Net.Dto;
using LaserCore.EtherDream.Net.Enums;
using T3.Core.DataTypes;
using T3.Core.Logging;
using T3.Core.Operator.Interfaces;
using T3.Core.Utils;


namespace T3.Core.Output;

public sealed partial class LaserOutputStream : IDisposable
{
    #region CITP stream - one feed of the machine's shared CITP source

    /// <summary>
    /// The device side of one laser plug on the shared CITP source (<see cref="CitpLaserHub"/>):
    /// registers the plug's output as a feed - "Physical Output" N of the one "TiXL" source - and
    /// feeds it queued frames. The hub owns the session, the discovery and the wire format (one
    /// source, N feeds, frames tagged with the feed index - the MadMapper shape of the protocol,
    /// which is what lets a receiver bind every feed separately); this adapter mirrors the plug's
    /// settings onto its feed and reports the session state.
    /// </summary>
    private sealed class CitpStream : IStream
    {
        public CitpStream(LaserPlug plug)
        {
            var device = plug.CitpSettings;
            _feedName = device.ResolveFeedName(plug.Name);
            _directHost = plug.Address ?? string.Empty;
            _directPort = plug.Port > 0 ? plug.Port : 0;
            _localAddress = ResolveLocalBind(ProtocolInterfaces.Keys.Citp);

            // A last adapter unregistering can retire the shared hub at the same moment a rebuilt
            // adapter registers. Retry against the registry entry the retire removes.
            for (var attempt = 0; ; attempt++)
            {
                _hub = CitpLaserHub.GetOrCreate(_directHost, _directPort, _localAddress);
                try
                {
                    _feed = _hub.RegisterFeed(_feedName);
                    break;
                }
                catch (InvalidOperationException) when (attempt < 4)
                {
                    Thread.Sleep(1);
                }
            }

            ApplyLiveSettings(plug);
        }

        private readonly CitpLaserHub _hub;
        private readonly CitpLaserFeed _feed;
        private readonly string _feedName;
        private readonly string _directHost;
        private readonly int _directPort;
        private readonly string _localAddress;

        private int _disposed;

        public bool IsConnected => _hub.IsConnected;
        public IStatusProvider.StatusLevel StatusLevel => _hub.StatusLevel;

        public string StatusMessage
        {
            get
            {
                var session = _hub.StatusMessage;
                return _feed.Active
                           ? $"{session} - feed {_feed.Index + 1} '{_feed.Name}' at {_feed.RequiredFps} fps"
                           : $"{session} - feed {_feed.Index + 1} '{_feed.Name}' idle";
            }
        }

        public bool MatchesPlug(LaserPlug plug) => DescribeMismatch(plug) == null;

        /// <summary>Settings the running feed takes without a rebuild: brightness ceiling, channel
        /// order, keepalive. The feed name and the target need a new registration.</summary>
        public void ApplyLiveSettings(LaserPlug plug)
        {
            var device = plug.CitpSettings;
            _feed.MaxBrightness = Math.Clamp(device.MaxBrightness, 0f, 1f);
            _feed.SwapColorChannels = device.SwapColorChannels;
            _feed.Keepalive = device.Keepalive;
        }

        public string? DescribeMismatch(LaserPlug plug)
        {
            var device = plug.CitpSettings;
            var feedName = device.ResolveFeedName(plug.Name);
            var directPort = plug.Port > 0 ? plug.Port : 0;

            if (feedName != _feedName)
                return $"feed name '{_feedName}' -> '{feedName}'";

            // A plug re-pinned to the peer the source is already talking to is the same session.
            var address = plug.Address ?? string.Empty;
            if ((address != _directHost || directPort != _directPort) && !_hub.IsConnectedTo(address, directPort))
                return $"target '{_directHost}:{_directPort}' -> '{address}:{directPort}'";
            var localBind = ResolveLocalBind(ProtocolInterfaces.Keys.Citp);
            if (localBind != _localAddress)
                return $"local bind '{_localAddress}' -> '{localBind}'";

            return null;
        }

        public void SubmitFrame(in LaserFrame frame)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _hub.SubmitFrame(_feed, in frame);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _hub.UnregisterFeed(_feed);
        }
    }
    #endregion
}
