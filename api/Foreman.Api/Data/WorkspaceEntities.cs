namespace Foreman.Api.Data;

// The workspace: projects, the workers that do the work, their checkouts, and
// the coding-agent sessions in them. A user sees the projects they own or are
// a member of, and the sessions in those. Everyone runs sessions on their own
// workers only, unless an owner shares one in a project (ProjectWorker). All
// timestamps are UTC.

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

    /// <summary>Workers their owners shared in the project, with everyone in it or some of them.</summary>
    public List<ProjectWorker> WorkerShares { get; set; } = [];
}

/// <summary>A user the owner shared the project with.</summary>
public sealed class ProjectMember
{
    public Guid ProjectId { get; set; }
    public Guid UserId { get; set; }
    public DateTime AddedAt { get; set; }
}

/// <summary>
/// A worker its owner shared in one project they are in: sessions of that
/// project started by everyone in it (<see cref="AllMembers"/>), or else by the
/// <see cref="Users"/> named, may run on it, each in its own folder and branch.
/// Nothing carries over to the owner's other projects. Without one, a worker
/// runs only its owner's sessions (Workspace.RunnerAccess).
/// </summary>
public sealed class ProjectWorker
{
    public Guid ProjectId { get; set; }
    public Guid WorkerId { get; set; }
    public DateTime LentAt { get; set; }

    /// <summary>Everyone in the project, also who joins later; false: only <see cref="Users"/>.</summary>
    public bool AllMembers { get; set; }

    /// <summary>Who may use it when not <see cref="AllMembers"/>; never empty then.</summary>
    public List<ProjectWorkerUser> Users { get; set; } = [];
}

/// <summary>Someone in the project its owner shared a worker with by name.</summary>
public sealed class ProjectWorkerUser
{
    public Guid ProjectId { get; set; }
    public Guid WorkerId { get; set; }
    public Guid UserId { get; set; }
    public DateTime AddedAt { get; set; }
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

    /// <summary>
    /// What the project's environment runs of it: a branch (a session's own
    /// branch too), a tag or a commit. Null: the head of the default branch.
    /// </summary>
    public string? EnvironmentRef { get; set; }
}

/// <summary>
/// The project's development environment: its own folder on one worker, with
/// every repository on the ref it is set to (<see cref="Repository.EnvironmentRef"/>),
/// and the processes that run there (<see cref="Processes"/>): the apps the
/// project's people open and test. It runs apart from the sessions; they, an
/// AI or a person ask it to run another branch or commit, and the worker does
/// so without an agent. Made the first time something is set.
/// </summary>
public sealed class ProjectEnvironment
{
    public const int ErrorMaxLength = 4000;

    public Guid ProjectId { get; set; }

    /// <summary>Where it runs: a worker of someone in the project, or one lent to it. Null: nowhere.</summary>
    public Guid? WorkerId { get; set; }

    /// <summary>
    /// Goes up with every change to what it should run (a ref, a process, the
    /// worker). The worker reports which generation it runs, so Foreman knows
    /// when a change has been carried out.
    /// </summary>
    public int Generation { get; set; }

    /// <summary>Why the last change failed; the worker went back to what ran before. Null once a change succeeds.</summary>
    public string? LastError { get; set; }

    public DateTime UpdatedAt { get; set; }

    public List<EnvironmentProcess> Processes { get; set; } = [];
}

/// <summary>
/// A long-running process of a project's environment (a dev server, an API):
/// the worker starts it in the environment's folder, and again after every
/// switch to another ref or a restart of the worker.
/// </summary>
public sealed class EnvironmentProcess
{
    public const int NameMaxLength = 60;
    public const int CommandMaxLength = 2000;
    public const int DirectoryMaxLength = 300;

    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>Unique in the environment, ignoring case.</summary>
    public required string Name { get; set; }

    /// <summary>A shell command line.</summary>
    public required string Command { get; set; }

    /// <summary>Where it runs, relative to the environment's folder: "." for the folder itself, "ui" for a repository.</summary>
    public required string Directory { get; set; }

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

    public const int DaemonVersionMaxLength = 64;

    /// <summary>The daemon's version, from the User-Agent of its last request; null until it has sent one.</summary>
    public string? DaemonVersion { get; set; }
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
    /// <summary>The agent's turn is over and nothing is asked of it. Not the same as done: see <see cref="Completed"/>.</summary>
    Idle,
    Failed,

    /// <summary>
    /// Declared done by an orchestrator (an AI over MCP), never by the session's own agent: the agent can only
    /// report that it thinks it is done. Takes no messages until it is reopened. Stored as its name, like the others.
    /// </summary>
    Completed,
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

    /// <summary>
    /// Legacy: archiving is gone, and nothing reads or writes this any more. The column stays so that no
    /// data is lost: sessions archived earlier are listed like any other.
    /// </summary>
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

    /// <summary>The files that went with it.</summary>
    public List<Attachment> Attachments { get; set; } = [];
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

/// <summary>
/// A file someone attached to a message: an image to look at, a log, a PDF.
/// It is uploaded first, to a project, and stays the uploader's alone until
/// it goes with a message (<see cref="MessageId"/>); from then on everyone in
/// the project sees it, and the worker that runs the session gets it. Its
/// bytes are in <see cref="AttachmentContent"/>, so a list never loads them.
/// </summary>
public sealed class Attachment
{
    public const int NameMaxLength = 120;
    public const int ContentTypeMaxLength = 100;

    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>Who uploaded it, themselves or through an AI (<see cref="UploadedByClient"/>).</summary>
    public Guid UploadedByUserId { get; set; }
    public string? UploadedByClient { get; set; }

    /// <summary>The session and message it went with; null while it waits to be sent.</summary>
    public Guid? SessionId { get; set; }
    public long? MessageId { get; set; }

    /// <summary>Its place among the message's files, as they were given.</summary>
    public int Position { get; set; }

    /// <summary>A safe file name: no folders, no characters a file system refuses (see Attachments.SafeName).</summary>
    public required string Name { get; set; }

    /// <summary>For an image, what its bytes are (sniffed), never only what the uploader said.</summary>
    public required string ContentType { get; set; }
    public long Size { get; set; }

    /// <summary>A PNG, JPEG, GIF or WebP by its bytes: shown inline, and read as an image by the agent.</summary>
    public bool IsImage { get; set; }

    /// <summary>SHA-256 of the bytes, which the worker checks what it downloaded against.</summary>
    public required byte[] Sha256 { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Its bytes' key in the object store; null for an attachment whose bytes
    /// are only in <see cref="AttachmentContent"/> (from before the object
    /// store, or without one). Copied ones keep their row there too.
    /// </summary>
    public string? BlobKey { get; set; }
}

/// <summary>The bytes of an attachment in the database (see <see cref="Attachment.BlobKey"/>).</summary>
public sealed class AttachmentContent
{
    public Guid AttachmentId { get; set; }
    public required byte[] Data { get; set; }
}

public enum IntegrationState
{
    /// <summary>The session's worker has yet to carry it out.</summary>
    Pending,
    /// <summary>Every repository is on the target: merged and pushed, or there already.</summary>
    Integrated,
    /// <summary>A merge conflicts; nothing was pushed anywhere.</summary>
    Conflict,
    Failed,
}

public enum IntegrationRepositoryState
{
    /// <summary>Merged into the target, and pushed.</summary>
    Merged,
    /// <summary>The target has all of the session's commits already: nothing to merge.</summary>
    UpToDate,
    /// <summary>The merge conflicts in these files; nothing was merged.</summary>
    Conflict,
    /// <summary>The session's folder has changes nobody committed; nothing was merged.</summary>
    Uncommitted,
    /// <summary>Merges cleanly, but was not pushed: another repository could not be integrated.</summary>
    HeldBack,
    /// <summary>Origin refused the push (the target moved meanwhile, or it is protected). Nothing was overwritten.</summary>
    Rejected,
    Failed,
}

/// <summary>
/// An orchestrator's request to merge a session's branch into a target branch,
/// in every repository of the project, and push the merges, never forced. The
/// session's worker carries it out, in the clones its folder comes from; the
/// session's own branch and folder stay as they are. Apart from the session's
/// status: a session can be completed and not integrated, or the other way round.
/// </summary>
public sealed class SessionIntegration
{
    public const int TargetMaxLength = 250;
    public const int ErrorMaxLength = 500;

    public Guid Id { get; set; }
    public Guid SessionId { get; set; }

    /// <summary>The worker the session's folder is on: the one that carries it out.</summary>
    public Guid WorkerId { get; set; }

    public required string Target { get; set; }
    public IntegrationState State { get; set; }

    /// <summary>On a conflict, ask the session's agent to resolve it in its own branch. Its resolution is integrated only when asked again.</summary>
    public bool AskAgentOnConflict { get; set; }

    /// <summary>The agent was asked to resolve the conflict.</summary>
    public bool AgentAsked { get; set; }

    public Guid RequestedByUserId { get; set; }
    public required string RequestedByClient { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    /// <summary>How it went per repository, as JSON (<see cref="Workspace.IntegrationRepositoryDto"/>); null while pending.</summary>
    public string? Repositories { get; set; }

    /// <summary>Why it failed as a whole, apart from any repository: the worker never carried it out.</summary>
    public string? Error { get; set; }
}

/// <summary>
/// One file of an agent's conversation as Claude Code keeps it on the worker:
/// the transcript "&lt;id&gt;.jsonl", or a file in its folder "&lt;id&gt;/…"
/// (subagents, large tool results). The worker uploads each after a turn,
/// gzipped, to the object store under <see cref="BlobKey"/>; another worker
/// downloads them to go on with the conversation.
/// </summary>
public sealed class SessionTranscriptFile
{
    public const int PathMaxLength = 300;

    public Guid Id { get; set; }
    public Guid SessionId { get; set; }

    /// <summary>Claude Code's id of the conversation (<see cref="AgentSession.AgentSessionId"/>).</summary>
    public required string AgentSessionId { get; set; }

    /// <summary>Relative to Claude Code's project folder, with '/' (see Transcripts.ValidPath).</summary>
    public required string Path { get; set; }

    /// <summary>The file's size and SHA-256, uncompressed.</summary>
    public long Size { get; set; }
    public required byte[] Sha256 { get; set; }

    public required string BlobKey { get; set; }

    /// <summary>The worker that uploaded it last.</summary>
    public Guid? WorkerId { get; set; }
    public DateTime UpdatedAt { get; set; }
}
