using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Workspace;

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

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Repository> Repositories => Set<Repository>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<ProjectWorker> ProjectWorkers => Set<ProjectWorker>();
    public DbSet<ProjectWorkerUser> ProjectWorkerUsers => Set<ProjectWorkerUser>();
    public DbSet<Worker> Workers => Set<Worker>();
    public DbSet<WorkerPairing> WorkerPairings => Set<WorkerPairing>();
    public DbSet<Checkout> Checkouts => Set<Checkout>();
    public DbSet<AgentSession> AgentSessions => Set<AgentSession>();
    public DbSet<SessionMessage> SessionMessages => Set<SessionMessage>();
    public DbSet<Goal> Goals => Set<Goal>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<AttachmentContent> AttachmentContents => Set<AttachmentContent>();
    public DbSet<SessionTranscriptFile> SessionTranscriptFiles => Set<SessionTranscriptFile>();
    public DbSet<ProjectEnvironment> ProjectEnvironments => Set<ProjectEnvironment>();
    public DbSet<EnvironmentProcess> EnvironmentProcesses => Set<EnvironmentProcess>();
    public DbSet<SessionIntegration> SessionIntegrations => Set<SessionIntegration>();
    public DbSet<TelemetryEvent> TelemetryEvents => Set<TelemetryEvent>();
    public DbSet<SessionTurn> SessionTurns => Set<SessionTurn>();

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

        b.Entity<Project>(e =>
        {
            e.Property(p => p.Name).HasMaxLength(Project.NameMaxLength);
            e.HasIndex(p => p.OwnerUserId);
            e.HasMany(p => p.Repositories).WithOne().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Cascade);
            // Users are blocked, never deleted.
            e.HasOne<User>().WithMany().HasForeignKey(p => p.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ProjectMember>(e =>
        {
            e.HasKey(m => new { m.ProjectId, m.UserId });
            e.HasIndex(m => m.UserId);
            e.HasOne<Project>().WithMany(p => p.Members).HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ProjectWorker>(e =>
        {
            e.HasKey(w => new { w.ProjectId, w.WorkerId });
            e.HasIndex(w => w.WorkerId);
            e.HasOne<Project>().WithMany(p => p.WorkerShares).HasForeignKey(w => w.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Worker>().WithMany().HasForeignKey(w => w.WorkerId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(w => w.Users).WithOne().HasForeignKey(u => new { u.ProjectId, u.WorkerId }).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectWorkerUser>(e =>
        {
            e.HasKey(u => new { u.ProjectId, u.WorkerId, u.UserId });
            e.HasIndex(u => u.UserId);
            e.HasOne<User>().WithMany().HasForeignKey(u => u.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Repository>(e =>
        {
            e.Property(r => r.Name).HasMaxLength(Repository.NameMaxLength);
            e.Property(r => r.Url).HasMaxLength(Repository.UrlMaxLength);
            e.Property(r => r.EnvironmentRef).HasMaxLength(Checkout.BranchMaxLength);
            e.HasIndex(r => r.ProjectId);
        });

        b.Entity<ProjectEnvironment>(e =>
        {
            e.HasKey(x => x.ProjectId);
            e.Property(x => x.LastError).HasMaxLength(ProjectEnvironment.ErrorMaxLength);
            e.HasIndex(x => x.WorkerId);
            e.HasOne<Project>().WithOne().HasForeignKey<ProjectEnvironment>(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            // A worker that goes leaves the environment without a place to run.
            e.HasOne<Worker>().WithMany().HasForeignKey(x => x.WorkerId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(x => x.Processes).WithOne().HasForeignKey(p => p.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<EnvironmentProcess>(e =>
        {
            e.Property(p => p.Name).HasMaxLength(EnvironmentProcess.NameMaxLength);
            e.Property(p => p.Command).HasMaxLength(EnvironmentProcess.CommandMaxLength);
            e.Property(p => p.Directory).HasMaxLength(EnvironmentProcess.DirectoryMaxLength);
            e.HasIndex(p => p.ProjectId);
        });

        b.Entity<SessionIntegration>(e =>
        {
            e.Property(i => i.Target).HasMaxLength(SessionIntegration.TargetMaxLength);
            e.Property(i => i.State).HasConversion<string>().HasMaxLength(16);
            e.Property(i => i.RequestedByClient).HasMaxLength(McpClient.NameMaxLength);
            e.Property(i => i.Error).HasMaxLength(SessionIntegration.ErrorMaxLength);
            e.HasIndex(i => i.SessionId);
            // One pending integration per session, also when two are asked for at once.
            e.HasIndex(i => i.SessionId, "IX_SessionIntegrations_Pending").IsUnique().HasFilter("\"State\" = 'Pending'");
            e.HasIndex(i => new { i.WorkerId, i.State });
            e.HasOne<AgentSession>().WithMany().HasForeignKey(i => i.SessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Worker>().WithMany().HasForeignKey(i => i.WorkerId).OnDelete(DeleteBehavior.Cascade);
            // Users are blocked, never deleted.
            e.HasOne<User>().WithMany().HasForeignKey(i => i.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<TelemetryEvent>(e =>
        {
            e.Property(t => t.DedupKey).HasMaxLength(64);
            e.Property(t => t.Name).HasMaxLength(TelemetryEvent.NameMaxLength);
            e.Property(t => t.AgentSessionId).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.PromptId).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.RequestId).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.ClientRequestId).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.AgentId).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.ParentAgentId).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.ClaudeCodeVersion).HasMaxLength(TelemetryEvent.NameMaxLength);
            e.Property(t => t.Model).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.QuerySource).HasMaxLength(TelemetryEvent.NameMaxLength);
            e.Property(t => t.Speed).HasMaxLength(TelemetryEvent.NameMaxLength);
            e.Property(t => t.Effort).HasMaxLength(TelemetryEvent.NameMaxLength);
            e.Property(t => t.ToolName).HasMaxLength(TelemetryEvent.IdMaxLength);
            e.Property(t => t.Error).HasMaxLength(TelemetryEvent.ErrorMaxLength);
            e.Property(t => t.ReportedCostUsd).HasPrecision(18, 9);
            e.HasIndex(t => t.DedupKey).IsUnique();
            e.HasIndex(t => new { t.SessionId, t.Turn });
            e.HasIndex(t => t.At);
        });

        // No foreign keys: a turn stays when its session is deleted, as its telemetry does.
        b.Entity<SessionTurn>(e =>
        {
            e.HasIndex(t => new { t.SessionId, t.Turn });
            e.HasIndex(t => t.EndedAt);
        });

        b.Entity<WorkerPairing>(e =>
        {
            e.HasKey(p => p.DeviceCodeHash);
            e.Property(p => p.DeviceCodeHash).HasMaxLength(32);
            e.Property(p => p.UserCode).HasMaxLength(WorkerPairing.UserCodeLength);
            e.Property(p => p.WorkerName).HasMaxLength(Worker.NameMaxLength);
            e.Property(p => p.PendingToken).HasMaxLength(100);
            e.HasIndex(p => p.UserCode).IsUnique();
            e.HasOne<Worker>().WithMany().HasForeignKey(p => p.WorkerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Worker>(e =>
        {
            e.Property(w => w.Name).HasMaxLength(Worker.NameMaxLength);
            e.Property(w => w.TokenHash).HasMaxLength(32);
            e.Property(w => w.DaemonVersion).HasMaxLength(Worker.DaemonVersionMaxLength);
            e.HasIndex(w => w.TokenHash).IsUnique();
            e.HasIndex(w => w.OwnerUserId);
            e.HasOne<User>().WithMany().HasForeignKey(w => w.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Checkout>(e =>
        {
            e.Property(c => c.Branch).HasMaxLength(Checkout.BranchMaxLength);
            e.Property(c => c.Path).HasMaxLength(Checkout.PathMaxLength);
            e.HasIndex(c => c.ProjectId);
            e.HasIndex(c => c.WorkerId);
            e.HasOne<Project>().WithMany().HasForeignKey(c => c.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Worker>().WithMany().HasForeignKey(c => c.WorkerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<AgentSession>(e =>
        {
            e.Property(s => s.Title).HasMaxLength(AgentSession.TitleMaxLength);
            e.Property(s => s.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(s => s.WaitKind).HasConversion<string>().HasMaxLength(16);
            e.Property(s => s.WaitText).HasMaxLength(AgentSession.WaitTextMaxLength);
            e.Property(s => s.StartedByClient).HasMaxLength(McpClient.NameMaxLength);
            e.Property(s => s.AgentSessionId).HasMaxLength(200);
            e.Property(s => s.Model).HasMaxLength(AgentModels.IdMaxLength);
            e.Property(s => s.Effort).HasMaxLength(AgentModels.EffortMaxLength);
            e.HasIndex(s => s.Status);
            // A worker that goes leaves its sessions, to be taken up by another.
            e.HasOne<Worker>().WithMany().HasForeignKey(s => s.WorkerId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(s => s.ProjectId);
            e.HasIndex(s => s.UpdatedAt);
            e.HasOne<Project>().WithMany().HasForeignKey(s => s.ProjectId).OnDelete(DeleteBehavior.Cascade);
            // A checkout that goes leaves its sessions, without a place to run.
            e.HasOne<Checkout>().WithMany().HasForeignKey(s => s.CheckoutId).OnDelete(DeleteBehavior.SetNull);
            // Users are blocked, never deleted.
            e.HasOne<User>().WithMany().HasForeignKey(s => s.StartedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(s => s.Messages).WithOne().HasForeignKey(m => m.SessionId).OnDelete(DeleteBehavior.Cascade);
            // A goal that goes leaves its sessions, without a goal.
            e.HasIndex(s => s.GoalId);
            e.HasOne<Goal>().WithMany().HasForeignKey(s => s.GoalId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<Goal>(e =>
        {
            e.Property(g => g.Title).HasMaxLength(Goal.TitleMaxLength);
            e.Property(g => g.Description).HasMaxLength(Goal.DescriptionMaxLength);
            e.Property(g => g.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(g => g.CreatedByClient).HasMaxLength(McpClient.NameMaxLength);
            e.HasIndex(g => g.ProjectId);
            e.HasOne<Project>().WithMany().HasForeignKey(g => g.ProjectId).OnDelete(DeleteBehavior.Cascade);
            // Users are blocked, never deleted.
            e.HasOne<User>().WithMany().HasForeignKey(g => g.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<SessionMessage>(e =>
        {
            e.Property(m => m.AuthorKind).HasConversion<string>().HasMaxLength(16);
            e.Property(m => m.AuthorName).HasMaxLength(SessionMessage.AgentNameMaxLength);
            e.Property(m => m.Text).HasMaxLength(SessionMessage.TextMaxLength);
            e.HasIndex(m => new { m.SessionId, m.Id });
            e.HasOne<User>().WithMany().HasForeignKey(m => m.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(m => m.Attachments).WithOne().HasForeignKey(a => a.MessageId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Attachment>(e =>
        {
            e.Property(a => a.Name).HasMaxLength(Attachment.NameMaxLength);
            e.Property(a => a.ContentType).HasMaxLength(Attachment.ContentTypeMaxLength);
            e.Property(a => a.UploadedByClient).HasMaxLength(McpClient.NameMaxLength);
            e.Property(a => a.Sha256).HasMaxLength(32);
            e.Property(a => a.BlobKey).HasMaxLength(BlobKeyMaxLength);
            e.HasIndex(a => a.MessageId);
            e.HasIndex(a => new { a.UploadedByUserId, a.MessageId });
            // Gone with the project, and with the session (its messages take theirs along).
            e.HasOne<Project>().WithMany().HasForeignKey(a => a.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AgentSession>().WithMany().HasForeignKey(a => a.SessionId).OnDelete(DeleteBehavior.Cascade);
            // Users are blocked, never deleted.
            e.HasOne<User>().WithMany().HasForeignKey(a => a.UploadedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AttachmentContent>(e =>
        {
            e.HasKey(c => c.AttachmentId);
            e.HasOne<Attachment>().WithOne().HasForeignKey<AttachmentContent>(c => c.AttachmentId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SessionTranscriptFile>(e =>
        {
            e.Property(f => f.AgentSessionId).HasMaxLength(Transcripts.AgentSessionIdMaxLength);
            e.Property(f => f.Path).HasMaxLength(SessionTranscriptFile.PathMaxLength);
            e.Property(f => f.Sha256).HasMaxLength(32);
            e.Property(f => f.BlobKey).HasMaxLength(BlobKeyMaxLength);
            e.HasIndex(f => new { f.SessionId, f.AgentSessionId, f.Path }).IsUnique();
            // Gone with the session. Its objects stay in the store: nothing deletes there.
            e.HasOne<AgentSession>().WithMany().HasForeignKey(f => f.SessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Worker>().WithMany().HasForeignKey(f => f.WorkerId).OnDelete(DeleteBehavior.SetNull);
        });
    }

    public const int BlobKeyMaxLength = 500;
}
