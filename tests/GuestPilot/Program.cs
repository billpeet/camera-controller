using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using CameraController.Server;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

static string Need(string key) => Environment.GetEnvironmentVariable("PILOT_" + key) is { Length: > 0 } value
    ? value : throw new InvalidOperationException($"Set PILOT_{key}.");
bool local = args is ["--test"] or ["--test-turn"];
if (!local && args is not ["--cloudflare"]) throw new ArgumentException("Expected --test or --cloudflare.");
int port = local ? 52749 : 52748;
var host = local ? $"127.0.0.1:{port}" : Need("HOST");
var team = local ? "local-test" : Need("TEAM");
if (!Regex.IsMatch(team, @"\A[a-z0-9-]+\z") || (!local && Uri.CheckHostName(host) != UriHostNameType.Dns))
    throw new ArgumentException("Invalid team slug or public host.");
var origin = (local ? "http://" : "https://") + host;
var issuer = $"https://{team}.cloudflareaccess.com";
var audience = local ? "guest-test" : Need("AUD");
var email = local ? "operator@example.test" : Need("EMAIL");
var relay = args is ["--test"] ? Relay.Local(int.Parse(Need("LOCAL_PORT")), Need("LOCAL_PASSWORD"))
                  : Relay.Cloudflare(Need("TURN_ID"), Need("TURN_SECRET"));
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(6) };
var keys = local ? new JsonWebKeySet(Need("LOCAL_JWKS")) : null;
var refresh = DateTime.MinValue;
var builder = WebApplication.CreateBuilder();
builder.Configuration.Sources.Clear();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; k.Listen(IPAddress.Loopback, port); });
builder.Services.AddSingleton(relay);
builder.Services.AddSingleton(http);
builder.Services.AddSingleton<SimulatedDriver>();
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 4096);
var app = builder.Build();
var driver = app.Services.GetRequiredService<SimulatedDriver>();
driver.Activate();
app.Lifetime.ApplicationStopping.Register(driver.Release);
app.UseWebSockets();
app.Use(async (ctx, next) =>
{
    var request = ctx.Request;
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; style-src 'self' 'unsafe-inline'; connect-src 'self' " +
        (local ? "ws://" : "wss://") + host;
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (request.Host.Value != host || ctx.Connection.RemoteIpAddress?.Equals(IPAddress.Loopback) != true ||
        (request.Headers.ContainsKey("Origin") || request.Method != "GET" || ctx.WebSockets.IsWebSocketRequest) &&
        request.Headers.Origin.ToString() != origin)
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    var token = request.Headers["Cf-Access-Jwt-Assertion"];
    if (token.Count != 1 || string.IsNullOrWhiteSpace(token[0])) { ctx.Response.StatusCode = 401; return; }
    if (!local && DateTime.UtcNow >= refresh)
    {
        try
        {
            keys = new JsonWebKeySet(await http.GetStringAsync(issuer + "/cdn-cgi/access/certs", ctx.RequestAborted));
            refresh = DateTime.UtcNow.AddMinutes(5);
        }
        catch { ctx.Response.StatusCode = 503; return; }
    }
    var result = await new JsonWebTokenHandler().ValidateTokenAsync(token[0], new TokenValidationParameters
    {
        ValidIssuer = issuer, ValidAudience = audience, ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        IssuerSigningKeys = keys!.GetSigningKeys(), ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero,
        IgnoreTrailingSlashWhenValidatingAudience = false
    });
    if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt ||
        !string.Equals(result.ClaimsIdentity.FindFirst("email")?.Value, email, StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrEmpty(jwt.Subject))
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    ctx.Items["expires"] = jwt.ValidTo;
    await next();
});
foreach (var (path, resource, mime) in new[] { ("/", "index.html", "text/html"), ("/pilot.js", "pilot.js", "text/javascript"),
    ("/signalr.min.js", "signalr.min.js", "text/javascript") })
    app.MapGet(path, () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!, mime));

app.MapHub<PilotHub>("/pilot", o => o.Transports = HttpTransportType.WebSockets);
Console.WriteLine($"Simulator only. Expected origin {origin}");
await app.RunAsync();
