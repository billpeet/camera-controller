using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace CameraController.Server;

record Settings(int Port, string? Device, string? Network)
{
    static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "private");
    static string FilePath(string file) => Path.Combine(Folder, file);

    public static void Initialize(string[] args)
    {
        // The installer creates this directory with an explicit ACL before provisioning.
        if (args.Length != 5 || !Directory.Exists(Folder) || File.Exists(FilePath("settings.json")))
            throw new InvalidOperationException("Run the installer from a new service folder.");
        var settings = new Settings(int.Parse(args[1]), args[2] == "auto" ? null : args[2], args[3] == "local" ? null : args[3]);
        settings.Validate();
        using var key = RSA.Create(3072);
        var request = new CertificateRequest($"CN={Environment.MachineName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Environment.MachineName);
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        if (settings.Network != null) san.AddIpAddress(IPAddress.Parse(args[4]));
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        File.WriteAllBytes(FilePath("server.pfx"), cert.Export(X509ContentType.Pfx));
        File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "server.cer"), cert.Export(X509ContentType.Cert));
        File.WriteAllText(FilePath("token.txt"), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        File.WriteAllText(FilePath("settings.json"), JsonSerializer.Serialize(settings));
    }

    public void Validate()
    {
        if (Port is < 1024 or > 65535 || (Device != null && (Device.Length != 12 || !Device.All(Uri.IsHexDigit))))
            throw new ArgumentException("Invalid port or device ID.");
        if (Network != null && (!IPNetwork.TryParse(Network, out var net) ||
            net.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || net.PrefixLength == 0))
            throw new ArgumentException("Invalid IPv4 network.");
    }

    public static Settings Load() => JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath("settings.json")))!;
    public static string Token() => File.ReadAllText(FilePath("token.txt")).Trim();
    public static X509Certificate2 Certificate() =>
        X509CertificateLoader.LoadPkcs12FromFile(FilePath("server.pfx"), null);

    public void Protect(WebApplication app, string token)
    {
        if (token.Length < 32) throw new ArgumentException("An access token of at least 32 characters is required.");
        var expected = Encoding.UTF8.GetBytes(token);
        IPNetwork? subnet = Network == null ? null : IPNetwork.Parse(Network);
        app.Use(async (ctx, next) =>
        {
            if (ctx.Items.ContainsKey(typeof(Admission))) { await next(); return; }
            var request = ctx.Request;
            var remote = ctx.Connection.RemoteIpAddress;
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            ctx.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (remote == null || (!IPAddress.IsLoopback(remote) && subnet?.Contains(remote) != true) ||
                (request.Headers.Origin.Count > 0 && !string.Equals(request.Headers.Origin,
                    $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase)))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            if (Remote.TryServe(ctx, out var asset))
            {
                await asset.ExecuteAsync(ctx);
                return;
            }
            bool browser = ctx.User.Identity?.IsAuthenticated == true &&
                (request.Method == "GET" || request.Headers.Origin.Count == 1);
            bool pairing = request.Method == "POST" && request.Headers.Origin.Count == 1 &&
                (request.Path == "/api/pair/start" || request.Path == "/api/pair/poll");
            // Also require the local administrator token for the updater.
            // Serve proxies browser sessions through loopback.
            bool maintenance = request.Path.StartsWithSegments("/internal");
            if (maintenance && !IPAddress.IsLoopback(remote))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            if (!maintenance && (browser || pairing))
            {
                await next();
                return;
            }
            var auth = request.Headers.Authorization.ToString();
            var supplied = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : "";
            // Browser WebSocket clients cannot set Authorization on the upgrade.
            if (request.Path == "/hubs/camera" && ctx.WebSockets.IsWebSocketRequest && supplied.Length == 0)
                supplied = request.Query["access_token"].ToString();
            if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(supplied)))
            {
                ctx.Response.Headers.WWWAuthenticate = "Bearer";
                ctx.Response.StatusCode = 401;
                return;
            }
            await next();
        });
    }
}
