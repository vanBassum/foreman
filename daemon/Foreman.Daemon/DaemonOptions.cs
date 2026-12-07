namespace Foreman.Daemon;

/// <summary>
/// The daemon's settings (section "Foreman"): from appsettings.json, environment
/// variables (Foreman__ApiUrl) or the command line (--Foreman:ApiUrl=…).
/// </summary>
public sealed class DaemonOptions
{
    public const string Section = "Foreman";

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

    /// <summary>A model to use instead of Claude Code's default, e.g. "sonnet", when Foreman does not choose one for the session.</summary>
    public string? Model { get; set; }
}
