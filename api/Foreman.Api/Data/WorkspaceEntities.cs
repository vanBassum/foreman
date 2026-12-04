namespace Foreman.Api.Data;

// The workspace: projects, the workers that do the work, their checkouts, and
// the coding-agent sessions in them. A user sees the projects they own or are
// a member of, and the sessions in those; workers stay their owner's, unless
// lent to a project. All timestamps are UTC.

public sealed class Project
{
    public const int NameMaxLength = 100;

    public Guid Id { get; set; }

    /// <summary>Who made it: the only one who renames or deletes it and says who else is in it (<see cref="Members"/>).</summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>Unique among the owner's projects.</summary>
    public required string Name { get; set; }

    public DateTime CreatedAt { get; set; }

    public List<Repository> Repositories { get; set; } = [];

    /// <summary>Who works in it besides the owner: they see and do everything in it but manage it.</summary>
    public List<ProjectMember> Members { get; set; } = [];

    /// <summary>Workers their owners lent to the project: anyone in it can run sessions on them.</summary>
    public List<ProjectWorker> LentWorkers { get; set; } = [];
}

/// <summary>A user the owner shared the project with.</summary>
public sealed class ProjectMember
{
    public Guid ProjectId { get; set; }
    public Guid UserId { get; set; }
    public DateTime AddedAt { get; set; }
}

/// <summary>
/// A worker its owner lent to a project they are in: sessions of the project,
/// whoever started them, may run on it, each in its own folder and branch.
/// </summary>
public sealed class ProjectWorker
{
    public Guid ProjectId { get; set; }
    public Guid WorkerId { get; set; }
    public DateTime LentAt { get; set; }
}

/// <summary>
/// A git repository of a project: a project may have several (the UI and the
/// API apart). A session works in all of them at once, each in its own
/// subfolder named <see cref="Name"/>.
/// </summary>
public sealed class Repository
{
    public const int NameMaxLength = 100;
    public const int UrlMaxLength = 2000;

    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>The subfolder in a session's working folder; unique in the project.</summary>
    public required string Name { get; set; }

    /// <summary>What a worker clones, e.g. "git@github.com:me/foreman.git", an https URL or a local path.</summary>
    public required string Url { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// A machine that does the work: a daemon its owner paired with their account
/// (<see cref="WorkerPairing"/>). Nothing creates workers by hand.
/// </summary>
public sealed class Worker
{
    public const int NameMaxLength = 100;

    public Guid Id { get; set; }

    /// <summary>The user the daemon registered for; only they see it and can run work on it.</summary>
    public Guid OwnerUserId { get; set; }
    public required string Name { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>The daemon's last sign of life; it counts as online for a short while after.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>SHA-256 of the daemon's token; the token itself is never stored. Deleting the worker revokes it.</summary>
    public required byte[] TokenHash { get; set; }

    /// <summary>
    /// How many sessions may run on it at once, as its owner set it in Foreman;
    /// null: as many as the daemon asks for (<see cref="ReportedCapacity"/>).
    /// </summary>
    public int? MaxSessions { get; set; }

    /// <summary>How many sessions the daemon asked for at its last poll (its own Capacity setting).</summary>
    public int? ReportedCapacity { get; set; }
}

/// <summary>
/// A daemon asking to be paired, as in the OAuth device flow (RFC 8628): it
/// shows the user a short code and a link; the user signs in in any browser,
/// allows it, and the daemon, which polls with its device code, gets its token.
/// </summary>
public sealed class WorkerPairing
{
    public const int UserCodeLength = 8;

    /// <summary>SHA-256 of the device code only the daemon knows.</summary>
    public required byte[] DeviceCodeHash { get; set; }

    /// <summary>What the user sees and confirms, e.g. "WDJB-MJHT". Stored without the dash.</summary>
    public required string UserCode { get; set; }

    /// <summary>The name the daemon proposes (the machine name); the user may change it when allowing.</summary>
    public required string WorkerName { get; set; }
    public DateTime ExpiresAt { get; set; }

    /// <summary>Set when the user allows it: the worker made for them, whose token the daemon picks up once.</summary>
    public Guid? WorkerId { get; set; }

    /// <summary>The token for the daemon, kept only between allowing and the daemon's next poll.</summary>
    public string? PendingToken { get; set; }
    public bool Denied { get; set; }
}

/// <summary>
/// The working folder of a session on a worker: a subfolder per repository of
/// the project, each a git worktree on the session's own branch.
/// </summary>
public sealed class Checkout
{
    public const int BranchMaxLength = 250;
    public const int PathMaxLength = 1000;

    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public Guid WorkerId { get; set; }
    public required string Branch { get; set; }
    public required string Path { get; set; }
    public DateTime CreatedAt { get; set; }
}

public enum AgentSessionStatus
{
    /// <summary>No worker has taken it up yet.</summary>
    Queued,
    Running,
    /// <summary>Cannot go on without someone: see <see cref="AgentSession.WaitKind"/>.</summary>
    Waiting,
    Idle,
    Failed,
}

public enum WaitKind
{
    Approval,
    Question,
}

/// <summary>Who wrote a message or started a session.</summary>
public enum ActorKind
{
    /// <summary>A person, in the UI.</summary>
    User,
    /// <summary>An AI a person connected over MCP, acting on their behalf.</summary>
    Ai,
    /// <summary>The coding agent at work in the session.</summary>
    Agent,
}

/// <summary>
/// A coding agent at work in one checkout. Named so to keep it apart from
/// <see cref="UserSession"/>, a signed-in browser.
/// </summary>
public sealed class AgentSession
{
    public const int TitleMaxLength = 200;
    public const int WaitTextMaxLength = 4000;

    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>Where the agent works; null while no worker has a checkout for it.</summary>
    public Guid? CheckoutId { get; set; }
    public required string Title { get; set; }
    public AgentSessionStatus Status { get; set; }

    /// <summary>What it waits for, while <see cref="Status"/> is Waiting.</summary>
    public WaitKind? WaitKind { get; set; }
    public string? WaitText { get; set; }

    /// <summary>The person who started it, themselves or through an AI (<see cref="StartedByClient"/>).</summary>
    public Guid StartedByUserId { get; set; }

    /// <summary>The AI client's name when an AI started it over MCP; null when the person did.</summary>
    public string? StartedByClient { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>The last change: a message, a status. The list sorts on it.</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>When it was put away, out of the active list; null while it is active. Its conversation and branch stay.</summary>
    public DateTime? ArchivedAt { get; set; }

    /// <summary>The worker working on it now (Running), or that last did.</summary>
    public Guid? WorkerId { get; set; }

    /// <summary>The coding agent's own id of the conversation (Claude Code's session id), to go on with it.</summary>
    public string? AgentSessionId { get; set; }

    /// <summary>How much of its context the agent's conversation fills, in tokens, as the worker last reported it.</summary>
    public int? ContextTokens { get; set; }

    /// <summary>How many tokens the agent's model holds in its context.</summary>
    public int? ContextWindow { get; set; }

    /// <summary>The model the agent runs on (Claude Code's --model); null for the default.</summary>
    public string? Model { get; set; }

    /// <summary>How many tokens the agent's conversation may grow to before it is compacted; null for the default.</summary>
    public int? ContextLimit { get; set; }

    /// <summary>The agent's effort level (Claude Code's --effort); null for the default.</summary>
    public string? Effort { get; set; }

    /// <summary>Model calls the agent made, its subagents' included, over all its turns.</summary>
    public int UsageCalls { get; set; }

    /// <summary>Tokens over all turns, as Claude Code reports them: new input, output, read from and written to the prompt cache.</summary>
    public long UsageInputTokens { get; set; }
    public long UsageOutputTokens { get; set; }
    public long UsageCacheReadTokens { get; set; }
    public long UsageCacheWriteTokens { get; set; }

    /// <summary>The most the agent's context has held at one call.</summary>
    public int? PeakContextTokens { get; set; }

    /// <summary>The last message the agent has had; later ones from people are still to do.</summary>
    public long HandledThroughMessageId { get; set; }

    /// <summary>The goal of the project it works towards, if any.</summary>
    public Guid? GoalId { get; set; }

    public List<SessionMessage> Messages { get; set; } = [];
}

public sealed class SessionMessage
{
    public const int TextMaxLength = 100_000;
    public const int AgentNameMaxLength = 100;

    /// <summary>Increasing: the order of the conversation.</summary>
    public long Id { get; set; }
    public Guid SessionId { get; set; }
    public ActorKind AuthorKind { get; set; }

    /// <summary>The person, or the person an AI acts for. Null for the agent.</summary>
    public Guid? AuthorUserId { get; set; }

    /// <summary>The AI client's name (Ai), or the agent's name (Agent).</summary>
    public string? AuthorName { get; set; }
    public required string Text { get; set; }

    /// <summary>What the agent did along the way, one line each.</summary>
    public List<string> Steps { get; set; } = [];
    public DateTime CreatedAt { get; set; }
}

public enum GoalStatus
{
    Open,
    InProgress,
    Done,
    Cancelled,
}

/// <summary>
/// Something a project means to reach: a title, what it is about, and where it
/// stands. People (or their AI) set the status; sessions may work towards it
/// (<see cref="AgentSession.GoalId"/>), several per goal. No tasks, order or
/// planning: just what there is to reach, and which sessions are on it.
/// </summary>
public sealed class Goal
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 10_000;

    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public required string Title { get; set; }

    /// <summary>Markdown; empty when there is nothing more to say than the title.</summary>
    public required string Description { get; set; }
    public GoalStatus Status { get; set; }

    /// <summary>The person who made it, themselves or through an AI (<see cref="CreatedByClient"/>).</summary>
    public Guid CreatedByUserId { get; set; }
    public string? CreatedByClient { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
