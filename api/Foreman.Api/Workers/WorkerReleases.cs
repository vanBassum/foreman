using System.Text.Json;
using System.Text.RegularExpressions;

namespace Foreman.Api.Workers;

public sealed record WorkerReleaseFileDto(string Rid, string Url, string Sha256, long Size);

/// <summary>The worker builds this Foreman serves; <c>Version</c> is null when it has none (a local API).</summary>
public sealed record WorkerReleaseDto(string? Version, IReadOnlyList<WorkerReleaseFileDto> Files);

public sealed class WorkerReleaseSettings
{
    public const string Section = "Workers";

    /// <summary>
    /// The folder with the worker builds: release.json and a subfolder per
    /// platform (win-x64/foreman-worker.exe, ...), as api/Dockerfile makes it.
    /// Empty: "workers" next to the API.
    /// </summary>
    public string DownloadPath { get; set; } = "";
}

/// <summary>
/// The worker for download, and the version workers update themselves to. The
/// image carries the builds (api/Dockerfile); release.json lists them with
/// their SHA-256. Only files it lists are ever served.
/// </summary>
public sealed partial class WorkerReleases(IConfiguration config, IWebHostEnvironment env, ILogger<WorkerReleases> logger)
{
    private sealed record Manifest(string Version, ManifestFile[] Files);

    private sealed record ManifestFile(string Rid, string File, string Sha256, long Size);

    private readonly Lazy<Manifest?> _manifest = new(() => Load(config, env, logger));

    public WorkerReleaseDto Release()
    {
        var manifest = _manifest.Value;
        return manifest is null
            ? new WorkerReleaseDto(null, [])
            : new WorkerReleaseDto(manifest.Version, manifest.Files
                .Select(f => new WorkerReleaseFileDto(f.Rid, $"{WorkerEndpoints.DaemonPath}/download/{f.Rid}", f.Sha256, f.Size))
                .ToList());
    }

    /// <summary>The file for a platform, or null when there is none.</summary>
    public (string Path, string Name)? Find(string rid)
    {
        var file = _manifest.Value?.Files.FirstOrDefault(f => f.Rid == rid);
        if (file is null) return null;
        var path = System.IO.Path.Combine(Folder(config, env), file.Rid, file.File);
        return File.Exists(path) ? (path, file.File) : null;
    }

    private static string Folder(IConfiguration config, IWebHostEnvironment env)
    {
        var configured = config.GetSection(WorkerReleaseSettings.Section).Get<WorkerReleaseSettings>()?.DownloadPath;
        return string.IsNullOrWhiteSpace(configured) ? System.IO.Path.Combine(env.ContentRootPath, "workers") : configured;
    }

    private static Manifest? Load(IConfiguration config, IWebHostEnvironment env, ILogger logger)
    {
        var path = System.IO.Path.Combine(Folder(config, env), "release.json");
        if (!File.Exists(path))
        {
            logger.LogInformation("No worker builds at {Path}: the worker cannot be downloaded from here.", path);
            return null;
        }
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path), JsonSerializerOptions.Web);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version)) return null;
            // A file name and a platform name from release.json are never a path.
            var files = manifest.Files.Where(f => SafeName().IsMatch(f.Rid) && SafeName().IsMatch(f.File)).ToArray();
            logger.LogInformation("Worker {Version} for {Platforms}", manifest.Version, string.Join(", ", files.Select(f => f.Rid)));
            return manifest with { Files = files };
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            logger.LogWarning("Cannot read {Path}: {Error}", path, e.Message);
            return null;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex SafeName();
}
