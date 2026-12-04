using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Mcp;

namespace Foreman.Api.Workers;

/// <summary>
/// "Authorization: Bearer foreman_w_…": a daemon's token from pairing. Only the
/// daemon's endpoints (/api/worker/…) take this scheme. The principal is the
/// worker's owner, rebuilt from the database on every request, with the worker
/// as an extra claim: a blocked owner's workers are out at once, and deleting a
/// worker revokes its token.
/// </summary>
public sealed class WorkerTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ForemanDbContext db,
    TimeProvider clock)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "WorkerToken";
    public const string Policy = "Worker";
    public const string WorkerIdClaim = "foreman:worker";
    public const string TokenPrefix = "foreman_w_";
    private const string BearerPrefix = "Bearer ";

    public static string NewToken() => TokenPrefix + McpSecrets.Random();

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();
        var token = header[BearerPrefix.Length..].Trim();
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
            return AuthenticateResult.NoResult();

        var hash = McpSecrets.Hash(token);
        var worker = await db.Workers.AsNoTracking()
            .Where(w => w.TokenHash == hash)
            .Select(w => new { w.Id, Owner = db.Users.Single(u => u.Id == w.OwnerUserId) })
            .SingleOrDefaultAsync(Context.RequestAborted);
        if (worker is null || worker.Owner.DisabledAt is not null)
            return AuthenticateResult.Fail("Unknown worker token.");

        // Every request is a sign of life.
        var now = clock.GetUtcNow().UtcDateTime;
        await db.Workers.Where(w => w.Id == worker.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.LastSeenAt, now), Context.RequestAborted);

        var principal = ForemanClaims.CreatePrincipal(worker.Owner, SchemeName);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(WorkerIdClaim, worker.Id.ToString()));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    public static Guid GetWorkerId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(WorkerIdClaim) ?? throw new InvalidOperationException("Not a worker."));
}
