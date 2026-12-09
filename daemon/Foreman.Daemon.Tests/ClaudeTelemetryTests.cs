namespace Foreman.Daemon.Tests;

public sealed class ClaudeTelemetryTests
{
    [Fact]
    public void A_turn_sends_only_its_events_to_Foreman_whatever_the_machine_has_set()
    {
        var environment = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://elsewhere.example",
            ["OTEL_LOG_TOOL_DETAILS"] = "1",
            ["otel_log_user_prompts"] = "1",
            ["OTEL_RESOURCE_ATTRIBUTES"] = "team=x",
            ["CLAUDE_CODE_ENHANCED_TELEMETRY_BETA"] = "1",
        };

        ClaudeTelemetry.Apply(environment, new WorkerTelemetry("https://foreman.test/api/telemetry/v1/logs", "tok_en", "collector"));

        Assert.Equal(new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["CLAUDE_CODE_ENABLE_TELEMETRY"] = "1",
            ["OTEL_METRICS_EXPORTER"] = "none",
            ["OTEL_TRACES_EXPORTER"] = "none",
            ["OTEL_LOGS_EXPORTER"] = "otlp",
            ["OTEL_EXPORTER_OTLP_LOGS_PROTOCOL"] = "http/json",
            ["OTEL_EXPORTER_OTLP_LOGS_ENDPOINT"] = "https://foreman.test/api/telemetry/v1/logs",
            ["OTEL_EXPORTER_OTLP_LOGS_HEADERS"] = "Authorization=Bearer collector",
            ["OTEL_RESOURCE_ATTRIBUTES"] = "foreman.telemetry=tok_en",
            ["OTEL_LOGS_EXPORT_INTERVAL"] = "2000",
            ["OTEL_LOG_USER_PROMPTS"] = "0",
            ["OTEL_LOG_ASSISTANT_RESPONSES"] = "0",
            ["OTEL_LOG_TOOL_DETAILS"] = "0",
            ["OTEL_LOG_TOOL_CONTENT"] = "0",
            ["OTEL_LOG_RAW_API_BODIES"] = "0",
        }, environment);
    }

    [Fact]
    public void Without_a_collector_no_header_is_sent()
    {
        var environment = new Dictionary<string, string?>();
        ClaudeTelemetry.Apply(environment, new WorkerTelemetry("http://localhost:5000/api/telemetry/v1/logs", "t"));
        Assert.False(environment.ContainsKey("OTEL_EXPORTER_OTLP_LOGS_HEADERS"));
    }

    [Fact]
    public void Metrics_and_traces_go_where_Foreman_says()
    {
        var environment = new Dictionary<string, string?> { ["OTEL_METRICS_EXPORTER"] = "prometheus" };
        ClaudeTelemetry.Apply(environment, new WorkerTelemetry("https://foreman.test/api/telemetry/v1/logs", "tok_en", "collector",
            "https://foreman.test/api/telemetry/v1/metrics", "https://foreman.test/api/telemetry/v1/traces"));

        Assert.Equal("otlp", environment["OTEL_METRICS_EXPORTER"]);
        Assert.Equal("http/json", environment["OTEL_EXPORTER_OTLP_METRICS_PROTOCOL"]);
        Assert.Equal("https://foreman.test/api/telemetry/v1/metrics", environment["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"]);
        Assert.Equal("Authorization=Bearer collector", environment["OTEL_EXPORTER_OTLP_METRICS_HEADERS"]);
        Assert.Equal("cumulative", environment["OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE"]);
        Assert.Equal("otlp", environment["OTEL_TRACES_EXPORTER"]);
        Assert.Equal("http/json", environment["OTEL_EXPORTER_OTLP_TRACES_PROTOCOL"]);
        Assert.Equal("https://foreman.test/api/telemetry/v1/traces", environment["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"]);
        Assert.Equal("Authorization=Bearer collector", environment["OTEL_EXPORTER_OTLP_TRACES_HEADERS"]);
        Assert.Equal("1", environment["CLAUDE_CODE_ENHANCED_TELEMETRY_BETA"]);
        // Still no content, and still the turn's token on everything.
        Assert.Equal("0", environment["OTEL_LOG_USER_PROMPTS"]);
        Assert.Equal("0", environment["OTEL_LOG_TOOL_DETAILS"]);
        Assert.Equal("foreman.telemetry=tok_en", environment["OTEL_RESOURCE_ATTRIBUTES"]);
    }
}
