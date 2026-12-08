using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Mcp;
using Foreman.Api.Storage;
using Foreman.Api.Telemetry;
using Foreman.Api.Workspace;

namespace Foreman.Api.Workers;

/* -------------------------------------------------------------------------- */
/*  What the daemon sends and gets.                                           */
/* -------------------------------------------------------------------------- */

public sealed record PairingStartDto(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    string VerificationUriComplete,
    int ExpiresIn,
    int Interval);

public sealed record PairingTokenDto(string Token, Guid WorkerId, string WorkerName);

/// <summary>A pairing as the user sees it before allowing it.</summary>
public sealed record PairingInfoDto(string UserCode, string WorkerName);

/// <summary>A file that goes with a message: the daemon downloads it (GET /api/worker/attachments/{id}) and checks it against <see cref="Sha256"/>.</summary>
public sealed record JobAttachmentDto(Guid Id, string Name, string ContentType, long Size, bool Image, string Sha256);

/// <summary>
/// A person's message the agent has not had yet. <see cref="From"/>: "Ann", or "ChatGPT for Ann".
/// <see cref="Attachments"/>: left out when none went with it.
/// </summary>
public sealed record JobMessageDto(
    long Id,
    string From,
    string Text,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<JobAttachmentDto>? Attachments = null);

/// <summary>
/// A session for the daemon to work on: the project's repositories, the
/// working folder it has on this worker (null the first time), and the
/// messages to pass on to the agent. <see cref="Model"/> and
/// <see cref="ContextLimit"/>: what the agent runs on, and how far its
/// conversation may grow before it is compacted; <see cref="Effort"/>: how
/// thoroughly it works (Claude Code's --effort). <see cref="Telemetry"/>: where
/// Claude Code sends its OpenTelemetry events for this turn; null for none.
/// </summary>
public sealed record WorkerJobDto(
    Guid SessionId,
    string ProjectName,
    IReadOnlyList<RepositoryDto> Repositories,
    CheckoutDto? Checkout,
    string? AgentSessionId,
    IReadOnlyList<JobMessageDto> Messages,
    string? Title = null,
    Guid ProjectId = default,
    string? Model = null,
    int? ContextLimit = null,
    string? Effort = null,
    WorkerTelemetryDto? Telemetry = null);

/// <summary>
/// An integration for the worker to carry out (Workspace/Integrations.cs): merge <see cref="Branch"/> into
/// <see cref="Target"/> in every repository, the session's folder being <see cref="Folder"/>, and push the
/// merges, never forced, only when every repository merged cleanly. <see cref="Message"/>: of the merge commits.
/// </summary>
public sealed record IntegrationJobDto(
    Guid IntegrationId,
    Guid SessionId,
    string Folder,
    string Branch,
    string Target,
    string Message,
    IReadOnlyList<RepositoryDto> Repositories);

/// <summary>
/// <see cref="Commands"/>: what the owner asked to be done with the worker's processes since the last poll.
/// <see cref="Stops"/>: sessions it runs that someone asked to stop: end their agent, and finish the turn as stopped.
/// <see cref="Environments"/>: the projects' environments it is to run, as they should be; any other it stops.
/// <see cref="Integrations"/>: integrations of sessions whose folder is on it, for it to carry out and report.
/// </summary>
public sealed record PollResultDto(
    Guid WorkerId,
    string WorkerName,
    IReadOnlyList<WorkerJobDto> Jobs,
    IReadOnlyList<ProcessCommandDto>? Commands = null,
    IReadOnlyList<Guid>? Stops = null,
    IReadOnlyList<EnvironmentSpecDto>? Environments = null,
    IReadOnlyList<IntegrationJobDto>? Integrations = null);

/// <summary>
/// Pairing daemons with their owner, and the daemon's side of a session: taking
/// queued sessions up, writing the agent's messages, and finishing a turn.
/// </summary>
public sealed partial class WorkerService(ForemanDbContext db, TimeProvider clock, AuditLog audit, EnvironmentStore environments, WorkerSlots slots,
    IObjectStore? objects = null, TelemetryTokens? telemetry = null)
{
    public static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(10);
    public const int PairingPollSeconds = 3;
    public const string PairPath = "/pair";
    public const string AgentName = "Claude Code";

    /// <summary>The note a stopped turn leaves in the conversation.</summary>
    public const string StoppedText = "Stopped before the turn was done. What was asked until now will not run; send a message to go on.";

    /// <summary>
    /// How an agent message that reports the work done begins (report_done). The report is only a signal for an
    /// orchestrator: it changes no status. Kept as a message so that it needs no column of its own.
    /// </summary>
    public const string DoneReportPrefix = "Reported done: ";
    public const int DoneSummaryMaxLength = 4000;
    public const int MaxCapacity = 8;
    public const int MaxSteps = 200;
    public const int StepMaxLength = 500;

    /// <summary>What a daemon says it can do with its poll: one that receives attachments says this.</summary>
    public const string AttachmentsFeature = "attachments";

    /// <summary>A daemon that carries out integrations (SessionIntegrator) says this.</summary>
    public const string IntegrationsFeature = "integrations";

    // No vowels, no look-alikes: nothing to misread, no words (RFC 8628 §6.1).
    private const string UserCodeAlphabet = "BCDFGHJKLMNPQRSTVWXZ";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /* -------------------------------- pairing ------------------------------- */

    public async Task<PairingStartDto> StartPairing(string? name, string publicOrigin, CancellationToken ct)
    {
        await db.WorkerPairings.Where(p => p.ExpiresAt < Now).ExecuteDeleteAsync(ct);

        var deviceCode = McpSecrets.Random();
        string userCode;
        do userCode = new string(RandomNumberGenerator.GetItems<char>(UserCodeAlphabet, WorkerPairing.UserCodeLength));
        while (await db.WorkerPairings.AnyAsync(p => p.UserCode == userCode, ct));

        db.WorkerPairings.Add(new WorkerPairing
        {
            DeviceCodeHash = McpSecrets.Hash(deviceCode),
            UserCode = userCode,
            WorkerName = WorkspaceService.ValidWorkerName(string.IsNullOrWhiteSpace(name) ? "worker" : name),
            ExpiresAt = Now + PairingLifetime,
        });
        await db.SaveChangesAsync(ct);

        var shown = $"{userCode[..4]}-{userCode[4..]}";
        return new PairingStartDto(
            deviceCode,
            shown,
            publicOrigin + PairPath,
            $"{publicOrigin}{PairPath}?code={shown}",
            (int)PairingLifetime.TotalSeconds,
            PairingPollSeconds);
    }

    /// <summary>
    /// The daemon asks whether it has been allowed yet. Once allowed it gets its
    /// token, made only now so it is never stored, and the pairing is gone.
    /// Error codes as in RFC 8628: authorization_pending, access_denied, expired_token.
    /// </summary>
    public async Task<PairingTokenDto> PollPairing(string? deviceCode, CancellationToken ct)
    {
        var hash = McpSecrets.Hash(deviceCode ?? "");
        var pairing = await db.WorkerPairings.SingleOrDefaultAsync(p => p.DeviceCodeHash == hash, ct)
            ?? throw WorkspaceException.Invalid("expired_token");

        if (pairing.ExpiresAt < Now || pairing.Denied)
        {
            db.WorkerPairings.Remove(pairing);
            await db.SaveChangesAsync(ct);
            throw WorkspaceException.Invalid(pairing.Denied ? "access_denied" : "expired_token");
        }
        if (pairing.WorkerId is not { } workerId)
            throw WorkspaceException.Invalid("authorization_pending");

        var worker = await db.Workers.SingleAsync(w => w.Id == workerId, ct);
        var token = WorkerTokenHandler.NewToken();
        worker.TokenHash = McpSecrets.Hash(token);
        db.WorkerPairings.Remove(pairing);
        await db.SaveChangesAsync(ct);
        return new PairingTokenDto(token, worker.Id, worker.Name);
    }

    public async Task<PairingInfoDto> GetPairing(string? userCode, CancellationToken ct)
    {
        var pairing = await FindOpenPairing(userCode, ct);
        return new PairingInfoDto($"{pairing.UserCode[..4]}-{pairing.UserCode[4..]}", pairing.WorkerName);
    }

    /// <summary>The signed-in user allows the daemon: it becomes their worker.</summary>
    public async Task Allow(Acting acting, string? userCode, string? name, CancellationToken ct)
    {
        var pairing = await FindOpenPairing(userCode, ct);
        var worker = new Worker
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = acting.UserId,
            Name = string.IsNullOrWhiteSpace(name) ? pairing.WorkerName : WorkspaceService.ValidWorkerName(name),
            CreatedAt = Now,
            // A stand-in nobody knows, until the daemon fetches its real token.
            TokenHash = McpSecrets.Hash(McpSecrets.Random()),
        };
        db.Workers.Add(worker);
        pairing.WorkerId = worker.Id;
        audit.Add(AuditTypes.WorkerPaired, acting.UserId, detail: $"worker={worker.Id} name={worker.Name}");
        await db.SaveChangesAsync(ct);
    }

    public async Task Deny(string? userCode, CancellationToken ct)
    {
        var pairing = await FindOpenPairing(userCode, ct);
        pairing.Denied = true;
        await db.SaveChangesAsync(ct);
    }

    private async Task<WorkerPairing> FindOpenPairing(string? raw, CancellationToken ct)
    {
        var code = new string((raw ?? "").Where(char.IsAsciiLetter).Select(char.ToUpperInvariant).ToArray());
        var pairing = await db.WorkerPairings.SingleOrDefaultAsync(p => p.UserCode == code, ct);
        if (pairing is null || pairing.ExpiresAt < Now || pairing.Denied || pairing.WorkerId is not null)
            throw WorkspaceException.NotFound("pairing");
        return pairing;
    }

    /* ------------------------------ the daemon ------------------------------ */

    /// <summary>
    /// The daemon's heartbeat. Sessions this worker had running that the daemon
    /// no longer runs (it restarted) are queued again; then it takes queued
    /// sessions it may run (<see cref="QueuedFor"/>) until as many run on it as
    /// it may run at once: the owner's
    /// <see cref="Worker.MaxSessions"/>, or else the daemon's own
    /// <paramref name="capacity"/>. The rest stay queued. A lower limit lets
    /// running sessions finish; a higher one takes more at this poll.
    /// </summary>
    /// <param name="features">What the daemon can do (<see cref="AttachmentsFeature"/>, <see cref="TranscriptsFeature"/>); an older one says nothing.</param>
    public async Task<PollResultDto> Poll(Guid workerId, int capacity, IReadOnlyCollection<Guid> running, CancellationToken ct,
        IReadOnlyCollection<string>? features = null)
    {
        var attachments = features?.Contains(AttachmentsFeature) == true;
        var transcripts = features?.Contains(TranscriptsFeature) == true;
        var now = Now;
        var runningIds = running.ToList();
        var reported = Math.Clamp(capacity, 0, MaxCapacity);

        // One poll of a worker at a time: the update locks the worker's row until
        // the commit, so two polls cannot both count the same free place.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Workers.Where(w => w.Id == workerId)
            .ExecuteUpdateAsync(u => u.SetProperty(w => w.ReportedCapacity, reported), ct);
        var worker = await db.Workers.AsNoTracking().SingleAsync(w => w.Id == workerId, ct);
        slots.Polled(workerId, reported, worker.MaxSessions ?? reported, runningIds);

        var lost = db.AgentSessions
            .Where(s => s.WorkerId == workerId && s.Status == AgentSessionStatus.Running && !runningIds.Contains(s.Id));
        foreach (var id in await lost.Select(s => s.Id).ToListAsync(ct))
            slots.Note(workerId, "Queued this session again: the worker had it running, but its daemon no longer runs it (restarted, or the end of the turn was not reported).", id);
        await lost.ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, AgentSessionStatus.Queued), ct);

        // What runs: what Foreman counts on it, or what the daemon still runs
        // (a turn Foreman took away, finishing), whichever is more.
        var active = await db.AgentSessions.CountAsync(s => s.WorkerId == workerId
            && (s.Status == AgentSessionStatus.Running || s.Status == AgentSessionStatus.Waiting), ct);
        var free = (worker.MaxSessions ?? reported) - Math.Max(active, running.Count);
        var jobs = new List<WorkerJobDto>();
        if (free <= 0)
        {
            await transaction.CommitAsync(ct);
            return new PollResultDto(worker.Id, worker.Name, jobs);
        }

        var queued = await QueuedFor(db, workerId, worker.OwnerUserId)
            .Where(s => !runningIds.Contains(s.Id))
            .Select(s => new { s.Id, s.UpdatedAt })
            .ToListAsync(ct);

        foreach (var candidate in queued.OrderBy(s => s.UpdatedAt).ThenBy(s => s.Id).Take(free))
        {
            // Another worker may take it at the same moment: only one wins.
            var taken = await db.AgentSessions
                .Where(s => s.Id == candidate.Id && s.Status == AgentSessionStatus.Queued && (s.WorkerId == null || s.WorkerId == workerId))
                .ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.Status, AgentSessionStatus.Running)
                    .SetProperty(s => s.WorkerId, workerId)
                    .SetProperty(s => s.UpdatedAt, now), ct);
            if (taken != 1) continue;
            slots.Took(workerId, candidate.Id);
            jobs.Add(await Job(workerId, candidate.Id, attachments, transcripts, ct));
        }
        await transaction.CommitAsync(ct);
        return new PollResultDto(worker.Id, worker.Name, jobs);
    }

    /// <summary>
    /// The queued sessions a worker may take up: those meant for it or for any
    /// worker, whose starter may use it in their project (<see cref="RunnerAccess"/>).
    /// Checked here too, for a session meant for it: what it was meant for
    /// may have been taken back since. It takes them oldest change first
    /// (<see cref="AgentSession.UpdatedAt"/>, then id).
    /// </summary>
    public static IQueryable<AgentSession> QueuedFor(ForemanDbContext db, Guid workerId, Guid ownerUserId) =>
        db.AgentSessions
            .Where(s => s.Status == AgentSessionStatus.Queued && (s.WorkerId == workerId || s.WorkerId == null))
            .Where(RunnerAccess.MayRunOn(db, workerId, ownerUserId));

    /// <param name="attachments">Whether the daemon receives attachments; an older one gets their names in the text instead, so the agent knows.</param>
    /// <param name="transcripts">Whether the daemon gets the agent's conversation back from Foreman when it is not on the worker.</param>
    private async Task<WorkerJobDto> Job(Guid workerId, Guid sessionId, bool attachments, bool transcripts, CancellationToken ct)
    {
        var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, ct);
        var project = await db.Projects.AsNoTracking().Include(p => p.Repositories).SingleAsync(p => p.Id == session.ProjectId, ct);
        var checkout = session.CheckoutId is { } c
            ? await db.Checkouts.AsNoTracking().Where(x => x.Id == c)
                .Select(x => new CheckoutDto(x.Id, x.ProjectId, x.WorkerId, x.Branch, x.Path)).SingleOrDefaultAsync(ct)
            : null;

        var messages = await db.SessionMessages.AsNoTracking()
            .Where(m => m.SessionId == sessionId && m.Id > session.HandledThroughMessageId && m.AuthorKind != ActorKind.Agent)
            .OrderBy(m => m.Id)
            .ToListAsync(ct);
        var userIds = messages.Where(m => m.AuthorUserId != null).Select(m => m.AuthorUserId!.Value).Distinct().ToList();
        var names = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName ?? u.Email, ct);
        string From(SessionMessage m)
        {
            var person = names.GetValueOrDefault(m.AuthorUserId ?? Guid.Empty, "?");
            return m.AuthorKind == ActorKind.Ai ? $"{m.AuthorName} for {person}" : person;
        }
        var messageIds = messages.Select(m => m.Id).ToList();
        var files = (await db.Attachments.AsNoTracking()
                .Where(a => a.MessageId != null && messageIds.Contains(a.MessageId.Value))
                .ToListAsync(ct))
            .OrderBy(a => a.Position)
            .GroupBy(a => a.MessageId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(a =>
                new JobAttachmentDto(a.Id, a.Name, a.ContentType, a.Size, a.IsImage, Convert.ToHexStringLower(a.Sha256))).ToList());
        JobMessageDto ToJob(SessionMessage m)
        {
            var attached = files.GetValueOrDefault(m.Id);
            if (attached is null) return new JobMessageDto(m.Id, From(m), m.Text);
            if (attachments) return new JobMessageDto(m.Id, From(m), m.Text, attached);
            var names = string.Join(", ", attached.Select(a => a.Name));
            return new JobMessageDto(m.Id, From(m),
                $"{m.Text}\n\n[Attached in Foreman, but this worker is too old to receive files: {names}. Ask the person to update the worker.]".TrimStart());
        }

        // The conversation is on the worker with the session's folder. Another
        // worker gets it back from what was kept of it (TranscriptsFeature); an
        // older daemon could not, and starts a new conversation as before.
        var agentSessionId = checkout?.WorkerId == workerId || transcripts ? session.AgentSessionId : null;

        return new WorkerJobDto(
            session.Id,
            project.Name,
            project.Repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => new RepositoryDto(r.Id, r.Name, r.Url)).ToList(),
            checkout,
            agentSessionId,
            messages.Select(ToJob).ToList(),
            session.Title,
            project.Id,
            AgentModels.ModelOf(session.Model),
            AgentModels.ContextLimitOf(session.ContextLimit),
            AgentModels.EffortOf(session.Effort),
            messages.Count > 0 ? telemetry?.ForTurn(new TelemetryGrant(session.Id, workerId, messages[^1].Id)) : null);
    }

    /// <summary>
    /// The bytes of an attachment for the daemon: only of a message of a
    /// session this worker runs now. Anything else is not found.
    /// </summary>
    public async Task<AttachmentFile> ReadAttachment(Guid workerId, Guid attachmentId, CancellationToken ct)
    {
        var attachment = await db.Attachments.AsNoTracking()
            .Where(a => a.Id == attachmentId && a.MessageId != null
                && db.AgentSessions.Any(s => s.Id == a.SessionId && s.WorkerId == workerId
                    && (s.Status == AgentSessionStatus.Running || s.Status == AgentSessionStatus.Waiting)))
            .SingleOrDefaultAsync(ct)
            ?? throw WorkspaceException.NotFound("attachment");
        var data = await Attachments.ReadData(db, objects, attachment, ct);
        return new AttachmentFile(Attachments.ToDto(attachment), data);
    }

    /// <summary>The project of each of these sessions, for processes a daemon reports by session only.</summary>
    public async Task<IReadOnlyDictionary<Guid, Guid>> ProjectsOf(IEnumerable<Guid> sessionIds, CancellationToken ct)
    {
        var ids = sessionIds.Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<Guid, Guid>();
        return await db.AgentSessions.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.ProjectId, ct);
    }

    /// <summary>The daemon made the session's working folder.</summary>
    public async Task<CheckoutDto> ReportCheckout(Guid workerId, Guid sessionId, string? path, string? branch, CancellationToken ct)
    {
        var session = await RunningHere(workerId, sessionId, ct);
        var checkout = new Checkout
        {
            Id = Guid.CreateVersion7(),
            ProjectId = session.ProjectId,
            WorkerId = workerId,
            Path = Required(path, Checkout.PathMaxLength, "path"),
            Branch = Required(branch, Checkout.BranchMaxLength, "branch"),
            CreatedAt = Now,
        };
        db.Checkouts.Add(checkout);
        session.CheckoutId = checkout.Id;
        await db.SaveChangesAsync(ct);
        return new CheckoutDto(checkout.Id, checkout.ProjectId, checkout.WorkerId, checkout.Branch, checkout.Path);
    }

    /// <summary>What the agent said, with what it did on the way.</summary>
    public async Task<long> AddAgentMessage(Guid workerId, Guid sessionId, string? text, IReadOnlyList<string>? steps, CancellationToken ct,
        int? contextTokens = null)
    {
        var session = await RunningHere(workerId, sessionId, ct);
        if (contextTokens is > 0) session.ContextTokens = contextTokens;
        var message = new SessionMessage
        {
            SessionId = session.Id,
            AuthorKind = ActorKind.Agent,
            AuthorName = AgentName,
            Text = (text ?? "").Trim() is { Length: <= SessionMessage.TextMaxLength } t ? t : throw WorkspaceException.Invalid("message_too_long"),
            Steps = ValidSteps(steps),
            CreatedAt = Now,
        };
        if (message.Text.Length == 0 && message.Steps.Count == 0) throw WorkspaceException.Invalid("message_required");
        db.SessionMessages.Add(message);
        session.UpdatedAt = message.CreatedAt;
        await db.SaveChangesAsync(ct);
        return message.Id;
    }

    /// <summary>
    /// The agent's turn is over. It had the messages through
    /// <paramref name="handledThrough"/>; if people wrote more meanwhile, the
    /// session is queued again for the next turn, else it is idle (or failed).
    /// </summary>
    /// <param name="stopped">
    /// Someone stopped the turn: the session goes idle, and what was asked of it
    /// until now, also since the turn began, will not run.
    /// </param>
    /// <param name="usage">What the turn used, by Claude Code's output; kept with the turn (<see cref="SessionTurn"/>).</param>
    /// <param name="agentMs">How long Claude Code ran for the turn; null from an older daemon.</param>
    public async Task Finish(Guid workerId, Guid sessionId, long handledThrough, string? agentSessionId, bool failed, string? error, CancellationToken ct,
        bool stopped = false, TurnUsageInput? usage = null, long? agentMs = null)
    {
        var session = await RunningHere(workerId, sessionId, ct);
        // Saved with the session's new status, so a finish sent again finds it no longer running and adds no second turn.
        db.SessionTurns.Add(new SessionTurn
        {
            SessionId = session.Id,
            ProjectId = session.ProjectId,
            WorkerId = workerId,
            Turn = handledThrough,
            EndedAt = Now,
            AgentMs = agentMs is >= 0 ? agentMs : null,
            Failed = failed && !stopped,
            Stopped = stopped,
            Calls = usage?.Calls,
            InputTokens = usage?.InputTokens,
            OutputTokens = usage?.OutputTokens,
            CacheReadTokens = usage?.CacheReadTokens,
            CacheWriteTokens = usage?.CacheWriteTokens,
        });
        var now = Now;
        session.HandledThroughMessageId = Math.Max(session.HandledThroughMessageId, handledThrough);
        if (stopped)
        {
            failed = false;
            var last = await db.SessionMessages.Where(m => m.SessionId == sessionId).MaxAsync(m => (long?)m.Id, ct) ?? 0;
            session.HandledThroughMessageId = Math.Max(session.HandledThroughMessageId, last);
            db.SessionMessages.Add(new SessionMessage
            {
                SessionId = session.Id,
                AuthorKind = ActorKind.Agent,
                AuthorName = AgentName,
                Text = StoppedText,
                CreatedAt = now,
            });
        }
        if (!string.IsNullOrWhiteSpace(agentSessionId)) session.AgentSessionId = agentSessionId.Trim()[..Math.Min(agentSessionId.Trim().Length, 200)];
        if (failed && !string.IsNullOrWhiteSpace(error))
            db.SessionMessages.Add(new SessionMessage
            {
                SessionId = session.Id,
                AuthorKind = ActorKind.Agent,
                AuthorName = AgentName,
                Text = error.Trim() is { Length: > 4000 } e ? e[..4000] : error.Trim(),
                CreatedAt = now,
            });

        var more = await db.SessionMessages.AnyAsync(m =>
            m.SessionId == sessionId && m.Id > session.HandledThroughMessageId && m.AuthorKind != ActorKind.Agent, ct);
        session.Status = failed ? AgentSessionStatus.Failed : more ? AgentSessionStatus.Queued : AgentSessionStatus.Idle;
        session.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// How full the agent's context is as the turn ended, and what the turn used,
    /// added to the session's totals. Left as it was when the worker does not say.
    /// </summary>
    public async Task ReportContext(Guid workerId, Guid sessionId, int? tokens, int? window, CancellationToken ct, TurnUsageInput? usage = null)
    {
        if (tokens is not > 0 && window is not > 0 && usage is null) return;
        var session = await db.AgentSessions.SingleOrDefaultAsync(s => s.Id == sessionId && s.WorkerId == workerId, ct);
        if (session is null) return;
        if (tokens is > 0) session.ContextTokens = tokens;
        if (window is > 0) session.ContextWindow = window;
        if (usage is not null)
        {
            session.UsageCalls += Math.Max(usage.Calls, 0);
            session.UsageInputTokens += Math.Max(usage.InputTokens, 0);
            session.UsageOutputTokens += Math.Max(usage.OutputTokens, 0);
            session.UsageCacheReadTokens += Math.Max(usage.CacheReadTokens, 0);
            session.UsageCacheWriteTokens += Math.Max(usage.CacheWriteTokens, 0);
            if (usage.PeakContextTokens is int peak && peak > (session.PeakContextTokens ?? 0)) session.PeakContextTokens = peak;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The agent names the session anew, when the work has moved on from what its title says.</summary>
    public async Task SetTitle(Guid workerId, Guid sessionId, string? title, CancellationToken ct)
    {
        var session = await RunningHere(workerId, sessionId, ct);
        session.Title = WorkspaceService.ValidTitle(title) ?? throw WorkspaceException.Invalid("title_required");
        session.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The agent reports that it considers the work done. It goes in the conversation for an orchestrator to read;
    /// the session's status stays as it is: only an orchestrator completes a session (WorkspaceService.CompleteSession).
    /// </summary>
    public async Task<long> ReportDone(Guid workerId, Guid sessionId, string? summary, CancellationToken ct)
    {
        var session = await RunningHere(workerId, sessionId, ct);
        var message = new SessionMessage
        {
            SessionId = session.Id,
            AuthorKind = ActorKind.Agent,
            AuthorName = AgentName,
            Text = DoneReportPrefix + Required(summary, DoneSummaryMaxLength, "summary"),
            CreatedAt = Now,
        };
        db.SessionMessages.Add(message);
        session.UpdatedAt = message.CreatedAt;
        await db.SaveChangesAsync(ct);
        return message.Id;
    }

    /* ------------------------------ integrations ------------------------------ */

    /// <summary>The integrations this worker is to carry out; null for a daemon that cannot.</summary>
    public async Task<List<IntegrationJobDto>?> Integrations(Guid workerId, IReadOnlyCollection<string>? features, CancellationToken ct)
    {
        if (features?.Contains(IntegrationsFeature) != true) return null;
        var pending = await (
                from i in db.SessionIntegrations
                where i.WorkerId == workerId && i.State == IntegrationState.Pending
                join s in db.AgentSessions on i.SessionId equals s.Id
                join c in db.Checkouts on s.CheckoutId equals c.Id
                select new { i.Id, i.SessionId, i.Target, s.ProjectId, s.Title, c.Path, c.Branch })
            .AsNoTracking().ToListAsync(ct);
        if (pending.Count == 0) return [];

        var projectIds = pending.Select(p => p.ProjectId).Distinct().ToList();
        var repositories = (await db.Repositories.AsNoTracking().Where(r => projectIds.Contains(r.ProjectId)).ToListAsync(ct))
            .ToLookup(r => r.ProjectId);
        return pending.Select(p => new IntegrationJobDto(
                p.Id, p.SessionId, p.Path, p.Branch, p.Target,
                $"Merge {p.Branch} into {p.Target}: {p.Title}",
                repositories[p.ProjectId].OrderBy(r => r.Name).Select(r => new RepositoryDto(r.Id, r.Name, r.Url)).ToList()))
            .ToList();
    }

    /// <summary>
    /// How the worker carried out an integration, per repository. On a conflict, when the orchestrator asked
    /// for it, the session's agent is asked to resolve it in its own branch, in the orchestrator's name: an idle
    /// or failed session is queued for it. A completed session is not asked: it takes no messages. Whatever the
    /// agent does, nothing is integrated until the orchestrator asks again.
    /// </summary>
    public async Task ReportIntegration(Guid workerId, Guid integrationId, IReadOnlyList<IntegrationRepositoryInput>? repositories, CancellationToken ct)
    {
        var integration = await db.SessionIntegrations.SingleOrDefaultAsync(i =>
                i.Id == integrationId && i.WorkerId == workerId && i.State == IntegrationState.Pending, ct)
            ?? throw WorkspaceException.Conflict("not_pending_here");
        var session = await db.AgentSessions.SingleAsync(s => s.Id == integration.SessionId, ct);
        var names = await db.Repositories.Where(r => r.ProjectId == session.ProjectId).ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        if (repositories is null || repositories.Count > names.Count || repositories.Any(r => !names.ContainsKey(r.Id)))
            throw WorkspaceException.Invalid("repositories_invalid");

        var results = repositories.Select(r => new IntegrationRepositoryDto(
                r.Id,
                names[r.Id],
                r.State,
                Cut(r.SessionCommit, Workspace.Integrations.CommitMaxLength),
                Cut(r.TargetCommit, Workspace.Integrations.CommitMaxLength),
                r.Files?.Take(Workspace.Integrations.MaxFiles).Select(f => Cut(f, Workspace.Integrations.FileMaxLength)!).ToList(),
                Cut(r.Error, Workspace.Integrations.ErrorMaxLength)))
            .ToList();
        var now = Now;
        integration.Repositories = Workspace.Integrations.Serialize(results);
        integration.State = Workspace.Integrations.Overall(results);
        integration.FinishedAt = now;

        if (integration.State == IntegrationState.Conflict && integration.AskAgentOnConflict && session.Status != AgentSessionStatus.Completed)
        {
            db.SessionMessages.Add(new SessionMessage
            {
                SessionId = session.Id,
                AuthorKind = ActorKind.Ai,
                AuthorUserId = integration.RequestedByUserId,
                AuthorName = integration.RequestedByClient,
                Text = Workspace.Integrations.ConflictMessage(integration.Target, results),
                CreatedAt = now,
            });
            if (session.Status is AgentSessionStatus.Idle or AgentSessionStatus.Failed)
                session.Status = AgentSessionStatus.Queued;
            session.UpdatedAt = now;
            integration.AgentAsked = true;
        }
        audit.Add(AuditTypes.SessionIntegrationReported, integration.RequestedByUserId,
            detail: $"session={session.Id} target={integration.Target} integration={integration.Id} state={integration.State}");
        await db.SaveChangesAsync(ct);
    }

    private static string? Cut(string? value, int max) => value is { Length: > 0 } && value.Length > max ? value[..max] : value;

    /* ------------------------ the project's environment ------------------------ */

    /// <summary>What the worker is to run of the projects' environments, and what it reported of them.</summary>
    public async Task<List<EnvironmentSpecDto>> Environments(Guid workerId, IReadOnlyList<EnvironmentReportInput>? reported, CancellationToken ct)
    {
        await environments.Reported(workerId, reported, ct);
        var owner = await db.Workers.Where(w => w.Id == workerId).Select(w => w.OwnerUserId).SingleAsync(ct);
        return await environments.SpecsFor(workerId, owner, ct);
    }

    /// <summary>
    /// The session's agent adds a process to its project's environment, or
    /// changes it. Without a worker yet, the environment runs on this one.
    /// </summary>
    public async Task<EnvironmentHostDto> SetEnvironmentProcess(Guid workerId, Guid sessionId, string? name, string? command, string? directory,
        CancellationToken ct)
    {
        var session = await RunningHere(workerId, sessionId, ct);
        var environment = await environments.Load(session.ProjectId, ct);
        if (environment.WorkerId is null)
        {
            environment.WorkerId = workerId;
            environments.Changed(environment);
        }
        await environments.SetProcess(session.ProjectId, null, name, command, directory, ct);
        await db.SaveChangesAsync(ct);
        return await Host(workerId, environment, ct);
    }

    /// <summary>
    /// The session's agent has the environment run <paramref name="ref"/> in
    /// every repository; without one, the session's own branch. Without a
    /// worker yet, the environment runs on this one.
    /// </summary>
    public async Task<EnvironmentHostDto> RunInEnvironment(Guid workerId, Guid sessionId, string? @ref, CancellationToken ct)
    {
        var session = await RunningHere(workerId, sessionId, ct);
        var target = EnvironmentStore.ValidRef(@ref)
            ?? await db.Checkouts.Where(c => c.Id == session.CheckoutId).Select(c => c.Branch).SingleOrDefaultAsync(ct)
            ?? throw WorkspaceException.Conflict("session_has_no_branch");
        var environment = await environments.Load(session.ProjectId, ct);
        environment.WorkerId ??= workerId;
        await environments.SetRef(session.ProjectId, target, null, ct);
        return await Host(workerId, environment, ct);
    }

    private async Task<EnvironmentHostDto> Host(Guid workerId, ProjectEnvironment environment, CancellationToken ct)
    {
        var name = await db.Workers.Where(w => w.Id == environment.WorkerId).Select(w => w.Name).SingleOrDefaultAsync(ct);
        return new EnvironmentHostDto(environment.WorkerId == workerId, name, environment.Generation);
    }

    private async Task<AgentSession> RunningHere(Guid workerId, Guid sessionId, CancellationToken ct) =>
        await db.AgentSessions.SingleOrDefaultAsync(s =>
            s.Id == sessionId && s.WorkerId == workerId && s.Status == AgentSessionStatus.Running, ct)
        ?? throw WorkspaceException.Conflict("not_running_here");

    private static string Required(string? raw, int max, string what)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0 || value.Length > max) throw WorkspaceException.Invalid($"{what}_invalid");
        return value;
    }

    private static List<string> ValidSteps(IReadOnlyList<string>? steps)
    {
        if (steps is null) return [];
        if (steps.Count > MaxSteps) throw WorkspaceException.Invalid("too_many_steps");
        return steps.Select(s => s.Trim()).Where(s => s.Length > 0)
            .Select(s => s.Length > StepMaxLength ? s[..(StepMaxLength - 1)] + "…" : s).ToList();
    }
}
