using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Foreman.Api.Auth;
using Foreman.Api.Data;

namespace Foreman.Api.Tests;

public class AdmissionServiceTests : IDisposable
{
    private readonly TestDb _testDb = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly AuthSettings _settings = new() { PublicOrigin = "https://foreman.test", BootstrapAdminEmail = "Boot@Example.org" };

    public void Dispose() => _testDb.Dispose();

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private async Task<AdmissionResult> Admit(ExternalIdentity identity)
    {
        await using var db = _testDb.CreateContext();
        var audit = new AuditLog(db, new HttpContextAccessor(), _clock, NullLogger<AuditLog>.Instance);
        var service = new AdmissionService(db, audit, Options.Create(_settings), _clock);
        return await service.AdmitAsync(identity, CancellationToken.None);
    }

    private const string Issuer = "https://login.example.test/application/o/foreman/";

    private static ExternalIdentity Oidc(string subject, string? email, bool verified = true, string? name = "Iemand", string issuer = Issuer) =>
        new(issuer, subject, email, verified, name);

    private async Task<List<AuditEvent>> Audit()
    {
        await using var db = _testDb.CreateContext();
        return await db.AuditEvents.ToListAsync();
    }

    private async Task Disable(Guid userId)
    {
        await using var db = _testDb.CreateContext();
        (await db.Users.SingleAsync(u => u.Id == userId)).DisabledAt = Now;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task New_identity_becomes_a_regular_user_bound_to_issuer_and_subject()
    {
        var result = await Admit(Oidc("o-1", "Nieuw@Example.nl"));

        Assert.False(result.User?.IsAdmin);
        await using var db = _testDb.CreateContext();
        var login = await db.ExternalLogins.SingleAsync();
        Assert.Equal((Issuer, "o-1"), (login.Issuer, login.Subject));
        Assert.Contains(await Audit(), e => e.Type == AuditTypes.UserCreated && e.Detail!.Contains("admin=False"));
    }

    [Fact]
    public async Task Known_identity_signs_in_whatever_the_address_says_now()
    {
        var first = (await Admit(Oidc("o-1", "onderzoeker@example.nl"))).User!;

        var again = await Admit(Oidc("o-1", "renamed@elsewhere.org"));

        Assert.Equal(first.Id, again.User?.Id);
    }

    [Fact]
    public async Task Same_subject_from_another_issuer_is_another_identity()
    {
        Assert.NotNull((await Admit(Oidc("o-1", "a@example.nl"))).User);

        var other = await Admit(Oidc("o-1", "b@example.nl", issuer: "https://other.test/"));

        Assert.NotNull(other.User);
        await using var db = _testDb.CreateContext();
        Assert.Equal(2, await db.Users.CountAsync());
    }

    [Fact]
    public async Task Existing_address_is_never_linked_to_a_new_identity()
    {
        var first = (await Admit(Oidc("o-1", "onderzoeker@example.nl"))).User!;

        var other = await Admit(Oidc("o-2", "Onderzoeker@Example.nl"));

        Assert.Equal(DenialReasons.EmailInUse, other.DenialReason);
        await using var db = _testDb.CreateContext();
        Assert.Equal(first.Id, (await db.ExternalLogins.SingleAsync()).UserId);
    }

    [Fact]
    public async Task Unverified_address_is_refused()
    {
        var result = await Admit(Oidc("o-1", "onderzoeker@example.nl", verified: false));
        Assert.Equal(DenialReasons.EmailUnverified, result.DenialReason);
        var entry = Assert.Single(await Audit());
        Assert.Equal(AuditTypes.LoginDenied, entry.Type);
    }

    [Fact]
    public async Task Disabled_user_cannot_sign_in()
    {
        var user = (await Admit(Oidc("o-1", "onderzoeker@example.nl"))).User!;
        await Disable(user.Id);

        Assert.Equal(DenialReasons.AccountDisabled, (await Admit(Oidc("o-1", "onderzoeker@example.nl"))).DenialReason);
    }

    [Fact]
    public async Task Bootstrap_address_becomes_admin_while_no_admin_exists()
    {
        var result = await Admit(Oidc("o-boot", "boot@example.org"));
        Assert.True(result.User?.IsAdmin);
    }

    [Fact]
    public async Task Bootstrap_address_gives_no_admin_rights_once_an_admin_exists()
    {
        Assert.True((await Admit(Oidc("o-boot", "boot@example.org"))).User?.IsAdmin);

        // Another identity for the same address is not even admitted, let alone made admin.
        Assert.Equal(DenialReasons.EmailInUse, (await Admit(Oidc("o-other", "boot@example.org"))).DenialReason);
    }

    [Fact]
    public async Task Disabling_the_bootstrap_admin_does_not_reopen_the_bootstrap()
    {
        var admin = (await Admit(Oidc("o-boot", "boot@example.org"))).User!;
        await Disable(admin.Id);

        // No active admin is left, but the disabled user still owns the address.
        Assert.Equal(DenialReasons.EmailInUse, (await Admit(Oidc("o-other", "boot@example.org"))).DenialReason);
        Assert.False((await Admit(Oidc("o-3", "iemand@example.nl"))).User?.IsAdmin);
        Assert.Equal(DenialReasons.AccountDisabled, (await Admit(Oidc("o-boot", "boot@example.org"))).DenialReason);
    }

    [Fact]
    public async Task Bootstrap_requires_a_verified_address()
    {
        var result = await Admit(Oidc("o-boot", "boot@example.org", verified: false));
        Assert.Equal(DenialReasons.EmailUnverified, result.DenialReason);
    }

    [Fact]
    public void Identity_takes_the_issuer_the_token_was_validated_against()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "o-1", ClaimValueTypes.String, Issuer),
            new Claim("email", "a@example.nl", ClaimValueTypes.String, Issuer),
            new Claim("email_verified", "true", ClaimValueTypes.String, Issuer),
        ], "oidc"));

        var identity = ExternalIdentity.FromPrincipal(principal);

        Assert.Equal((Issuer, "o-1", "a@example.nl", true), (identity?.Issuer, identity?.Subject, identity?.Email, identity?.EmailVerified));
    }

    [Fact]
    public void Identity_without_an_issuer_is_refused()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "o-1")], "oidc"));
        Assert.Null(ExternalIdentity.FromPrincipal(principal));
    }
}
