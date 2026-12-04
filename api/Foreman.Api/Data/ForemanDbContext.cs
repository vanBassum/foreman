using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;

namespace Foreman.Api.Data;

public sealed class ForemanDbContext(DbContextOptions<ForemanDbContext> options)
    : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<User> Users => Set<User>();
    public DbSet<ExternalLogin> ExternalLogins => Set<ExternalLogin>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<McpClient> McpClients => Set<McpClient>();
    public DbSet<McpAuthorizationCode> McpAuthorizationCodes => Set<McpAuthorizationCode>();
    public DbSet<McpToken> McpTokens => Set<McpToken>();


    /// <summary>ASP.NET Core Data Protection keys (encrypt the session cookie). Shared by every API instance.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.Property(u => u.Email).HasMaxLength(320);
            e.Property(u => u.NormalizedEmail).HasMaxLength(320);
            e.Property(u => u.DisplayName).HasMaxLength(200);
            e.HasIndex(u => u.NormalizedEmail).IsUnique();
        });

        b.Entity<ExternalLogin>(e =>
        {
            e.Property(l => l.Issuer).HasMaxLength(ExternalIdentity.IssuerMaxLength);
            e.Property(l => l.Subject).HasMaxLength(ExternalIdentity.SubjectMaxLength);
            e.HasIndex(l => new { l.Issuer, l.Subject }).IsUnique();
            // One identity per issuer per user.
            e.HasIndex(l => new { l.UserId, l.Issuer }).IsUnique();
            e.HasOne(l => l.User).WithMany(u => u.Logins).HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<McpClient>(e =>
        {
            e.Property(c => c.Id).HasMaxLength(64);
            e.Property(c => c.Name).HasMaxLength(McpClient.NameMaxLength);
            e.Property(c => c.RedirectUris).HasMaxLength(12000);
        });

        b.Entity<McpAuthorizationCode>(e =>
        {
            e.HasKey(c => c.CodeHash);
            e.Property(c => c.CodeHash).HasMaxLength(32);
            e.Property(c => c.RedirectUri).HasMaxLength(2000);
            e.Property(c => c.CodeChallenge).HasMaxLength(64);
            e.HasOne<McpClient>().WithMany().HasForeignKey(c => c.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<McpToken>(e =>
        {
            e.Property(t => t.Name).HasMaxLength(McpClient.NameMaxLength);
            e.Property(t => t.TokenHash).HasMaxLength(32);
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.UserId);
            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<McpClient>().WithMany().HasForeignKey(t => t.ClientId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<UserSession>(e =>
        {
            e.HasKey(s => s.KeyHash);
            e.Property(s => s.KeyHash).HasMaxLength(32);
            e.Property(s => s.IpAddress).HasMaxLength(64);
            e.Property(s => s.UserAgent).HasMaxLength(512);
            e.Property(s => s.IdToken).HasMaxLength(DbTicketStore.IdTokenMaxLength);
            e.HasIndex(s => s.UserId);
            e.HasIndex(s => s.IdleExpiresAt);
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<AuditEvent>(e =>
        {
            e.Property(a => a.Type).HasMaxLength(64);
            e.Property(a => a.Email).HasMaxLength(320);
            e.Property(a => a.IpAddress).HasMaxLength(64);
            e.Property(a => a.Detail).HasMaxLength(1000);
            e.HasIndex(a => a.At);
            e.HasIndex(a => a.UserId);
        });

    }
}
