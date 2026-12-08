using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Foreman.Api.Telemetry;

/// <summary>Which turn an agent's telemetry belongs to: Foreman says so when it hands the turn out, not the agent.</summary>
/// <param name="Turn">The last message the turn answers; the turns of a session go up.</param>
public sealed record TelemetryGrant(Guid SessionId, Guid WorkerId, long Turn);

/// <summary>
/// A token per turn, signed and time-limited (Data Protection). The daemon gives it to Claude Code as a
/// resource attribute, so every event it sends carries it, and the API takes session, worker and turn from
/// the token alone. An agent can only send events for its own turn.
/// </summary>
public sealed class TelemetryTokens(IDataProtectionProvider protection, TimeProvider clock, IOptions<TelemetrySettings> settings)
{
    /// <summary>Long enough for the longest turn, and for the collector to retry after an outage.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(3);

    private readonly ITimeLimitedDataProtector _protector =
        protection.CreateProtector("Foreman.Telemetry.Turn.v1").ToTimeLimitedDataProtector();

    /// <summary>The turn's telemetry for the daemon; null while Foreman has no <see cref="TelemetrySettings.LogsEndpoint"/>.</summary>
    public WorkerTelemetryDto? ForTurn(TelemetryGrant grant) =>
        settings.Value is { LogsEndpoint: { Length: > 0 } endpoint } s
            ? new WorkerTelemetryDto(endpoint, Issue(grant), string.IsNullOrWhiteSpace(s.CollectorToken) ? null : s.CollectorToken)
            : null;

    public string Issue(TelemetryGrant grant) =>
        _protector.Protect(JsonSerializer.Serialize(grant), clock.GetUtcNow() + Lifetime);

    public TelemetryGrant? Read(string token)
    {
        try
        {
            return JsonSerializer.Deserialize<TelemetryGrant>(_protector.Unprotect(token));
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}
