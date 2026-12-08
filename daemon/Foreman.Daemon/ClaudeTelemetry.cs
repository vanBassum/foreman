namespace Foreman.Daemon;

/// <summary>Where Claude Code sends its OpenTelemetry events for a turn (api/Foreman.Api/Telemetry).</summary>
/// <param name="Token">Foreman's token for this turn; it says which session, worker and turn the events are of.</param>
/// <param name="CollectorToken">The collector's bearer token; null when Claude Code sends to Foreman itself.</param>
public sealed record WorkerTelemetry(string LogsEndpoint, string Token, string? CollectorToken = null);

/// <summary>
/// Turns on Claude Code's telemetry for one turn: only its events (no metrics, no traces), as OTLP/HTTP with JSON.
/// Every OTEL_ variable the daemon itself has is left out first, so that the machine's own settings neither
/// send the events elsewhere nor turn on prompts, responses or tool input in them.
/// </summary>
public static class ClaudeTelemetry
{
    public const string ResourceAttribute = "foreman.telemetry";

    /// <summary>Content Claude Code leaves out by default; set off explicitly, so that no settings file turns it on.</summary>
    private static readonly string[] ContentSwitches =
        ["OTEL_LOG_USER_PROMPTS", "OTEL_LOG_ASSISTANT_RESPONSES", "OTEL_LOG_TOOL_DETAILS", "OTEL_LOG_TOOL_CONTENT", "OTEL_LOG_RAW_API_BODIES"];

    private static readonly string[] Tracing =
        ["CLAUDE_CODE_ENHANCED_TELEMETRY_BETA", "ENABLE_ENHANCED_TELEMETRY_BETA", "ENABLE_BETA_TRACING_DETAILED", "BETA_TRACING_ENDPOINT"];

    public static void Apply(IDictionary<string, string?> environment, WorkerTelemetry telemetry)
    {
        foreach (var name in environment.Keys.Where(k => k.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)).ToList())
            environment.Remove(name);
        foreach (var name in Tracing) environment.Remove(name);

        environment["CLAUDE_CODE_ENABLE_TELEMETRY"] = "1";
        environment["OTEL_METRICS_EXPORTER"] = "none";
        environment["OTEL_TRACES_EXPORTER"] = "none";
        environment["OTEL_LOGS_EXPORTER"] = "otlp";
        environment["OTEL_EXPORTER_OTLP_LOGS_PROTOCOL"] = "http/json";
        environment["OTEL_EXPORTER_OTLP_LOGS_ENDPOINT"] = telemetry.LogsEndpoint;
        if (telemetry.CollectorToken is { Length: > 0 } collector)
            environment["OTEL_EXPORTER_OTLP_LOGS_HEADERS"] = $"Authorization=Bearer {collector}";
        // The token is base64url: nothing in it to percent-encode.
        environment["OTEL_RESOURCE_ATTRIBUTES"] = $"{ResourceAttribute}={telemetry.Token}";
        // A turn's process ends with its turn; often, so that little waits for the end.
        environment["OTEL_LOGS_EXPORT_INTERVAL"] = "2000";
        foreach (var name in ContentSwitches) environment[name] = "0";
    }
}
