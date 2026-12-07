namespace Foreman.Daemon;

/// <summary>
/// The daemon's settings (section "Foreman"): from appsettings.json, environment
/// variables (Foreman__ApiUrl) or the command line (--Foreman:ApiUrl=…).
/// </summary>
public sealed class DaemonOptions
{
    public const string Section = "Foreman";

    /// <summary>
    /// The name of this worker when one machine runs more than one, e.g. "work"
    /// and "home": each gets its own remembered settings, work directory, worker
    /// name and Claude Code folder. Empty for the one worker of a machine, which
    /// keeps everything where it always was.
    /// </summary>
    public string? Instance { get; set; }

    /// <summary>Where Foreman runs, e.g. "https://foreman.example.nl" (the origin of the UI).</summary>
    public string ApiUrl { get; set; } = "";

    /// <summary>
    /// The one folder Foreman works in on this machine: repositories, session
    /// folders, and its own state under ".foreman". Manual work belongs elsewhere.
    /// </summary>
    public string WorkDirectory { get; set; } = "";

    /// <summary>The name proposed when pairing; the machine name by default.</summary>
    public string? Name { get; set; }

    /// <summary>How many sessions run at once, unless the owner set a limit for the worker in Foreman: that one holds then.</summary>
    public int Capacity { get; set; } = 2;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Whether pairing opens the link in a browser on this machine (when it has one).</summary>
    public bool OpenBrowser { get; set; } = true;

    /// <summary>
    /// Whether the worker's owner may open apps on this machine (dev servers on
    /// localhost) through Foreman. Only the owner can, signed in to Foreman.
    /// </summary>
    public bool ForwardApps { get; set; } = true;

    /// <summary>
    /// Whether the worker updates itself to the version Foreman serves, once no
    /// session runs and no process is running. Only a downloaded build does.
    /// </summary>
    public bool AutoUpdate { get; set; } = true;

    public ClaudeOptions Claude { get; set; } = new();

    public FlashLoreOptions FlashLore { get; set; } = new();

    public string StateDirectory => Path.Combine(WorkDirectory, ".foreman");

    /// <summary>
    /// Fills in what was left out. A named instance gets its own work directory
    /// (~/foreman-work-&lt;instance&gt;), worker name (&lt;machine&gt;-&lt;instance&gt;) and
    /// Claude Code folder, unless they are given; the one worker of a machine
    /// gets what it always got.
    /// </summary>
    /// <param name="inheritedClaudeConfigDirectory">CLAUDE_CONFIG_DIR as the daemon was started with.</param>
    public void Complete(string? inheritedClaudeConfigDirectory)
    {
        if (string.IsNullOrWhiteSpace(Instance)) Instance = null;
        if (string.IsNullOrWhiteSpace(WorkDirectory))
            WorkDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Instance is null ? "foreman-work" : $"foreman-work-{Instance}");
        WorkDirectory = Path.GetFullPath(Environment.ExpandEnvironmentVariables(WorkDirectory));
        ApiUrl = ApiUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(Name) && Instance is not null) Name = $"{Environment.MachineName}-{Instance}";

        if (string.IsNullOrWhiteSpace(Claude.ConfigDirectory))
            Claude.ConfigDirectory = !string.IsNullOrWhiteSpace(inheritedClaudeConfigDirectory) ? inheritedClaudeConfigDirectory
                : Instance is not null ? Path.Combine(WorkerSettings.Folder(Instance), "claude")
                : null;
        if (Claude.ConfigDirectory is not null)
            Claude.ConfigDirectory = Path.GetFullPath(Environment.ExpandEnvironmentVariables(Claude.ConfigDirectory));
    }
}

public sealed class ClaudeOptions
{
    /// <summary>The Claude Code command: "claude" on the PATH, or a full path.</summary>
    public string Command { get; set; } = "claude";

    /// <summary>
    /// Claude Code's permission mode. "bypassPermissions": the agent may do
    /// anything in its folder without asking (the first version: no approvals
    /// through Foreman yet). Run the daemon only where that is acceptable.
    /// </summary>
    public string PermissionMode { get; set; } = "bypassPermissions";

    /// <summary>
    /// Claude Code's own folder (CLAUDE_CONFIG_DIR): its sign-in, settings and
    /// conversations. Empty: as the daemon was started (~/.claude, unless
    /// CLAUDE_CONFIG_DIR is set). A named instance has its own by default.
    /// </summary>
    public string? ConfigDirectory { get; set; }

    /// <summary>A model to use instead of Claude Code's default, e.g. "sonnet", when Foreman does not choose one for the session.</summary>
    public string? Model { get; set; }
}
