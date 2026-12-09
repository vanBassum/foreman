namespace Foreman.Daemon;

/// <summary>Where Claude Code sends its OpenTelemetry for a turn (api/Foreman.Api/Telemetry).</summary>
/// <param name="Token">Foreman's token for this turn; it says which session, worker and turn the telemetry is of.</param>
/// <param name="CollectorToken">The collector's bearer token; null when Claude Code sends to Foreman itself.</param>
/// <param name="MetricsEndpoint">Where its metrics go; null: none are sent.</param>
/// <param name="TracesEndpoint">Where its traces go; null: none are sent.</param>
public sealed record WorkerTelemetry(string LogsEndpoint, string Token, string? CollectorToken = null,
    string? MetricsEndpoint = null, string? TracesEndpoint = null);

/// <summary>
/// Turns on Claude Code's telemetry for one turn, as OTLP/HTTP with JSON: its events, and its metrics and traces
/// when Foreman gave somewhere for them. Every OTEL_ variable the daemon itself has is left out first, so that the
/// machine's own settings neither send the telemetry elsewhere nor turn on prompts, responses or tool input in it.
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
        Export(environment, "LOGS", telemetry.LogsEndpoint, telemetry.CollectorToken);
        if (telemetry.MetricsEndpoint is { Length: > 0 } metrics)
        {
            Export(environment, "METRICS", metrics, telemetry.CollectorToken);
            // Totals since the process started: a turn's process is short, Prometheus takes the increase.
            environment["OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE"] = "cumulative";
            environment["OTEL_METRIC_EXPORT_INTERVAL"] = "15000";
        }
        else environment["OTEL_METRICS_EXPORTER"] = "none";
        if (telemetry.TracesEndpoint is { Length: > 0 } traces)
        {
            Export(environment, "TRACES", traces, telemetry.CollectorToken);
            // Claude Code makes spans only with this beta on.
            environment["CLAUDE_CODE_ENHANCED_TELEMETRY_BETA"] = "1";
            environment["OTEL_TRACES_EXPORT_INTERVAL"] = "2000";
        }
        else environment["OTEL_TRACES_EXPORTER"] = "none";
        // The token is base64url: nothing in it to percent-encode.
        environment["OTEL_RESOURCE_ATTRIBUTES"] = $"{ResourceAttribute}={telemetry.Token}";
        // A turn's process ends with its turn; often, so that little waits for the end.
        environment["OTEL_LOGS_EXPORT_INTERVAL"] = "2000";
        foreach (var name in ContentSwitches) environment[name] = "0";
    }

    private static void Export(IDictionary<string, string?> environment, string signal, string endpoint, string? collectorToken)
    {
        environment[$"OTEL_{signal}_EXPORTER"] = "otlp";
        environment[$"OTEL_EXPORTER_OTLP_{signal}_PROTOCOL"] = "http/json";
        environment[$"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT"] = endpoint;
        if (collectorToken is { Length: > 0 })
            environment[$"OTEL_EXPORTER_OTLP_{signal}_HEADERS"] = $"Authorization=Bearer {collectorToken}";
    }
}
