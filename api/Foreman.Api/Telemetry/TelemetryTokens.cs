using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>
    /// The turn's telemetry for the daemon; null while Foreman has no <see cref="TelemetrySettings.LogsEndpoint"/>.
    /// Metrics and traces go next to the logs (/v1/metrics, /v1/traces), only when Foreman passes them on.
    /// </summary>
    public WorkerTelemetryDto? ForTurn(TelemetryGrant grant)
    {
        if (settings.Value is not { LogsEndpoint: { Length: > 0 } endpoint } s) return null;
        var collector = string.IsNullOrWhiteSpace(s.CollectorToken) ? null : s.CollectorToken;
        const string logs = "/v1/logs";
        if (string.IsNullOrWhiteSpace(s.ForwardEndpoint) || !endpoint.EndsWith(logs, StringComparison.Ordinal))
            return new WorkerTelemetryDto(endpoint, Issue(grant), collector);
        var root = endpoint[..^logs.Length];
        return new WorkerTelemetryDto(endpoint, Issue(grant), collector, $"{root}/v1/metrics", $"{root}/v1/traces");
    }

    public string Issue(TelemetryGrant grant)
    {
        var bytes = new byte[GrantSize];
        grant.SessionId.TryWriteBytes(bytes.AsSpan(0, 16));
        grant.WorkerId.TryWriteBytes(bytes.AsSpan(16, 16));
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), grant.Turn);
        return WebEncoders.Base64UrlEncode(_protector.Protect(bytes, clock.GetUtcNow() + Lifetime));
    }

    /// <summary>
    /// The resource attribute the collector sets to the Authorization header a resource came in with ("Bearer &lt;token&gt;"):
    /// the collector's own token from a worker, a standalone client's token from someone's own machine.
    /// </summary>
    public const string CollectorAuthorizationAttribute = "foreman.collector_authorization";

    /// <summary>
    /// The name of the standalone client whose token <paramref name="authorization"/> carries
    /// (<see cref="TelemetrySettings.StandaloneClients"/>), or null. Such a token says only which machine sent something:
    /// never a session, turn or project.
    /// </summary>
    public string? Standalone(string authorization)
    {
        const string scheme = "Bearer ";
        if (!authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return null;
        var token = authorization[scheme.Length..].Trim();
        if (token.Length is 0 or > 1024) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        foreach (var (name, expected) in settings.Value.StandaloneClients)
        {
            if (string.IsNullOrWhiteSpace(name) || expected is not { Length: 64 }) continue;
            byte[] bytes;
            try { bytes = Convert.FromHexString(expected); }
            catch (FormatException) { continue; }
            if (CryptographicOperations.FixedTimeEquals(hash, bytes)) return name;
        }
        return null;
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
