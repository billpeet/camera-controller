using CameraController.Server;
using Microsoft.AspNetCore.SignalR;

sealed class PilotHub(SimulatedDriver driver, Relay relay, HttpClient http) : Hub
{
    static readonly SemaphoreSlim Slots = new(3);
    public override async Task OnConnectedAsync()
    {
        var expires = (DateTime)Context.GetHttpContext()!.Items["expires"]!;
        var remaining = expires - DateTime.UtcNow;
        if (remaining < TimeSpan.FromSeconds(1) || !Slots.Wait(0)) { Context.Abort(); return; }
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Context.ConnectionAborted);
        Context.Items["lifetime"] = lifetime;
        var connection = Context;
        lifetime.Token.Register(connection.Abort);
        lifetime.CancelAfter(remaining < TimeSpan.FromMinutes(5) ? remaining : TimeSpan.FromMinutes(5));
        Context.Items["zoom"] = new ZoomSimulator();
        await base.OnConnectedAsync();
    }

    public async Task<object> Begin()
    {
        if (!Context.Items.TryAdd("begun", true)) throw new HubException("Already started.");
        var browser = await relay.Credentials(http, Context.ConnectionAborted);
        string[] urls = relay.IsLocal ? [browser.Url + "?transport=udp"] :
            ["turn:turn.cloudflare.com:3478?transport=udp", "turns:turn.cloudflare.com:443?transport=tcp"];
        return new { urls, browser.Username, browser.Credential };
    }

    public async Task<string> Watch(PreviewOffer offer, string address, int port)
    {
        if (!Context.Items.ContainsKey("begun") || !Context.Items.TryAdd("watching", true) ||
            offer?.Sdp() is not { } sdp || !relay.Allowed(address, port))
            throw new HubException("Invalid relay offer.");
        // Retry only the relay allocation, before a peer is published.
        for (int attempt = 0; ; attempt++)
        {
            var credentials = await relay.Credentials(http, Context.ConnectionAborted);
            var peer = new RelayPeer(driver.Preview!, credentials, relay.IsLocal);
            Context.Items["peer"] = peer;
            try { return await peer.Start(offer.Payload, sdp, address, port, Context.ConnectionAborted); }
            catch (TimeoutException) when (attempt == 0) { peer.Dispose(); }
        }
    }

    public ZoomStatus DemoZoom(ZoomCommand command)
    {
        if (command.Action != "status" && (!command.Valid() || command.Action is not ("startInstant" or "confirmStart" or "mute" or "unmute")))
            throw new HubException("Unsupported simulation command.");
        return ((ZoomSimulator)Context.Items["zoom"]!).Execute(command);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.TryGetValue("peer", out var peer)) ((RelayPeer)peer!).Dispose();
        if (Context.Items.TryGetValue("lifetime", out var value) && value is CancellationTokenSource lifetime)
        {
            lifetime.Dispose();
            Slots.Release();
        }
        return base.OnDisconnectedAsync(exception);
    }
}
