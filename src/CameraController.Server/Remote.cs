using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;

namespace CameraController.Server;

sealed class PresetNames(string? directory)
{
    readonly Lock gate = new();
    readonly Dictionary<string, string[]> names = [];
    string PathFor(string id) => Path.Combine(directory!, $"presets-{id}.json");

    public string[] Read(string id)
    {
        lock (gate)
        {
            if (!names.TryGetValue(id, out var values))
            {
                values = directory != null && File.Exists(PathFor(id))
                    ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(PathFor(id)))!
                    : Enumerable.Repeat("", 8).ToArray();
                names[id] = values;
            }
            return [.. values];
        }
    }

    public string[] Rename(string id, int slot, string label)
    {
        lock (gate)
        {
            var values = Read(id);
            values[slot - 1] = label;
            if (directory != null)
            {
                var file = PathFor(id);
                File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(values));
                File.Move(file + ".tmp", file, true);
            }
            names[id] = values;
            return [.. values];
        }
    }
}

static class Remote
{
    public record SignIn(string Ticket, bool Remember);
    public record Rename(string Id, string Label);
    const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    static readonly Dictionary<string, string> Assets = typeof(Remote).Assembly.GetManifestResourceNames()
        .Select(name => (Name: name, Path: name.Replace('\\', '/')))
        .Where(item => item.Path.StartsWith("remote/", StringComparison.Ordinal))
        .ToDictionary(item => item.Path["remote".Length..], item => item.Name);

    public static bool TryServe(HttpContext ctx, [NotNullWhen(true)] out IResult? result)
    {
        result = null;
        if (ctx.Request.Method is not ("GET" or "HEAD")) return false;
        var path = ctx.Request.Path.Value == "/" ? "/index.html" : ctx.Request.Path.Value!;
        if (!Assets.TryGetValue(path, out var name)) return false;
        string? mime = Path.GetExtension(path) switch
        {
            ".html" => "text/html; charset=utf-8", ".js" => "text/javascript",
            ".css" => "text/css", ".woff2" => "font/woff2", ".woff" => "font/woff",
            ".svg" => "image/svg+xml", ".png" => "image/png",
            ".webmanifest" => "application/manifest+json", ".json" => "application/json", _ => null
        };
        if (mime == null) return false;
        if (path.StartsWith("/_app/immutable/")) ctx.Response.Headers.CacheControl = "private,max-age=31536000,immutable";
        result = Results.Stream(typeof(Remote).Assembly.GetManifestResourceStream(name)!, mime);
        return true;
    }

    public static void AddRemote(this IServiceCollection services, X509Certificate2? certificate)
    {
        var data = certificate == null ? null : Path.Combine(AppContext.BaseDirectory, "data");
        var protection = services.AddDataProtection().SetApplicationName("CameraController");
        if (certificate != null)
            protection.PersistKeysToFileSystem(new DirectoryInfo(data!))
                .ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
        else protection.UseEphemeralDataProtectionProvider();

        services.AddAuthentication(Scheme).AddCookie(o =>
        {
            o.Cookie.Name = certificate == null ? "CameraSimulation" : "__Host-CameraRemote";
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = certificate == null ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            o.Cookie.Path = "/";
            o.ExpireTimeSpan = TimeSpan.FromDays(30);
            o.SlidingExpiration = false;
        });
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Pairing>();
        services.AddSingleton(new PresetNames(data));
    }

    public static void MapRemote(this WebApplication app)
    {
        app.MapPost("/api/pair/start", (Pairing p) =>
            p.Start() is { } request ? Results.Ok(request) : Results.StatusCode(429));
        app.MapPost("/api/pair/poll", async (SignIn body, HttpContext context, Pairing p) =>
        {
            var status = p.Poll(body.Ticket);
            switch (status)
            {
                case Pairing.Status.Waiting: return Results.StatusCode(202);
                case Pairing.Status.Expired: return Results.StatusCode(410);
            }
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "Operator")], Scheme);
            if (status == Pairing.Status.Owner) identity.AddClaim(new(ClaimTypes.Role, "Owner"));
            await context.SignInAsync(Scheme, new ClaimsPrincipal(identity), new AuthenticationProperties
            {
                IsPersistent = body.Remember,
                ExpiresUtc = DateTimeOffset.UtcNow.AddHours(body.Remember ? 720 : 12)
            });
            return Results.NoContent();
        });
        app.MapPost("/api/unpair", async (HttpContext context) =>
        {
            await context.SignOutAsync(Scheme);
            return Results.NoContent();
        });
        app.MapGet("/api/presets", (CameraWorker w, PresetNames names) =>
            w.State.Id is string id ? Results.Ok(names.Read(id)) : Results.StatusCode(503));
        app.MapPut("/api/presets/{slot:int}", async (int slot, Rename input, PresetNames names,
            CameraWorker worker, IHubContext<CameraHub> hub) =>
        {
            if (slot is < 1 or > 8 || input.Label == null || input.Label.Length > 32 || input.Label.Any(char.IsControl))
                return Results.BadRequest();
            if (worker.State.Id is not string id || input.Id != id) return Results.Conflict();
            var labels = names.Rename(id, slot, input.Label.Trim());
            await hub.Clients.All.SendAsync("PresetNames", id, labels);
            return Results.Ok(labels);
        });
    }
}
