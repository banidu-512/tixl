#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using DataChannelDotnet;
using DataChannelDotnet.Bindings;
using DataChannelDotnet.Data;
using DataChannelDotnet.Impl;
using Newtonsoft.Json.Linq;
using T3.Core.Logging;
using T3.Editor.Collab;
using T3.Editor.Gui.UiHelpers;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Realtime dashboard transport over the same WebRTC stack collab uses (DataChannelDotnet). The
/// EDITOR is the offerer: it creates the peer and the data channel with plain host candidates, so
/// the browser's mDNS-obfuscated candidates are never on the critical path. The page polls the
/// signaling endpoint for the offer, answers, and exchanges remaining ICE candidates. Everything
/// degrades gracefully: when the native library is missing (macOS arm64), negotiation fails, or
/// the channel closes, the dashboard stays on its HTTP polling loop.
/// </summary>
public sealed class DashboardRtcTransport : IDisposable, IDashboardRealtimeTransport
{
    /// <summary>Pre-answer ICE candidates kept for the flush after the answer arrives.</summary>
    private const int MaxPendingCandidates = 32;

    public event Action<string>? JsonLineReceived;

    private readonly object _lock = new();
    private RtcPeerConnection? _connection;
    private IRtcDataChannel? _channel;
    private readonly List<RtcCandidate> _pendingRemoteCandidates = [];
    private readonly List<RtcCandidate> _pendingLocalCandidates = [];
    private string? _pendingOffer;
    private bool _remoteDescriptionSet;
    private bool _disposed;

    /// <summary>
    /// Set from the native state-change callback when the peer died; the actual teardown is
    /// deferred off the callback thread, because disposing a peer from inside its own callback has
    /// crashed the editor before (the collab transport flags and defers for the same reason).
    /// </summary>
    private bool _teardownPending;

    public string? HandleSignal(string payloadJson)
    {
        JObject json;
        try
        {
            json = JObject.Parse(payloadJson);
        }
        catch (Exception)
        {
            return null;
        }

        lock (_lock)
        {
            if (_disposed)
                return null;

            if (_teardownPending)
            {
                // The browser's self-heal keeps polling even after the peer died, so this runs
                // promptly — never from inside the native callback that requested it.
                _teardownPending = false;
                TeardownConnection();
            }

            try
            {
                return json["t"]?.Value<string>() switch
                {
                    "poll" => HandlePoll(),
                    "answer" => HandleAnswer(json),
                    "ice" => HandleRemoteCandidate(json),
                    _ => null,
                };
            }
            catch (Exception e)
            {
                Log.Debug($"Control-surface WebRTC: signaling failed ({e.Message})");
                TeardownConnection();
                return null;
            }
        }
    }

    public void SendJsonLine(string json)
    {
        lock (_lock)
        {
            if (_channel is not { IsOpen: true })
                return;

            try
            {
                _channel.Send(Encoding.UTF8.GetBytes(json + "\n"));
            }
            catch (Exception e)
            {
                Log.Debug($"Control-surface WebRTC: send failed ({e.Message})");
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            TeardownConnection();
        }
    }

    /// <summary>
    /// The first poll starts negotiation: the editor offers with plain host candidates, bundled so
    /// the page can apply everything in one step. Later polls deliver ICE candidates that were
    /// still gathering after the offer was taken.
    /// </summary>
    private string HandlePoll()
    {
        if (_pendingOffer == null)
            EnsurePeerAndOffer();

        if (_pendingOffer == null)
        {
            Log.Debug("Control-surface WebRTC is unavailable on this platform; the dashboard stays on HTTP polling.");
            return "{}";
        }

        var offer = new JObject
        {
            ["t"] = "offer",
            ["sdp"] = _pendingOffer,
        };
        var bundled = new JArray();
        foreach (var candidate in _pendingLocalCandidates)
        {
            bundled.Add(new JObject
            {
                ["candidate"] = candidate.Content,
                ["mid"] = candidate.Mid ?? "",
            });
        }

        offer["candidates"] = bundled;
        offer["iceServers"] = new JArray(IceServerUrls);
        _pendingLocalCandidates.Clear();
        _pendingOffer = null;
        return offer.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>
    /// ICE servers for the browser side. Without one Chromium answers with mDNS-obfuscated host
    /// candidates only, which libdatachannel cannot pair against, so the controlling side has no
    /// usable candidate pairs and connectivity checks never start.
    /// </summary>
    private static string[] IceServerUrls
    {
        get
        {
            var configured = UserSettings.Config.CollabWebRtcIceServers?.Split(',', StringSplitOptions.RemoveEmptyEntries);
            return configured is { Length: > 0 } ? configured : [CollabWebRtc.DefaultIceServer];
        }
    }

    private void EnsurePeerAndOffer()
    {
        if (_connection != null)
            return;

        var configuration = CollabWebRtc.CreateConfiguration(
            UserSettings.Config.CollabWebRtcIceServers?.Split(',', StringSplitOptions.RemoveEmptyEntries));
        _connection = CollabWebRtc.TryCreatePeer(configuration);
        if (_connection == null)
            return;

        _connection.OnLocalDescriptionSafe += OnLocalDescription;
        _connection.OnCandidateSafe += OnLocalCandidate;
        _connection.OnConnectionStateChange += OnConnectionStateChanged;

        var channel = _connection.CreateDataChannel(new RtcCreateDataChannelArgs
        {
            Label = "tixl-dashboard",
            Protocol = RtcDataChannelProtocol.Binary,
        });
        AttachChannel(channel);
        _connection.SetLocalDescription(RtcDescriptionType.Offer);
    }

    private string HandleAnswer(JObject json)
    {
        _connection?.SetRemoteDescription(new RtcDescription
        {
            Sdp = json["sdp"]?.Value<string>() ?? "",
            Type = RtcDescriptionType.Answer,
        });
        _remoteDescriptionSet = true;
        Log.Debug("Control-surface WebRTC: browser answer applied.");
        FlushPendingRemoteCandidates();
        return "{}";
    }

    private string HandleRemoteCandidate(JObject json)
    {
        var candidate = new RtcCandidate
        {
            Content = json["candidate"]?.Value<string>() ?? "",
            Mid = json["mid"]?.Value<string>() ?? "",
        };

        if (!_remoteDescriptionSet)
        {
            // Bound the pre-answer buffer: a client that sends ICE without ever answering could
            // otherwise append forever.
            if (_pendingRemoteCandidates.Count < MaxPendingCandidates)
                _pendingRemoteCandidates.Add(candidate);
        }
        else
        {
            _connection?.AddRemoteCandidate(candidate);
        }

        Log.Debug($"Control-surface WebRTC: remote candidate received ({candidate.Content}).");
        return "{}";
    }

    private void FlushPendingRemoteCandidates()
    {
        foreach (var candidate in _pendingRemoteCandidates)
        {
            try
            {
                _connection?.AddRemoteCandidate(candidate);
            }
            catch (Exception e)
            {
                Log.Debug($"Control-surface WebRTC: ignored a stale ICE candidate ({e.Message})");
            }
        }

        _pendingRemoteCandidates.Clear();
    }

    private void AttachChannel(IRtcDataChannel channel)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _channel = channel;
            channel.OnOpen += _ => Log.Debug("Control-surface WebRTC: data channel open.");
            channel.OnClose += _ => _channel = null;
            channel.OnBinaryReceivedSafe += OnBinaryReceived;
            // The browser sends JSON.stringify(...) strings, which arrive as text messages.
            channel.OnTextReceivedSafe += (_, data) =>
            {
                Log.Debug($"Control-surface WebRTC: received {data.Text.Length} chars ({data.Text}).");
                JsonLineReceived?.Invoke(data.Text);
            };
        }
    }

    private void OnBinaryReceived(IRtcDataChannel _, DataChannelDotnet.Events.RtcBinaryReceivedEventSafe message)
    {
        var line = Encoding.UTF8.GetString(message.Data.ToArray());
        Log.Debug($"Control-surface WebRTC: received {message.Data.Length} bytes ({line}).");
        JsonLineReceived?.Invoke(line);
    }

    private void OnLocalDescription(IRtcPeerConnection _, RtcDescription description)
    {
        lock (_lock)
        {
            if (description.Type == RtcDescriptionType.Offer && _pendingOffer == null)
            {
                _pendingOffer = description.Sdp;
                Log.Debug("Control-surface WebRTC: dashboard offer is ready for the page.");
            }
        }
    }

    private void OnLocalCandidate(IRtcPeerConnection _, RtcCandidate candidate)
    {
        if (string.IsNullOrEmpty(candidate.Content))
            return;

        lock (_lock)
        {
            _pendingLocalCandidates.Add(candidate);
        }
    }

    private void OnConnectionStateChanged(IRtcPeerConnection sender, rtcState state)
    {
        Log.Debug($"Control-surface WebRTC: peer connection state {state}.");
        if (state is rtcState.RTC_FAILED or rtcState.RTC_CLOSED)
        {
            lock (_lock)
            {
                // A delayed dispatch from an already-disposed peer must not schedule the teardown
                // of a peer that was created after it: only the current connection may flag.
                if (!ReferenceEquals(sender, _connection))
                    return;

                // Flag only: disposing the peer from inside its own native callback risks a
                // deadlock or native use-after-free; the next signaling poll performs the teardown.
                _teardownPending = true;
            }
        }
    }

    private void TeardownConnection()
    {
        _channel = null;
        _remoteDescriptionSet = false;
        _pendingOffer = null;
        _pendingLocalCandidates.Clear();
        _pendingRemoteCandidates.Clear();
        _connection?.Dispose();
        _connection = null;
    }
}
