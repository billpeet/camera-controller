using System.Net;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CameraController.Server;

sealed record GuestOptions(string Host, string Team, string Aud, string? TurnId, string? TurnSecret,
    int Port = 52748, string? BrokerSid = null)
{
    public Task<JsonDocument> Request(int ttl, CancellationToken ct) =>
        LocalPipe.Exchange<JsonDocument>("CameraController.GuestCloud", new SecurityIdentifier(BrokerSid!),
            new { ttl }, TimeSpan.FromSeconds(12), ct, connectMs: 5000);

    public static GuestOptions? Load(bool simulation)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "private", "guests.json");
        if (simulation)
        {
            if (Environment.GetEnvironmentVariable("GUEST_TEST_PORT") is not { } value) return null;
            int port = int.Parse(value);
            return new($"127.0.0.1:{port}", "local-test", "guest-test",
                Environment.GetEnvironmentVariable("GUEST_TURN_ID") ?? "",
                Environment.GetEnvironmentVariable("GUEST_TURN_SECRET") ?? "", port);
        }
        if (!File.Exists(file)) return null;
        var config = JsonSerializer.Deserialize<GuestOptions>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
        if (Uri.CheckHostName(config.Host) != UriHostNameType.Dns ||
            !Regex.IsMatch(config.Team, @"\A[a-z0-9-]+\z") || !Regex.IsMatch(config.Aud, @"\A[a-f0-9]{64}\z") ||
            (config.BrokerSid == null && (string.IsNullOrWhiteSpace(config.TurnId) || string.IsNullOrWhiteSpace(config.TurnSecret))) ||
            config.Port is < 1024 or > 65535) throw new InvalidDataException("Invalid guest configuration.");
        return config;
    }
}

sealed record Admission(Guid Id, DateTimeOffset Until);
sealed class GuestEndpoint;

sealed class GuestAccess(GuestOptions config, bool simulation, GuestBook book, HttpClient http)
{
    readonly SemaphoreSlim refresh = new(1);
    readonly string issuer = $"https://{config.Team}.cloudflareaccess.com";
    readonly string origin = (simulation ? "http://" : "https://") + config.Host;
    (IList<SecurityKey> Keys, DateTimeOffset Until) cache;

    async Task<IList<SecurityKey>> Keys(CancellationToken ct)
    {
        await refresh.WaitAsync(ct);
        try
        {
            if (cache.Until <= DateTimeOffset.UtcNow)
            {
                using var response = !simulation && config.BrokerSid != null ? await config.Request(0, ct) : null;
                var json = simulation ? Environment.GetEnvironmentVariable("GUEST_TEST_JWKS")! :
                    response?.RootElement.GetRawText() ?? await http.GetStringAsync(issuer + "/cdn-cgi/access/certs", ct);
                var keys = new JsonWebKeySet(json).GetSigningKeys();
                if (keys.Count == 0) throw new InvalidDataException();
                cache = (keys, DateTimeOffset.UtcNow.AddMinutes(5));
            }
            return cache.Keys;
        }
        finally { refresh.Release(); }
    }

    public async Task Invoke(HttpContext ctx, RequestDelegate next)
    {
        var request = ctx.Request;
        bool hub = ctx.GetEndpoint()?.Metadata.GetMetadata<GuestEndpoint>() != null;
        if (ctx.Connection.LocalPort != config.Port)
        {
            if (hub || string.Equals(request.Host.Value, config.Host, StringComparison.OrdinalIgnoreCase))
            { ctx.Response.StatusCode = 404; return; }
            await next(ctx);
            return;
        }
        var response = ctx.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; object-src 'none'; base-uri 'none'";
        if (!IPAddress.Loopback.Equals(ctx.Connection.RemoteIpAddress) || request.Host.Value != config.Host ||
            request.Method != "GET" || ((hub || request.Headers.ContainsKey("Origin")) &&
            request.Headers.Origin.ToString() != origin))
        { response.StatusCode = 403; return; }

        var header = request.Headers["Cf-Access-Jwt-Assertion"];
        if (header.Count != 1 || string.IsNullOrWhiteSpace(header[0])) { response.StatusCode = 401; return; }
        IList<SecurityKey> keys;
        try { keys = await Keys(ctx.RequestAborted); }
        catch { response.StatusCode = 503; return; }
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(header[0], new TokenValidationParameters
        {
            ValidIssuer = issuer, ValidAudience = config.Aud, ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IssuerSigningKeys = keys, ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero,
            IgnoreTrailingSlashWhenValidatingAudience = false
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || string.IsNullOrWhiteSpace(jwt.Subject) ||
            result.ClaimsIdentity.FindFirst("email")?.Value is not { } email ||
            book.Admit(email, jwt.ValidTo) is not { } admission)
        {
            response.StatusCode = 403;
            await response.WriteAsync("No current invitation for this account. Check your email address and invitation time with the room owner.");
            return;
        }
        if (hub && ctx.WebSockets.IsWebSocketRequest && request.Path == "/hubs/guest")
        {
            ctx.Items[typeof(Admission)] = admission;
            await next(ctx);
        }
        else if (request.Path == "/health") await response.WriteAsJsonAsync(new { guest = true, simulation });
        else if (Remote.TryServe(ctx, out var asset)) await asset.ExecuteAsync(ctx);
        else response.StatusCode = 404;
    }

    public static void Map(WebApplication app, GuestBook book)
    {
        app.MapHub<GuestHub>("/hubs/guest", o => o.Transports = HttpTransportType.WebSockets)
            .WithMetadata(new GuestEndpoint());
        var admin = app.MapGroup("/api/guests");
        admin.AddEndpointFilter(async (context, next) => context.HttpContext.User.IsInRole("Owner")
            ? await next(context) : Results.StatusCode(403));
        admin.MapGet("", () => book.Report());
        admin.MapPost("", (Invitation invite) => book.Add(invite));
        admin.MapDelete("/{id:guid}", (Guid id) => book.Revoke(id));
        admin.MapPost("/stop", () => book.Revoke(null));
        admin.MapPost("/lock/{locked:bool}", (bool locked) => book.LockControls(locked));
    }
}
