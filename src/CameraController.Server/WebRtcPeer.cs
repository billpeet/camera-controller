using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace CameraController.Server;

// Accept only the fields needed for one receive-only VP8 transceiver.
// Never let a remote SDP tell this service which hosts or ports to contact.
// The browser initiates ICE checks to the one advertised interface.
record PreviewOffer(string Ufrag, string Password, string Fingerprint, int Payload)
{
    public string? Sdp()
    {
        if (Payload is < 96 or > 127 || Ufrag == null || Password == null || Fingerprint == null ||
            !Regex.IsMatch(Ufrag, @"\A[A-Za-z0-9+/]{4,256}\z") ||
            !Regex.IsMatch(Password, @"\A[A-Za-z0-9+/]{22,256}\z") ||
            !Regex.IsMatch(Fingerprint, @"\A(?:[0-9a-fA-F]{2}:){31}[0-9a-fA-F]{2}\z")) return null;

        return string.Join("\r\n", "v=0", "o=- 1 1 IN IP4 0.0.0.0", "s=-", "t=0 0", "a=group:BUNDLE 0",
            $"m=video 9 UDP/TLS/RTP/SAVPF {Payload}", "c=IN IP4 0.0.0.0", "a=mid:0", "a=rtcp-mux",
            "a=recvonly", "a=setup:actpass", $"a=ice-ufrag:{Ufrag}", $"a=ice-pwd:{Password}",
            $"a=fingerprint:sha-256 {Fingerprint}", $"a=rtpmap:{Payload} VP8/90000",
            $"a=rtcp-fb:{Payload} nack pli", $"a=rtcp-fb:{Payload} ccm fir", "");
    }
}

sealed class WebRtcPeer : IPreviewPeer
{
    // Reserve even RTP ports. RTCP is multiplexed on the same socket.
    static readonly ConcurrentQueue<int> Ports = new([52750, 52752, 52754, 52756]);
    readonly PreviewFeed feed;
    readonly RTCPeerConnection pc;
    readonly int port;
    readonly Timer handshake;
    int closed;
    public bool Connected => closed == 0 && pc.connectionState == RTCPeerConnectionState.connected;

    static IPAddress? BindAddress(HttpContext context)
    {
        var local = context.Connection.LocalIpAddress;
        if (local == null || !IPAddress.IsLoopback(local) ||
            !context.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)) return local;

        // Tailscale Serve terminates HTTPS, forwarding only the signaling to loopback.
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.Name == "Tailscale" && n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).FirstOrDefault(IPNetwork.Parse("100.64.0.0/10").Contains);
    }

    WebRtcPeer(PreviewFeed feed, IPAddress address, int port)
    {
        this.feed = feed;
        this.port = port;
        pc = new RTCPeerConnection(new RTCConfiguration
        {
            X_BindAddress = address,
            X_UseRtpFeedbackProfile = true
        }, port);
        handshake = new Timer(_ => { if (!Connected) Dispose(); }, null, 10000, Timeout.Infinite);
        pc.onconnectionstatechange += state =>
        {
            if (state == RTCPeerConnectionState.connected) feed.RequestKeyFrame();
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed
                or RTCPeerConnectionState.disconnected) Dispose();
        };
        pc.OnReceiveReport += (_, _, packet) =>
        {
            if (packet.Feedback?.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
                feed.RequestKeyFrame();
        };
    }

    public static async Task<(WebRtcPeer Peer, string Answer)?> Open(PreviewFeed feed, PreviewOffer offer, HttpContext context)
    {
        if (offer.Sdp() is not { } sdp || BindAddress(context) is not { } address ||
            !Ports.TryDequeue(out var port)) return null;
        WebRtcPeer? peer = null;
        bool accepted = false;
        try
        {
            peer = new(feed, address, port);
            var pc = peer.pc;
            pc.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, offer.Payload),
                MediaStreamStatusEnum.SendOnly));
            if (pc.setRemoteDescription(new() { type = RTCSdpType.offer, sdp = sdp }) != SetDescriptionResultEnum.OK)
                return null;
            var answer = pc.createAnswer(null);
            await pc.setLocalDescription(answer);
            accepted = feed.Join(peer);
            return accepted ? (peer, answer.sdp) : null;
        }
        finally
        {
            if (peer == null) Ports.Enqueue(port);
            else if (!accepted) peer.Dispose();
        }
    }

    public void Send(uint duration, byte[] frame)
    {
        if (Connected) pc.SendVideo(duration, frame);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        handshake.Dispose();
        feed.Leave(this);
        try { pc.Close("Preview ended"); pc.Dispose(); }
        finally { Ports.Enqueue(port); }
    }
}
