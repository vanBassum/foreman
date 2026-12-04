using System.Text.Json;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Foreman.Daemon;

/// <summary>
/// What a worker remembers between starts, so a downloaded worker also starts
/// with a double-click: Foreman's address and the work directory, in
/// %APPDATA%\Foreman\worker.json (~/.config/Foreman/worker.json elsewhere).
/// The command line, environment and appsettings.json still win.
/// </summary>
public sealed class WorkerSettings
{
    public string? ApiUrl { get; set; }
    public string? WorkDirectory { get; set; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create),
        "Foreman", "worker.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static WorkerSettings Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<WorkerSettings>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>
    /// Foreman's address as typed: "foreman.example.nl" becomes
    /// "https://foreman.example.nl"; anything that is no http(s) origin is null.
    /// </summary>
    public static string? NormalizeUrl(string? input)
    {
        var value = input?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(value)) return null;
        if (!value.Contains("://")) value = "https://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            && uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
    }

    /// <summary>
    /// Fills in what the configuration lacks from what was remembered, asks
    /// for Foreman's address when nobody gave it and someone is there to
    /// answer, and remembers what was given, but only where nothing was
    /// remembered yet. An address or folder given later counts for that start
    /// only: a test run with another address (a local Foreman, a scratch
    /// folder) leaves the worker as it was set up. To change what is
    /// remembered, delete the file; the worker then asks again.
    /// </summary>
    public static void Apply(ConfigurationManager config, string path)
    {
        var saved = Load(path);
        var changed = false;

        var apiUrl = NormalizeUrl(config["Foreman:ApiUrl"]);
        var savedApiUrl = NormalizeUrl(saved.ApiUrl);
        if (apiUrl is null)
        {
            apiUrl = savedApiUrl ?? (CanAsk ? AskApiUrl() : null);
            if (apiUrl is not null) config["Foreman:ApiUrl"] = apiUrl;
        }
        if (apiUrl is not null && savedApiUrl is null) (saved.ApiUrl, changed) = (apiUrl, true);

        var workDirectory = config["Foreman:WorkDirectory"];
        if (string.IsNullOrWhiteSpace(workDirectory))
        {
            if (!string.IsNullOrWhiteSpace(saved.WorkDirectory)) config["Foreman:WorkDirectory"] = saved.WorkDirectory;
        }
        else if (string.IsNullOrWhiteSpace(saved.WorkDirectory)) (saved.WorkDirectory, changed) = (workDirectory, true);

        if (!changed) return;
        try
        {
            saved.Save(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not remembered; it still runs with what it was given.
        }
    }

    /// <summary>Someone at a console: not a service, and input from a keyboard.</summary>
    public static bool CanAsk =>
        Environment.UserInteractive && !Console.IsInputRedirected
        && !WindowsServiceHelpers.IsWindowsService() && !SystemdHelpers.IsSystemdService();

    private static string? AskApiUrl()
    {
        Console.WriteLine();
        Console.WriteLine("  Foreman worker: which Foreman should this machine work for?");
        while (true)
        {
            Console.Write("  Address (e.g. foreman.example.nl): ");
            var line = Console.ReadLine();
            if (line is null) return null;
            if (NormalizeUrl(line) is { } url) return url;
            Console.WriteLine("  That is not a web address.");
        }
    }
}
