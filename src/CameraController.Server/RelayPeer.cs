using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace CameraController.Server;

record Ice(string Url, string Username, string Credential);

sealed class Relay(Ice? fixture, string? key, string? secret, GuestOptions? broker = null)
{
    public bool IsLocal => fixture != null;
    public static Relay Local(int port, string password) => new(new($"turn:127.0.0.1:{port}", "pilot", password), null, null);
    public static Relay Cloudflare(string key, string secret) => new(null, key, secret);

    public async Task<Ice> Credentials(HttpClient http, CancellationToken token, int ttl = 360)
    {
        if (fixture != null) return fixture;
        using var settings = broker == null ? await Direct(http, token, ttl) : await broker.Request(ttl, token);
        var server = settings.RootElement.GetProperty("iceServers").EnumerateArray().First(s => s.TryGetProperty("credential", out _));
        var listener = (await Dns.GetHostAddressesAsync("turn.cloudflare.com", AddressFamily.InterNetwork, token)).First();
        return new($"turn:{listener}:3478", server.GetProperty("username").GetString()!,
            server.GetProperty("credential").GetString()!);
    }

    async Task<JsonDocument> Direct(HttpClient http, CancellationToken token, int ttl)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://rtc.live.cloudflare.com/v1/turn/keys/{Uri.EscapeDataString(key!)}/credentials/generate-ice-servers");
        request.Headers.Authorization = new("Bearer", secret);
        request.Content = JsonContent.Create(new { ttl });
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonDocument>(token))!;
    }

    // The anycast TURN listener is different from its allocation pool.
    // Only accept the observed Australian allocation pool, never arbitrary
    // destinations from a remote SDP. Unrecognised regions fail closed.
    static readonly IPNetwork AustralianPool = IPNetwork.Parse("104.30.144.0/20");
    public bool Allowed(string address, int port)
    {
        if (port is < 1024 or > 65535 || !IPAddress.TryParse(address, out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != address) return false;
        return IsLocal ? ip.Equals(IPAddress.Loopback) : AustralianPool.Contains(ip);
    }
}

sealed class RelayPeer : IPreviewPeer
{
    readonly RTCPeerConnection pc;
    readonly PreviewFeed feed;
    readonly TaskCompletionSource<RTCIceCandidate> candidate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int closed;
    public bool Connected => closed == 0 && pc.connectionState == RTCPeerConnectionState.connected;

    public RelayPeer(PreviewFeed feed, Ice ice, bool local)
    {
        this.feed = feed;
        pc = new(new RTCConfiguration
        {
            X_BindAddress = local ? IPAddress.Loopback : IPAddress.Any,
            X_UseRtpFeedbackProfile = true,
            iceTransportPolicy = RTCIceTransportPolicy.relay,
            iceServers = [new RTCIceServer { urls = ice.Url, username = ice.Username, credential = ice.Credential }]
        });
        pc.onicecandidate += c => { if (c?.type == RTCIceCandidateType.relay) candidate.TrySetResult(c); };
        pc.onconnectionstatechange += status =>
        {
            if (status == RTCPeerConnectionState.connected) feed.RequestKeyFrame();
            if (status is RTCPeerConnectionState.disconnected or RTCPeerConnectionState.failed or RTCPeerConnectionState.closed)
                Dispose();
        };
    }

    public async Task<string> Start(int payload, string sdp, string address, int port, CancellationToken token)
    {
        pc.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, payload), MediaStreamStatusEnum.SendOnly));
        sdp += $"a=candidate:1 1 udp 1677734911 {address} {port} typ relay\r\n";
        if (pc.setRemoteDescription(new() { type = RTCSdpType.offer, sdp = sdp }) != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException("Invalid SDP.");
        var answer = pc.createAnswer(null);
        await pc.setLocalDescription(answer);
        var c = await candidate.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        token.ThrowIfCancellationRequested();
        if (!feed.Join(this)) throw new InvalidOperationException("Preview unavailable.");
        if (closed != 0) { feed.Leave(this); throw new OperationCanceledException(); }
        var lines = answer.sdp.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith("a=candidate:") && l != "a=end-of-candidates");
        return string.Join("\r\n", lines) + $"\r\na=candidate:1 1 udp 1677734911 {c.address} {c.port} typ relay\r\na=end-of-candidates\r\n";
    }

    public void Send(uint duration, byte[] frame)
    {
        if (Connected) pc.SendVideo(duration, frame);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        feed.Leave(this);
        pc.Close("Session ended");
        pc.Dispose();
    }
}
