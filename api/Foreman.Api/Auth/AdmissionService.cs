using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Data;

namespace Foreman.Api.Auth;

public static class DenialReasons
{
    public const string EmailUnverified = "email_unverified";
    public const string AccountDisabled = "account_disabled";
    /// <summary>A user with this address exists, bound to another identity. Never linked automatically.</summary>
    public const string EmailInUse = "email_in_use";
    public const string Conflict = "conflict";
}

public sealed record AdmissionResult(User? User, string? DenialReason)
{
    public static AdmissionResult Admitted(User user) => new(user, null);
    public static AdmissionResult Denied(string reason) => new(null, reason);
}

/// <summary>
/// Decides who an identity is in Foreman. The provider (Authentik) has already
/// decided that this person may open Foreman at all; Foreman decides what they may
/// do in it.
/// <list type="number">
/// <item>A known identity (issuer + subject) signs in as its user, unless the user is disabled.</item>
/// <item>Otherwise a new user is created, which needs a verified address that no user has yet:
/// an existing user is never linked to a new identity by address.</item>
/// <item>A new user is a regular user, or an admin when the address is the bootstrap address
/// and no active admin exists.</item>
/// </list>
/// Every outcome is audited.
/// </summary>
public sealed class AdmissionService(
    ForemanDbContext db,
    AuditLog audit,
    IOptions<AuthSettings> settings,
    TimeProvider clock)
{
    public async Task<AdmissionResult> AdmitAsync(ExternalIdentity identity, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var displayName = Truncate(identity.DisplayName, 200);

        var login = await db.ExternalLogins
            .Include(l => l.User)
            .SingleOrDefaultAsync(l => l.Issuer == identity.Issuer && l.Subject == identity.Subject, ct);

        if (login is not null)
        {
            var known = login.User;
            if (known.DisabledAt is not null)
                return await DenyAsync(DenialReasons.AccountDisabled, identity, known.Id, ct);

            known.LastLoginAt = now;
            if (displayName is not null) known.DisplayName = displayName;
            audit.Add(AuditTypes.LoginSucceeded, known.Id, known.Email, $"issuer={identity.Issuer}");
            await db.SaveChangesAsync(ct);
            return AdmissionResult.Admitted(known);
        }

        if (string.IsNullOrWhiteSpace(identity.Email) || !identity.EmailVerified || !EmailAddress.IsValid(identity.Email))
            return await DenyAsync(DenialReasons.EmailUnverified, identity, null, ct);

        var email = identity.Email.Trim();
        var normalized = EmailAddress.Normalize(email);

        var existing = await db.Users.Where(u => u.NormalizedEmail == normalized).Select(u => (Guid?)u.Id).SingleOrDefaultAsync(ct);
        if (existing is not null)
            return await DenyAsync(DenialReasons.EmailInUse, identity, existing, ct);

        var isAdmin = IsBootstrapAdmin(normalized) && !await db.Users.AnyAsync(u => u.IsAdmin && u.DisabledAt == null, ct);
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            Email = email,
            NormalizedEmail = normalized,
            DisplayName = displayName,
            IsAdmin = isAdmin,
            CreatedAt = now,
            LastLoginAt = now,
        };
        user.Logins.Add(new ExternalLogin
        {
            Id = Guid.CreateVersion7(),
            Issuer = identity.Issuer,
            Subject = identity.Subject,
            CreatedAt = now,
        });
        db.Users.Add(user);

        audit.Add(AuditTypes.UserCreated, user.Id, user.Email, $"via={(isAdmin ? "bootstrap" : "provider")} admin={isAdmin} issuer={identity.Issuer}");
        audit.Add(AuditTypes.LoginSucceeded, user.Id, user.Email, $"issuer={identity.Issuer}");

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A simultaneous first sign-in with the same address or identity won the race.
            db.ChangeTracker.Clear();
            return await DenyAsync(DenialReasons.Conflict, identity, null, ct);
        }

        return AdmissionResult.Admitted(user);
    }

    private bool IsBootstrapAdmin(string normalizedEmail)
    {
        var configured = settings.Value.BootstrapAdminEmail;
        return !string.IsNullOrWhiteSpace(configured) && EmailAddress.Normalize(configured) == normalizedEmail;
    }

    private async Task<AdmissionResult> DenyAsync(string reason, ExternalIdentity identity, Guid? userId, CancellationToken ct)
    {
        audit.Add(AuditTypes.LoginDenied, userId, Truncate(identity.Email, 320), $"reason={reason} issuer={identity.Issuer}");
        await db.SaveChangesAsync(ct);
        return AdmissionResult.Denied(reason);
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return value.Length > max ? value[..max] : value;
    }
}
