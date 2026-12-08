using System.Text.Json;

namespace Foreman.Daemon;

/// <summary>
/// A VS Code workspace file per checkout folder (a session's, or the project's
/// environment "main"), so the person opens exactly the folders the agent works
/// in: one root per repository in it. The file lies beside the folder,
/// "&lt;work&gt;/&lt;project&gt;/&lt;folder&gt;.code-workspace", outside every
/// repository and outside the agent's own folder. Foreman derives the same name
/// from the checkout's path (api/Foreman.Api/Workspace/VsCode.cs): keep the two alike.
/// </summary>
public static class VsCodeWorkspace
{
    public const string Extension = ".code-workspace";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string FileFor(string folder) => Path.TrimEndingDirectorySeparator(folder) + Extension;

    /// <summary>
    /// Writes the workspace of the folder, listing the repositories it has now
    /// (each subfolder with a ".git"). Leaves a file that is already right alone,
    /// so an open VS Code does not reload it. Nothing for a folder without repositories.
    /// Never fails the work it goes with: a file that cannot be written is only logged.
    /// </summary>
    public static void Write(string folder, ILogger logger)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            var repositories = Directory.EnumerateDirectories(folder)
                .Where(d => Path.Exists(Path.Combine(d, ".git")))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (repositories.Count == 0) return;

            var json = JsonSerializer.Serialize(new { folders = repositories.Select(path => new { path }), settings = new { } }, Indented) + "\n";
            var file = FileFor(folder);
            if (File.Exists(file) && File.ReadAllText(file) == json) return;
            File.WriteAllText(file, json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("No VS Code workspace for {Folder}: {Error}", folder, e.Message);
        }
    }

    /// <summary>
    /// Writes the workspaces of every checkout under the work directory
    /// ("&lt;work&gt;/&lt;project&gt;/&lt;folder&gt;"), also those made before
    /// the worker wrote them.
    /// </summary>
    public static void WriteAll(DaemonOptions options, ILogger logger)
    {
        if (!Directory.Exists(options.WorkDirectory)) return;
        foreach (var project in Directory.EnumerateDirectories(options.WorkDirectory))
        {
            // The clones in ".foreman/repos" are no checkout.
            if (Path.GetFullPath(project) == Path.GetFullPath(options.StateDirectory)) continue;
            foreach (var folder in Directory.EnumerateDirectories(project))
                Write(folder, logger);
        }
    }
}
