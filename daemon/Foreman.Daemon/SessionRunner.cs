using System.Text;

namespace Foreman.Daemon;

/// <summary>
/// One turn of a session: make sure its folder is there, hand the new messages
/// to Claude Code, pass on what it says and does, and report the turn over.
/// </summary>
public sealed class SessionRunner(DaemonOptions options, ForemanClient client, SessionFolders folders, SessionAttachments attachments,
    AgentToolServer tools, UsageMonitor usage, ILogger<SessionRunner> logger)
{
    private const int ErrorTailLength = 2000;

    public async Task Run(Job job, CancellationToken ct)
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

            var files = await attachments.Save(job, folder, ct);
            var (failed, error, transcript) = await RunClaude(job, folder, branch, files, ct);
            await client.Finish(job.SessionId, handled, transcript.SessionId ?? agentSessionId, failed, error, ct,
                transcript.ContextTokens, transcript.ContextWindow);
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

    private async Task<(bool Failed, string? Error, AgentTranscript Transcript)> RunClaude(Job job, string folder, string branch,
        IReadOnlyDictionary<long, IReadOnlyList<SavedAttachment>> files, CancellationToken ct)
    {
        var arguments = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--permission-mode", options.Claude.PermissionMode,
            "--append-system-prompt", Context(job, branch),
        };
        if (!string.IsNullOrWhiteSpace(options.Claude.Model)) arguments.AddRange(["--model", options.Claude.Model]);
        if (job.AgentSessionId is { } resume) arguments.AddRange(["--resume", resume]);
        // The session's long-running processes, through the daemon's own MCP server.
        using var turnTools = tools.Open(new AgentTurn(job.SessionId, job.Project, folder, token => folders.PrepareProject(job, token)));
        arguments.AddRange(["--mcp-config", turnTools.ConfigPath]);

        logger.LogInformation("Session {Session}: Claude Code in {Folder}", job.SessionId, folder);
        using var process = System.Diagnostics.Process.Start(Processes.StartInfo(options.Claude.Command, arguments, folder))
            ?? throw new InvalidOperationException($"Could not start {options.Claude.Command}.");
        using var kill = ct.Register(() => Processes.Kill(process));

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
            usage.Observe(transcript.TakeUsage());
        }
        await process.WaitForExitAsync(CancellationToken.None);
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
        return (failed, error, transcript);
    }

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
    internal static string Context(Job job, string branch)
    {
        var context = new StringBuilder()
            .Append($"You work in a Foreman session of the project \"{job.ProjectName}\". ")
            .Append("The person reads your replies in Foreman's web interface, not in a terminal, and cannot see your tool output. ");
        if (job.Repositories.Count > 0)
            context.Append("Your working folder holds the project's repositories, each in its own subfolder: ")
                .Append(string.Join(", ", job.Repositories.Select(r => r.Name + "/")))
                .Append($". Each is a git worktree on the branch {branch}, made for this session only.");
        else
            context.Append("The project has no repositories yet: your working folder is empty.");
        context.Append(" Start dev servers, APIs, tools and other long-running processes with the foreman MCP tools (start_process), never in the background yourself: ")
            .Append("they belong to the project and keep running after your turn, other sessions of the project see them too, ")
            .Append("and the person gets a link in Foreman to every localhost address a process prints, to open and test it. ")
            .Append("They run in the project's folder on the main branch, unless you pass folder \"session\" to try your own branch. ")
            .Append("Let a server listen on localhost and print its address; a localhost address in your reply also opens through Foreman.");
        if (job.Title is { Length: > 0 } title)
            context.Append($" The session's title is \"{title}\". When the work has clearly moved on from what it says (a quick question that grew into a feature, say), ")
                .Append("give the session a short new title with set_session_title.");
        return context.ToString();
    }
}
