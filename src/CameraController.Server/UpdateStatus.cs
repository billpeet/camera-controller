using System.Text.Json;

namespace CameraController.Server;

// Only project fields intended for paired devices. The updater journal also
// contains exception messages, local paths and recovery details.
sealed record UpdateStatus(string Installed, string Status, bool? Automatic,
    string? Latest = null, DateTimeOffset? CheckedUtc = null, string? Quarantined = null)
{
    sealed record Journal(string Status, string? Latest, DateTimeOffset? CheckedUtc, string? Quarantined);

    static string? ReleaseVersion(string? value) =>
        Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision == -1 &&
        version.ToString() == value ? value : null;

    static string? ReadFile(string path)
    {
        try
        {
            // The updater atomically replaces its journal, including while
            // the service is starting up and responding to requests.
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 16384) throw new InvalidDataException();
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static UpdateStatus Read(string? directory, string installed, DateTimeOffset now)
    {
        if (directory == null) return new(installed, "Simulation", false);
        bool? automatic = null;
        try
        {
            // Older setups leave status.json in place even after unregistering
            // the task. Don't infer the schedule from a historical check.
            automatic = ReadFile(Path.Combine(directory, "schedule.txt"))?.Trim() switch
            {
                "enabled" => true,
                "disabled" => false,
                _ => null
            };
            var json = ReadFile(Path.Combine(directory, "status.json"));
            if (json == null)
            {
                if (automatic == true) return new(installed, "Pending", true);
                if (automatic == null && File.Exists(Path.Combine(directory, "CameraController.Updater.exe")))
                    return new(installed, "Unknown", null);
                return new(installed, "Disabled", false);
            }
            var journal = JsonSerializer.Deserialize<Journal>(json, JsonSerializerOptions.Web)
                ?? throw new JsonException();
            var status = journal.Status switch
            {
                _ when automatic == false => "Disabled",
                "RecoveryRequired" or "RecoveryWaitingForPairing" or "Failed" or "RolledBack" or
                "Quarantined" => journal.Status,
                "Current" or "Installed" or "Downloading" or "Installing" or "WaitingForIdle" =>
                    journal.CheckedUtc is not { } check || now - check > TimeSpan.FromMinutes(45)
                        ? "Stale" : journal.Status,
                _ => "Unknown"
            };
            return new(installed, status, automatic, ReleaseVersion(journal.Latest),
                journal.CheckedUtc, ReleaseVersion(journal.Quarantined));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new(installed, "Unknown", automatic);
        }
    }
}
