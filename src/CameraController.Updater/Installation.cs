using System.Diagnostics;
using System.Text.Json;

namespace CameraController.Updater;

interface IController
{
    bool PairingOpen { get; }
    Task<bool> Ready(string version);
    Task<bool> Reserve();
    void Stop();
    Task StartAndCheck(string version);
}

record Pending(string Previous, string Target);
record UpdateState(string Status = "New", string? Installed = null, string? Latest = null,
    DateTimeOffset? CheckedUtc = null, string? Quarantined = null, Pending? Pending = null, string? Error = null);

sealed class Installation(string root, IController controller, ReleaseFeed feed, Func<string, string> readVersion)
{
    public static readonly string[] Files = ["CameraController.Server.exe", "CameraController.Pair.exe", "Camera.ps1"];
    readonly string work = Path.Combine(root, "updates");
    string StateFile => Path.Combine(work, "status.json");
    string Backups => Path.Combine(work, "backups");
    UpdateState state = new();

    public static string ProductVersion(string path) =>
        FileVersionInfo.GetVersionInfo(path).ProductVersion?.Split('+')[0] ?? throw new InvalidDataException("Missing version.");

    public static string CheckVersions(string directory, Func<string, string> version)
    {
        string server = version(Path.Combine(directory, Files[0]));
        Manifest.Stable(server);
        if (version(Path.Combine(directory, Files[1])) != server)
            throw new InvalidDataException("Server and pairing versions differ.");
        return server;
    }

    void Save(UpdateState next)
    {
        string temp = StateFile + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, next, JsonSerializerOptions.Web);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, StateFile, overwrite: true);
        state = next;
        Console.WriteLine(next.Status);
    }

    // Write a complete temporary file on the destination volume, inheriting
    // its directory's permissions. Never expose partially copied binaries.
    static void Copy(string source, string destination)
    {
        foreach (string name in Files)
        {
            string path = Path.Combine(destination, name);
            string temp = path + ".new";
            using (var input = File.OpenRead(Path.Combine(source, name)))
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
    }

    void Prune()
    {
        if (!Directory.Exists(Backups)) return;
        foreach (var dir in new DirectoryInfo(Backups).GetDirectories()
            .OrderByDescending(d => Manifest.Stable(d.Name)).Skip(2))
        {
            foreach (string name in Files)
            {
                File.Delete(Path.Combine(dir.FullName, name));
                File.Delete(Path.Combine(dir.FullName, name + ".new"));
            }
            dir.Delete();
        }
    }

    async Task RollBack(Pending pending, string reason)
    {
        string backup = Path.Combine(Backups, Manifest.Stable(pending.Previous).ToString());
        if (CheckVersions(backup, readVersion) != pending.Previous || !File.Exists(Path.Combine(backup, Files[2])))
            throw new InvalidDataException("Missing rollback files.");
        controller.Stop();
        Copy(backup, root);
        await controller.StartAndCheck(pending.Previous);
        Save(state with { Status = "RolledBack", Installed = pending.Previous, Pending = null,
            Quarantined = pending.Target, Error = reason });
    }

    public async Task Run()
    {
        using var guard = new FileStream(Path.Combine(work, "update.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(StateFile))
            state = JsonSerializer.Deserialize<UpdateState>(File.ReadAllBytes(StateFile), JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Invalid updater state.");

        state = state with { Status = "Checking" };
        try
        {
            // A previous task may have died with the service stopped or only
            // some files replaced. Recovery must never depend on the network.
            if (state.Pending is { } pending)
            {
                if (controller.PairingOpen) { Save(state with { Status = "RecoveryWaitingForPairing" }); return; }
                await RollBack(pending, "Interrupted installation.");
                return;
            }

            string installed = CheckVersions(root, readVersion);
            state = state with { Installed = installed, CheckedUtc = DateTimeOffset.UtcNow, Error = null };
            Prune();
            var release = await feed.Latest();
            Version target = Manifest.Stable(release.Version);
            state = state with { Latest = release.Version };
            if (target <= Manifest.Stable(installed))
            {
                Save(state with { Status = "Current" });
                return;
            }
            if (state.Quarantined != null && target <= Manifest.Stable(state.Quarantined))
            {
                Save(state with { Status = "Quarantined" });
                return;
            }
            if (controller.PairingOpen || !await controller.Ready(installed))
            {
                Save(state with { Status = "WaitingForIdle" });
                return;
            }

            Save(state with { Status = "Downloading" });
            var stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
            string archive = Path.Combine(stage, release.File);
            try
            {
                await feed.Download(release, archive);
                ReleaseFeed.Extract(archive, stage);
                if (CheckVersions(stage, readVersion) != release.Version)
                    throw new InvalidDataException("Package version mismatch.");

                string backup = Directory.CreateDirectory(Path.Combine(Backups, installed)).FullName;
                Copy(root, backup);
                if (controller.PairingOpen || !await controller.Reserve())
                {
                    Save(state with { Status = "WaitingForIdle" });
                    return;
                }

                var transaction = new Pending(installed, release.Version);
                Save(state with { Status = "Installing", Pending = transaction });
                try
                {
                    controller.Stop();
                    Copy(stage, root);
                    await controller.StartAndCheck(release.Version);
                    Save(state with { Status = "Installed", Installed = release.Version, Pending = null });
                }
                catch (Exception problem)
                {
                    await RollBack(transaction, problem.Message);
                    throw;
                }
                Prune();
            }
            finally
            {
                File.Delete(archive);
                foreach (string file in Files) File.Delete(Path.Combine(stage, file));
            }
        }
        catch (Exception problem)
        {
            if (state.Status != "RolledBack")
                Save(state with { Status = state.Pending != null ? "RecoveryRequired" : "Failed", Error = problem.Message });
            throw;
        }
    }
}
