using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;

namespace Foreman.Api.Tests;

/// <summary>An in-memory SQLite database that lives as long as this object.</summary>
public sealed class TestDb : IDisposable
{
    public SqliteConnection Connection { get; } = new("DataSource=:memory:");

    public TestDb()
    {
        Connection.Open();
        using var db = CreateContext();
        db.Database.EnsureCreated();
    }

    public DbContextOptions<ForemanDbContext> Options =>
        new DbContextOptionsBuilder<ForemanDbContext>().UseSqlite(Connection).Options;

    public ForemanDbContext CreateContext() => new(Options);

    public void Dispose() => Connection.Dispose();
}
