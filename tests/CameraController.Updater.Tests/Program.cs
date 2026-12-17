using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CameraController.Updater;

static void Assert(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
}
static async Task Reject<T>(Func<Task> run) where T : Exception
{
    try { await run(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}

using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var http = new TestServer();
using var client = new HttpClient(http);
var feed = new ReleaseFeed(client, key.ExportSubjectPublicKeyInfo());
var dir = Directory.CreateTempSubdirectory();
string root = dir.FullName;
string work = Directory.CreateDirectory(Path.Combine(root, "updates")).FullName;
string state = Path.Combine(work, "status.json");
string backup = Path.Combine(work, "backups");
var host = new TestController(root);

Task Run() => new Installation(root, host, feed, File.ReadAllText).Run();
UpdateState State() => JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(state), JsonSerializerOptions.Web)!;
bool Installed(string version) => Installation.Files.All(f => File.ReadAllText(Path.Combine(root, f)) == version);
void Release(string version, string? contents = null, bool duplicate = false)
{
    using var data = new MemoryStream();
    using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
    {
        foreach (var file in Installation.Files.Append("../outside").Append("CameraController.Updater.exe"))
        {
            using var writer = new StreamWriter(zip.CreateEntry(file).Open());
            writer.Write(contents ?? version);
        }
        if (duplicate) zip.CreateEntry(Installation.Files[0]);
    }
    http.Zip = data.ToArray();
    var release = new Manifest(1, "CameraController", "stable", "win-x64", version, new string('a', 40),
        "CameraController-win-x64.zip", http.Zip.Length, Convert.ToHexStringLower(SHA256.HashData(http.Zip)));
    http.Metadata = JsonSerializer.SerializeToUtf8Bytes(release, JsonSerializerOptions.Web);
    http.Signature = key.SignData(http.Metadata, HashAlgorithmName.SHA256);
    http.Path = $"/billpeet/camera-controller/releases/download/v{version}/{release.File}";
}

try
{
    foreach (string file in Installation.Files) File.WriteAllText(Path.Combine(root, file), "1.0.0");
    var protectedFiles = new[] { "private/token.txt", "data/presets.json", "server.cer", "updates/CameraController.Updater.exe" };
    foreach (string file in protectedFiles)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, file))!);
        File.WriteAllText(Path.Combine(root, file), "unchanged");
    }
    foreach (string version in new[] { "1.0.0", "0.9.0" })
    {
        Release(version);
        await Run();
        Assert(State().Status == "Current" && http.Downloads == 0, "no reinstall or downgrade");
    }
    foreach (string version in new[] { "1.0", "01.2.3", "1.0.0.0", "1.2.3-rc", "1.0.65535" })
    {
        Release(version);
        await Reject<InvalidDataException>(Run);
    }
    Release("1.0.1");
    await Reject<InvalidDataException>(() => new ReleaseFeed(client, ReleaseFeed.PinnedKey()).Latest());
    http.Signature[0] ^= 1;
    await Reject<InvalidDataException>(Run);
    Assert(host.Stops == 0 && http.Downloads == 0, "invalid versions and signature rejected before download");
    Release("1.0.1");
    host.Idle = false;
    await Run();
    host.Idle = true;
    host.PairingOpen = true;
    await Run();
    Assert(State().Status == "WaitingForIdle" && http.Downloads == 0, "busy camera and desktop pairing defer downloads");
    host.PairingOpen = false;
    host.CanReserve = false;
    await Run();
    Assert(http.Downloads == 1 && State().Status == "WaitingForIdle" && host.Stops == 0, "activity during download");
    host.CanReserve = true;
    http.Zip[0] ^= 1;
    await Reject<InvalidDataException>(Run);
    Release("1.0.1", "2.0.0");
    await Reject<InvalidDataException>(Run);
    Release("1.0.1", duplicate: true);
    await Reject<InvalidOperationException>(Run);
    Assert(host.Stops == 0 && Installed("1.0.0"), "corrupt ZIP, version mismatch and duplicate files fail before service stop");
    Release("1.0.1");
    using (File.Open(Path.Combine(work, "update.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        await Reject<IOException>(Run);
    await Run();
    Assert(Installed("1.0.1") && State().Status == "Installed" && !File.Exists(Path.Combine(work,"outside")),
        "exclusive update, restricted extraction and successful install");
    host.Fail.Add("1.0.2");
    Release("1.0.2");
    await Reject<InvalidOperationException>(Run);
    Assert(State().Status == "RolledBack" && Installed("1.0.1") && host.Running, "failed startup restores previous version");
    int downloads = http.Downloads;
    await Run();
    Assert(State().Status == "Quarantined" && http.Downloads == downloads, "failed release cannot loop");
    Release("1.0.3");
    host.Fail.UnionWith(["1.0.3", "1.0.1"]);
    await Reject<InvalidOperationException>(Run);
    Assert(State().Status == "RecoveryRequired" && State().Pending != null, "failed rollback retains journal");
    host.Fail.Clear();
    File.WriteAllText(Path.Combine(root, Installation.Files[0]), "1.0.3");
    http.Offline = true;
    await Run();
    Assert(Installed("1.0.1") && State().Pending == null && host.Running, "interrupted update recovered offline");
    http.Offline = false;
    foreach (var version in new[] { "1.0.4", "1.0.5", "1.0.6" })
    {
        Release(version);
        await Run();
    }
    Assert(Directory.GetDirectories(backup).Select(Path.GetFileName).Order().SequenceEqual(["1.0.4", "1.0.5"]),
        "keep the two previous versions");
    Assert(protectedFiles.All(file => File.ReadAllText(Path.Combine(root, file)) == "unchanged"),
        "preserve private data, certificate and updater");
}
finally { dir.Delete(true); }

sealed class TestController(string root) : IController
{
    public bool PairingOpen { get; set; }
    public bool Idle = true, CanReserve = true, Running = true;
    public int Stops;
    public HashSet<string> Fail = [];
    public Task<bool> Ready(string version) => Task.FromResult(Idle);
    public Task<bool> Reserve() => Task.FromResult(CanReserve);
    public void Stop() { Running = false; Stops++; }
    public Task StartAndCheck(string version)
    {
        if (Installation.Files.Any(f => File.ReadAllText(Path.Combine(root, f)) != version))
            throw new Exception("Mixed versions");
        if (Fail.Contains(version)) throw new InvalidOperationException("Simulated failure");
        Running = true;
        return Task.CompletedTask;
    }
}

sealed class TestServer : HttpMessageHandler
{
    public byte[] Zip = [], Metadata = [], Signature = [];
    public string Path = "";
    public bool Offline;
    public int Downloads;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (Offline || request.RequestUri?.Host != "github.com" || request.Headers.Authorization != null)
            throw new Exception("Unexpected request");
        string path = request.RequestUri.AbsolutePath;
        if (path == Path) Downloads++;
        var content = path switch
        {
            "/billpeet/camera-controller/releases/latest/download/manifest.json" => Metadata,
            "/billpeet/camera-controller/releases/latest/download/manifest.sig" => Signature,
            _ when path == Path => Zip,
            _ => throw new Exception("Unexpected release path")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
    }
}
