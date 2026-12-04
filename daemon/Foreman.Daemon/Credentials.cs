using System.Text.Json;

namespace Foreman.Daemon;

/// <summary>What pairing gave this daemon: its token, for one Foreman.</summary>
public sealed record StoredCredentials(string ApiUrl, Guid WorkerId, string Token);

/// <summary>
/// The daemon's token, on this machine only: ".foreman/credentials.json" in the
/// work directory, readable by the daemon's own user alone where the system
/// allows it. Deleting the file (or the worker, in the UI) means pairing again.
/// </summary>
public sealed class CredentialStore(DaemonOptions options)
{
    private string FilePath => Path.Combine(options.StateDirectory, "credentials.json");

    public StoredCredentials? Load()
    {
        if (!File.Exists(FilePath)) return null;
        var stored = JsonSerializer.Deserialize<StoredCredentials>(File.ReadAllText(FilePath), ForemanClient.Json);
        // A token is only for the Foreman it came from.
        return stored is not null && SameApi(stored.ApiUrl, options.ApiUrl) ? stored : null;
    }

    public void Save(StoredCredentials credentials)
    {
        Directory.CreateDirectory(options.StateDirectory);
        var json = JsonSerializer.Serialize(credentials, ForemanClient.Json);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(FilePath, json);
        }
        else
        {
            // Owner read/write only, from the start.
            using var stream = new FileStream(FilePath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            using var writer = new StreamWriter(stream);
            writer.Write(json);
        }
    }

    public void Delete()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }

    private static bool SameApi(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
