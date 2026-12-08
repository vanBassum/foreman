using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Foreman.Api.Telemetry;

/// <summary>Which turn an agent's telemetry belongs to: Foreman says so when it hands the turn out, not the agent.</summary>
/// <param name="Turn">The last message the turn answers; the turns of a session go up.</param>
public sealed record TelemetryGrant(Guid SessionId, Guid WorkerId, long Turn);

/// <summary>
/// A token per turn, signed and time-limited (Data Protection). The daemon gives it to Claude Code as a
/// resource attribute, so every event it sends carries it, and the API takes session, worker and turn from
/// the token alone. An agent can only send events for its own turn.
/// Claude Code drops all of OTEL_RESOURCE_ATTRIBUTES when one value is longer than
/// <see cref="MaxLength"/> characters, so the grant is protected as fixed-size bytes, not as JSON.
/// </summary>
public sealed class TelemetryTokens(IDataProtectionProvider protection, TimeProvider clock, IOptions<TelemetrySettings> settings)
{
    /// <summary>Long enough for the longest turn, and for the collector to retry after an outage.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(3);

    /// <summary>The longest resource attribute value the OpenTelemetry SDK in Claude Code accepts.</summary>
    public const int MaxLength = 255;

    private const int GrantSize = 16 + 16 + 8;

    private readonly ITimeLimitedDataProtector _protector =
        protection.CreateProtector("Foreman.Telemetry.Turn.v2").ToTimeLimitedDataProtector();

    /// <summary>The turn's telemetry for the daemon; null while Foreman has no <see cref="TelemetrySettings.LogsEndpoint"/>.</summary>
    public WorkerTelemetryDto? ForTurn(TelemetryGrant grant) =>
        settings.Value is { LogsEndpoint: { Length: > 0 } endpoint } s
            ? new WorkerTelemetryDto(endpoint, Issue(grant), string.IsNullOrWhiteSpace(s.CollectorToken) ? null : s.CollectorToken)
            : null;

    public string Issue(TelemetryGrant grant)
    {
        var bytes = new byte[GrantSize];
        grant.SessionId.TryWriteBytes(bytes.AsSpan(0, 16));
        grant.WorkerId.TryWriteBytes(bytes.AsSpan(16, 16));
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), grant.Turn);
        return WebEncoders.Base64UrlEncode(_protector.Protect(bytes, clock.GetUtcNow() + Lifetime));
    }

    public TelemetryGrant? Read(string token)
    {
        try
        {
            var bytes = _protector.Unprotect(WebEncoders.Base64UrlDecode(token), out _);
            if (bytes.Length != GrantSize) return null;
            return new TelemetryGrant(
                new Guid(bytes.AsSpan(0, 16)), new Guid(bytes.AsSpan(16, 16)), BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32)));
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
