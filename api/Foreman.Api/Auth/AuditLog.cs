using Foreman.Api.Data;

namespace Foreman.Api.Auth;

public static class AuditTypes
{
    public const string LoginSucceeded = "login_succeeded";
    public const string LoginDenied = "login_denied";
    public const string Logout = "logout";
    public const string UserCreated = "user_created";
    public const string UserDisabled = "user_disabled";
    public const string UserEnabled = "user_enabled";
    public const string AdminGranted = "admin_granted";
    public const string AdminRevoked = "admin_revoked";
    public const string AiConnected = "ai_connected";
    public const string AiRevoked = "ai_revoked";
    public const string WorkerPaired = "worker_paired";
    public const string WorkerRemoved = "worker_removed";
    public const string ProjectShared = "project_shared";
    public const string ProjectUnshared = "project_unshared";
    public const string WorkerShared = "worker_shared";
    public const string WorkerUnshared = "worker_unshared";
    public const string SessionCompleted = "session_completed";
    public const string SessionReopened = "session_reopened";
    public const string SessionIntegrationRequested = "session_integration_requested";
    public const string SessionIntegrationReported = "session_integration_reported";
}

/// <summary>
/// Adds audit rows to the current DbContext. The caller's SaveChanges stores
/// the row together with the change it describes.
/// </summary>
public sealed class AuditLog(ForemanDbContext db, IHttpContextAccessor http, TimeProvider clock, ILogger<AuditLog> logger)
{
    public void Add(string type, Guid? userId = null, string? email = null, string? detail = null)
    {
        email = email is { Length: > 320 } ? email[..320] : email;
        var ip = http.HttpContext?.Connection.RemoteIpAddress?.ToString();
        db.AuditEvents.Add(new AuditEvent
        {
            At = clock.GetUtcNow().UtcDateTime,
            Type = type,
            UserId = userId,
            Email = email,
            IpAddress = ip,
            Detail = detail is { Length: > 1000 } ? detail[..1000] : detail,
        });
        // The AuditEvents table is the record. In the log only a refused sign-in
        // stands out; everything else is Debug.
        var level = type == AuditTypes.LoginDenied ? LogLevel.Warning : LogLevel.Debug;
        logger.Log(level, "Audit {Type} user={UserId} email={Email} ip={Ip} {Detail}", type, userId, email, ip, detail);
    }
}
