using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace CameraController.Updater;

record Manifest(int Schema, string Product, string Channel, string Runtime, string Version,
    string Commit, string File, long Size, string Sha256)
{
    public static Version Stable(string value)
    {
        if (!System.Version.TryParse(value, out var v) || v.Build < 0 || v.Revision != -1 ||
            v.Major > 65534 || v.Minor > 65534 || v.Build > 65534 || v.ToString() != value)
            throw new InvalidDataException("Invalid stable release version.");
        return v;
    }

    public static Manifest Verify(byte[] bytes, byte[] signature, byte[] key)
    {
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key, out _);
        if (signature.Length != 64 || !verifier.VerifyData(bytes, signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("Invalid release signature.");
        var m = JsonSerializer.Deserialize<Manifest>(bytes, JsonSerializerOptions.Web);
        if (m is not { Schema: 1, Product: "CameraController", Channel: "stable", Runtime: "win-x64",
                File: "CameraController-win-x64.zip", Size: > 0 and <= 536870912, Sha256.Length: 64, Commit.Length: 40 } ||
            !m.Sha256.All(char.IsAsciiHexDigitLower) || !m.Commit.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Unexpected release metadata.");
        Stable(m.Version);
        return m;
    }
}

sealed class ReleaseFeed(HttpClient client, byte[] publicKey)
{
    const string Base = "https://github.com/billpeet/camera-controller/releases/";

    public static byte[] PinnedKey()
    {
        using var reader = new StreamReader(typeof(ReleaseFeed).Assembly.GetManifestResourceStream("release-key")!);
        return Convert.FromBase64String(reader.ReadToEnd());
    }

    public async Task<Manifest> Latest()
    {
        const string latest = Base + "latest/download/manifest.";
        var bytes = await client.GetByteArrayAsync(latest + "json");
        var signature = await client.GetByteArrayAsync(latest + "sig");
        return Manifest.Verify(bytes, signature, publicKey);
    }

    public async Task Download(Manifest release, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        using var response = await client.GetAsync($"{Base}download/v{release.Version}/{release.File}",
            HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > release.Size) throw new InvalidDataException("Excess release data.");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
        if (output.Length != release.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != release.Sha256)
            throw new InvalidDataException("Release length or SHA-256 mismatch.");
    }

    // Extract only installed application files. Neither installer scripts nor
    // a replacement for this privileged updater are launched by the task.
    public static void Extract(string archive, string stage)
    {
        using var zip = ZipFile.OpenRead(archive);
        foreach (string name in Installation.Files)
        {
            var entry = zip.Entries.SingleOrDefault(e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry == null || entry.FullName != name || entry.Length is <= 0 or > 536870912)
                throw new InvalidDataException($"Invalid package entry {name}.");
            entry.ExtractToFile(Path.Combine(stage, name), overwrite: true);
        }
    }
}
