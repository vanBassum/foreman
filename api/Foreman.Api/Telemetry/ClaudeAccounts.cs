using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Foreman.Api.Telemetry;

/// <summary>
/// Which Claude account, organization and quota pool something is of, as pseudonyms: null when not known.
/// <see cref="QuotaPool"/> is the seat, the account in that organization: the subscription limits Claude Code's
/// /usage reports are of. The same account in another organization is another pool; a plan or tier is no identity.
/// </summary>
public sealed record ClaudeIdentity(string? Account, string? Organization, string? QuotaPool)
{
    public static readonly ClaudeIdentity Unknown = new(null, null, null);
}

/// <summary>
/// Turns the account and organization ids Claude Code reports (user.account_uuid and organization.id, the ones in
/// its .claude.json) into stable pseudonyms, keyed with <see cref="TelemetrySettings.PseudonymKey"/>: the same account
/// gets the same pseudonym from every worker and standalone client, and nothing outside Foreman can turn one back.
/// Only ids as Claude Code writes them (UUIDs) count; anything else, or no key, is unknown. Never an e-mail address,
/// never a guess from a plan or tier.
/// </summary>
public sealed class ClaudeAccounts(IOptions<TelemetrySettings> settings)
{
    public const int MinKeyLength = 32;

    /// <summary>The account's pseudonym, as Foreman passes it on.</summary>
    public const string AccountAttribute = "foreman.account";
    public const string OrganizationAttribute = "foreman.organization";
    public const string QuotaPoolAttribute = "foreman.quota_pool";

    /// <summary>The raw ids, as the collector in front of Foreman lifts them from Claude Code's records; never passed on.</summary>
    public const string RawAccountAttribute = "foreman.claude_account_uuid";
    public const string RawOrganizationAttribute = "foreman.claude_organization_id";

    public ClaudeIdentity Of(string? accountUuid, string? organizationUuid)
    {
        if (settings.Value.PseudonymKey is not { Length: >= MinKeyLength } secret) return ClaudeIdentity.Unknown;
        var key = Encoding.UTF8.GetBytes(secret);
        var account = Id(accountUuid);
        var organization = Id(organizationUuid);
        return new ClaudeIdentity(
            account is null ? null : Pseudonym(key, "acct", "account", account),
            organization is null ? null : Pseudonym(key, "org", "organization", organization),
            account is null || organization is null ? null : Pseudonym(key, "pool", "quota-pool", $"{organization}/{account}"));
    }

    private static string? Id(string? value) =>
        Guid.TryParse(value?.Trim(), out var id) && id != Guid.Empty ? id.ToString("D") : null;

    private static string Pseudonym(byte[] key, string prefix, string purpose, string id) =>
        $"{prefix}-{Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"foreman/{purpose}/v1\n{id}")))[..20]}";
}
