using System.Text;

namespace Foreman.Daemon;

/// <summary>
/// One turn of a session: make sure its folder is there, hand the new messages
/// to Claude Code, pass on what it says and does, and report the turn over.
/// </summary>
public sealed class SessionRunner(DaemonOptions options, ForemanClient client, SessionFolders folders, SessionAttachments attachments,
    SessionTranscripts transcripts,
    AgentToolServer tools, FlashLoreAccess flashLore, UsageMonitor usage, ILogger<SessionRunner> logger)
{
    private const int ErrorTailLength = 2000;

    /// <param name="stop">Cancelled when someone stops the session in Foreman: the agent ends, and the turn finishes as stopped.</param>
    public async Task Run(Job job, CancellationToken ct, CancellationToken stop = default)
    {
        var handled = job.Messages.Count > 0 ? job.Messages.Max(m => m.Id) : 0;
        string? agentSessionId = job.AgentSessionId;
        try
        {
            var (folder, branch) = await folders.Prepare(job, ct);
            if (job.Checkout is null) await client.ReportCheckout(job.SessionId, folder, branch, ct);

            if (job.Messages.Count == 0)
            {
                await client.Finish(job.SessionId, handled, agentSessionId, failed: false, error: null, ct);
                return;
            }

            if (stop.IsCancellationRequested)
            {
                await client.Finish(job.SessionId, handled, agentSessionId, failed: false, error: null, ct, stopped: true);
                return;
            }

            var files = await attachments.Save(job, folder, ct);
            // Without the conversation here (it ran on another worker, or is gone), and none in Foreman: a new one.
            var resume = job.AgentSessionId is { } id && await transcripts.Restore(job.SessionId, id, folder, ct) ? id : null;
            var (failed, error, transcript, agentTime) = await RunClaude(job, folder, branch, files, resume, ct, stop);
            var stopped = stop.IsCancellationRequested;
            // Before the turn is reported over: after that, Foreman no longer takes the files from this worker.
            await transcripts.Keep(job.SessionId, transcript.SessionId ?? resume, folder, ct);
            await client.Finish(job.SessionId, handled, transcript.SessionId ?? agentSessionId, failed && !stopped, stopped ? null : error, ct,
                transcript.ContextTokens, ContextWindow(transcript.ContextWindow, job.ContextLimit), transcript.Usage, stopped,
                (long)agentTime.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The daemon stops. Foreman queues the session again when it is back.
            throw;
        }
        catch (UnpairedException)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Session {Session} failed", job.SessionId);
            await client.Finish(job.SessionId, handled, agentSessionId, failed: true, error: e.Message, CancellationToken.None);
        }
    }

    /// <returns>AgentTime: how long Claude Code ran, start to exit; the agent time of the turn, without preparing its folder.</returns>
    private async Task<(bool Failed, string? Error, AgentTranscript Transcript, TimeSpan AgentTime)> RunClaude(Job job, string folder, string branch,
        IReadOnlyDictionary<long, IReadOnlyList<SavedAttachment>> files, string? resume, CancellationToken ct,
        CancellationToken stop)
    {
        var arguments = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--permission-mode", options.Claude.PermissionMode,
            "--append-system-prompt", Context(job, branch, conversationLost: job.AgentSessionId is not null && resume is null),
        };
        // The session's model; the daemon's own setting only for a Foreman that does not send one.
        var model = !string.IsNullOrWhiteSpace(job.Model) ? job.Model : options.Claude.Model;
        if (!string.IsNullOrWhiteSpace(model)) arguments.AddRange(["--model", model]);
        // Wins over the effortLevel of the machine's Claude Code settings.
        if (!string.IsNullOrWhiteSpace(job.Effort)) arguments.AddRange(["--effort", job.Effort]);
        if (resume is not null) arguments.AddRange(["--resume", resume]);
        // The session's long-running processes, through the daemon's own MCP server, and FlashLore read only.
        var flashLoreGrant = await flashLore.ReadOnly(ct);
        using var turnTools = tools.Open(new AgentTurn(job.SessionId, job.Project, folder), flashLoreGrant);
        arguments.AddRange(McpArguments(turnTools.ConfigPath, flashLoreGrant));

        logger.LogInformation("Session {Session}: Claude Code in {Folder}", job.SessionId, folder);
        var startInfo = Processes.ClaudeStartInfo(options.Claude, arguments, folder);
        // Claude Code compacts the conversation before it grows past this; the variable wins over any settings file.
        if (job.ContextLimit is int limit and > 0) startInfo.Environment[AutoCompactWindowVariable] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (job.Telemetry is { } telemetry) ClaudeTelemetry.Apply(startInfo.Environment, telemetry);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // Whose limits the turn tells: the account it starts with, as long as that stays.
        var account = usage.Account();
        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {options.Claude.Command}.");
        using var kill = ct.Register(() => Processes.Kill(process));
        using var stopped = stop.Register(() => Processes.Kill(process));

        // The prompt goes in on stdin: no limit on its length, no quoting.
        await process.StandardInput.WriteAsync(Prompt(job, files));
        process.StandardInput.Close();

        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var transcript = new AgentTranscript(folder);
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            foreach (var message in transcript.Read(line))
                await Post(job.SessionId, message, transcript.ContextTokens, ct);
            // The worker's owner's subscription, not the session's: it goes to the owner alone, with the poll.
            usage.Observe(transcript.TakeUsage(), account);
        }
        await process.WaitForExitAsync(CancellationToken.None);
        var agentTime = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        usage.TurnEnded();
        ct.ThrowIfCancellationRequested();
        if (transcript.Flush() is { } last) await Post(job.SessionId, last, transcript.ContextTokens, ct);

        var failed = process.ExitCode != 0 || transcript.Failed == true;
        string? error = null;
        if (failed)
        {
            var stderr = (await errors).Trim();
            error = transcript.ResultText is { Length: > 0 } result ? result
                : stderr.Length > 0 ? stderr[^Math.Min(stderr.Length, ErrorTailLength)..]
                : $"Claude Code stopped with exit code {process.ExitCode}.";
        }
        return (failed, error, transcript, agentTime);
    }

    /// <summary>
    /// Only the servers of the turn's own configuration: the machine's Claude Code settings may hold
    /// others, such as FlashLore with a token that writes. FlashLore's tools that may write are left out
    /// besides; FlashLore itself refuses them to a read-only token anyway.
    /// </summary>
    internal static IReadOnlyList<string> McpArguments(string configPath, FlashLoreGrant? flashLore)
    {
        var arguments = new List<string> { "--strict-mcp-config", "--mcp-config", configPath };
        if (flashLore is { WriteTools.Count: > 0 })
            arguments.AddRange(["--disallowedTools", string.Join(',', flashLore.WriteTools.Select(t => $"mcp__{FlashLoreAccess.ServerName}__{t}"))]);
        return arguments;
    }

    internal const string AutoCompactWindowVariable = "CLAUDE_CODE_AUTO_COMPACT_WINDOW";

    /// <summary>
    /// The context the agent has: the model's window, as Claude Code reports it,
    /// or the session's limit when that is smaller (Claude Code keeps to it, but reports the model's).
    /// </summary>
    internal static int? ContextWindow(int? modelWindow, int? limit) =>
        limit is > 0 && (modelWindow is null || limit < modelWindow) ? limit : modelWindow;

    private Task Post(Guid sessionId, AgentMessage message, int? contextTokens, CancellationToken ct) =>
        client.AddMessage(sessionId, message.Text, message.Steps, ct, contextTokens);

    /// <summary>
    /// The new messages. One from the owner goes as it is; otherwise each says
    /// who wrote it. Under each, the files that came with it and where they are.
    /// </summary>
    internal static string Prompt(Job job, IReadOnlyDictionary<long, IReadOnlyList<SavedAttachment>>? files = null)
    {
        string Text(JobMessage message) =>
            files?.GetValueOrDefault(message.Id) is { Count: > 0 } saved
                ? $"{message.Text}\n\n{SessionAttachments.Describe(saved)}".TrimStart()
                : message.Text;
        if (job.Messages.Count == 1) return Text(job.Messages[0]);
        var prompt = new StringBuilder();
        foreach (var message in job.Messages)
            prompt.Append(message.From).Append(":\n").Append(Text(message)).Append("\n\n");
        return prompt.ToString().TrimEnd();
    }

    /// <summary>Where the agent is, for its system prompt.</summary>
    internal static string Context(Job job, string branch, bool conversationLost = false)
    {
        var context = new StringBuilder()
            .Append($"You work in a Foreman session of the project \"{job.ProjectName}\". ")
            .Append("The person reads your replies in Foreman's web interface, not in a terminal, and cannot see your tool output. ");
        if (job.Repositories.Count > 0)
            context.Append("Your working folder holds the project's repositories, each in its own subfolder: ")
                .Append(string.Join(", ", job.Repositories.Select(r => r.Name + "/")))
                .Append($". Each is a git worktree on the branch {branch}, made for this session only. ")
            .Append("Files git ignores (local settings such as appsettings.Development.json or .env) are not in it: when a server needs one, ")
            .Append("copy it from another folder of the project next to yours (../main or another session's), or ask the person; never make up secrets.");
        else
            context.Append("The project has no repositories yet: your working folder is empty.");
        context.Append(" The project has a development environment: its own folder (../main) where its apps run as processes, for the person to open and test, ")
            .Append("apart from the sessions. Start dev servers, APIs and other long-running processes with the foreman MCP tools (start_process), never in the background yourself: ")
            .Append("by default it adds the process to the environment, where it keeps running and starts again after every switch, ")
            .Append("and the person gets a link in Foreman to every localhost address it prints. ")
            .Append("To let the person try your work, commit it and call run_in_environment: the environment switches to your branch and restarts its processes, ")
            .Append("and goes back to what ran before if they fail. Pass folder \"session\" to start_process only for a quick test of your own, apart from the environment. ")
            .Append("Let a server listen on localhost and print its address; a localhost address in your reply also opens through Foreman. ")
            .Append("Each address opens on its own, one port per link, in the person's browser, often on another machine: ")
            .Append("localhost in their browser is not this machine. So a web UI must never call its API at http://localhost:<port>: ")
            .Append("let the UI's dev server proxy the API's path (Vite's server.proxy, say) and have the UI call it by a relative path, ")
            .Append("so everything goes through the UI's one address, without CORS.");
        if (job.Title is { Length: > 0 } title)
            context.Append($" The session's title is \"{title}\". When the work has clearly moved on from what it says (a quick question that grew into a feature, say), ")
                .Append("give the session a short new title with set_session_title.");
        if (conversationLost)
            context.Append(" This session had an earlier conversation that could not be restored on this worker: you start without it. ")
                .Append("Look at the repositories and their git history for what was done, and say so if the person refers to something you do not know.");
        return context.ToString();
    }
}
