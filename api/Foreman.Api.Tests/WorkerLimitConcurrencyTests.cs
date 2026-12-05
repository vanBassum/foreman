using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>
/// Polls that come in at the same moment, each on its own connection to one
/// database file, as requests to more than one API instance would: a worker's
/// limit holds, and no session runs on two workers.
/// </summary>
public sealed class WorkerLimitConcurrencyTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"foreman-test-{Guid.NewGuid():N}.db");
    private readonly Guid _owner = Guid.CreateVersion7();
    private readonly Guid _project = Guid.CreateVersion7();

    public WorkerLimitConcurrencyTests()
    {
        using var db = Context();
        db.Database.EnsureCreated();
        // Readers beside a writer, as in PostgreSQL: only writes wait for each other.
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        db.Users.Add(new User { Id = _owner, Email = "ann@example.com", NormalizedEmail = "ann@example.com", CreatedAt = DateTime.UtcNow });
        db.Projects.Add(new Project { Id = _project, OwnerUserId = _owner, Name = "Foreman", CreatedAt = DateTime.UtcNow });
        db.SaveChanges();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" }) File.Delete(file);
    }

    private readonly Watch _watch = new();

    private ForemanDbContext Context() =>
        new(new DbContextOptionsBuilder<ForemanDbContext>()
            .UseSqlite($"Data Source={_path};Default Timeout=60")
            .AddInterceptors(_watch)
            .Options);

    /// <summary>
    /// Holds a poll up after it counted what runs, before it takes sessions
    /// (without a lock, every other poll would count the same free places
    /// then), and after each session taken notes the most that ran on one
    /// worker. Noted at once: a later poll that queues sessions again (as it
    /// does with any it is not told run) would hide it in the end state.
    /// </summary>
    private sealed class Watch : DbCommandInterceptor
    {
        private int _most;
        public int MostRunning => _most;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("COUNT(*)", StringComparison.OrdinalIgnoreCase)) await Task.Delay(100, ct);
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken ct = default)
        {
            if (result > 0 && command.CommandText.Contains("UPDATE \"AgentSessions\"", StringComparison.Ordinal))
            {
                // On the poll's own connection and transaction: what it sees now, its own claims included.
                await using var count = command.Connection!.CreateCommand();
                count.Transaction = command.Transaction;
                count.CommandText = "SELECT COALESCE(MAX(n), 0) FROM (SELECT COUNT(*) AS n FROM AgentSessions WHERE Status = 'Running' GROUP BY WorkerId)";
                var running = Convert.ToInt32(await count.ExecuteScalarAsync(ct));
                int seen;
                do seen = _most; while (running > seen && Interlocked.CompareExchange(ref _most, running, seen) != seen);
            }
            return result;
        }
    }

    private Guid AddWorker(int? maxSessions)
    {
        using var db = Context();
        var worker = new Worker
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _owner,
            Name = "dev",
            CreatedAt = DateTime.UtcNow,
            TokenHash = RandomNumberGenerator.GetBytes(32),
            MaxSessions = maxSessions,
        };
        db.Workers.Add(worker);
        db.SaveChanges();
        return worker.Id;
    }

    private void Queue(int count)
    {
        using var db = Context();
        for (var i = 0; i < count; i++)
            db.AgentSessions.Add(new AgentSession
            {
                Id = Guid.CreateVersion7(),
                ProjectId = _project,
                Title = $"Task {i}",
                Status = AgentSessionStatus.Queued,
                StartedByUserId = _owner,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow.AddSeconds(i),
            });
        db.SaveChanges();
    }

    /// <summary>A poll as the endpoint makes it, on a connection of its own; the daemon reports nothing running and asks for the most.</summary>
    private async Task<PollResultDto> Poll(Guid workerId)
    {
        await using var db = Context();
        var audit = new AuditLog(db, new HttpContextAccessor(), TimeProvider.System, NullLogger<AuditLog>.Instance);
        var environments = new EnvironmentStore(db, TimeProvider.System, new WorkerEnvironments(TimeProvider.System));
        return await new WorkerService(db, TimeProvider.System, audit, environments, new WorkerSlots(TimeProvider.System)).Poll(workerId, WorkerService.MaxCapacity, [], CancellationToken.None);
    }

    private async Task<List<AgentSession>> RunningOn(Guid workerId)
    {
        await using var db = Context();
        return await db.AgentSessions.Where(s => s.WorkerId == workerId && s.Status == AgentSessionStatus.Running).ToListAsync();
    }

    [Fact]
    public async Task Polls_of_one_worker_at_the_same_moment_take_no_more_than_its_limit()
    {
        var worker = AddWorker(maxSessions: 2);
        Queue(10);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Poll(worker))));

        Assert.All(results, r => Assert.True(r.Jobs.Count <= 2, $"{r.Jobs.Count} jobs"));
        Assert.Equal(2, _watch.MostRunning);
        Assert.Equal(2, (await RunningOn(worker)).Count);
    }

    [Fact]
    public async Task Workers_polling_at_the_same_moment_each_keep_their_limit_and_never_share_a_session()
    {
        var one = AddWorker(maxSessions: 2);
        var two = AddWorker(maxSessions: 2);
        Queue(10);

        var polls = Enumerable.Range(0, 6).SelectMany(_ => new[] { one, two })
            .Select(w => Task.Run(async () => (Worker: w, Result: await Poll(w))));
        var results = await Task.WhenAll(polls);

        Assert.Equal(2, _watch.MostRunning);
        Assert.Equal(2, (await RunningOn(one)).Count);
        Assert.Equal(2, (await RunningOn(two)).Count);
        var taken = results.GroupBy(r => r.Worker).Select(g => g.SelectMany(r => r.Result.Jobs.Select(j => j.SessionId)).ToHashSet()).ToList();
        Assert.Empty(taken[0].Intersect(taken[1]));
    }
}
