using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Foreman.Api.Telemetry;

/// <summary>
/// Where the daemons have Claude Code send its events (section "Telemetry"). Without
/// <see cref="LogsEndpoint"/> no worker sends any.
/// </summary>
public sealed class TelemetrySettings
{
    public const string Section = "Telemetry";

    /// <summary>The OTLP/HTTP logs URL Claude Code posts to: the collector, or in development this API's own
    /// <see cref="TelemetryEndpoints.LogsPath"/>.</summary>
    public string? LogsEndpoint { get; set; }

    /// <summary>The collector's bearer token, which keeps strangers out; the turn's own token is what counts.</summary>
    public string? CollectorToken { get; set; }

    /// <summary>The shared collector's OTLP/HTTP base URL (strato-stack <c>stacks/observability</c>), which Foreman passes
    /// logs, metrics and traces on to (<see cref="TelemetryForwarder"/>). Empty: Foreman keeps its events and passes
    /// nothing on, and no worker sends metrics or traces.</summary>
    public string? ForwardEndpoint { get; set; }

    /// <summary>The shared collector's bearer token for Foreman.</summary>
    public string? ForwardToken { get; set; }

    /// <summary>Claude Code outside Foreman, on someone's own machine: per client its name (the machine) and the SHA-256
    /// of the token it sends the collector, as hex. What comes in with such a token and without a turn's token is passed
    /// on as that client's (<see cref="TelemetryTokens.Standalone"/>). Empty: no standalone telemetry is passed on.</summary>
    public Dictionary<string, string> StandaloneClients { get; set; } = [];

    /// <summary>The secret the Claude account, organization and quota pool are pseudonymized with (<see cref="ClaudeAccounts"/>),
    /// at least 32 characters. The same key gives the same account the same pseudonym from every worker and client; another
    /// key gives others. Empty: no account, organization or quota pool goes on.</summary>
    public string? PseudonymKey { get; set; }
}

/// <summary>What the daemon gives Claude Code for a turn, so that its telemetry reaches Foreman.</summary>
/// <param name="MetricsEndpoint">Where Claude Code sends its metrics; null when Foreman passes none on (a daemon from
/// before metrics ignores it).</param>
/// <param name="TracesEndpoint">Where Claude Code sends its traces; null as <paramref name="MetricsEndpoint"/>.</param>
public sealed record WorkerTelemetryDto(string LogsEndpoint, string Token, string? CollectorToken,
    string? MetricsEndpoint = null, string? TracesEndpoint = null);

public static class TelemetryEndpoints
{
    public const string Path = "/api/telemetry";
    public const string LogsPath = $"{Path}/v1/logs";
    public const string MetricsPath = $"{Path}/v1/metrics";
    public const string TracesPath = $"{Path}/v1/traces";
    private const long MaxBodySize = 8 * 1024 * 1024;

    public static IServiceCollection AddForemanTelemetry(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<TelemetrySettings>(config.GetSection(TelemetrySettings.Section));
        services.AddSingleton<TelemetryTokens>();
        services.AddSingleton<ClaudeAccounts>();
        services.AddScoped<TelemetryIngest>();
        services.AddHttpClient<TelemetryForwarder>(TelemetryForwarder.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddHostedService<QuotaTelemetry>();
        return services;
    }

    /// <summary>
    /// OTLP/HTTP with JSON, as the collector forwards it (or Claude Code itself, in development). Anonymous: each
    /// record proves itself with its turn's token. Answers as OTLP does, records refused counted as a partial
    /// success, so that the collector does not send them again.
    /// </summary>
    public static IEndpointRouteBuilder MapTelemetryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(LogsPath, async (HttpRequest request, TelemetryIngest ingest, TelemetryForwarder forwarder, ILogger<TelemetryIngest> logger,
                CancellationToken ct) =>
            {
                if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                List<OtlpLogRecord> records;
                JsonObject? export;
                try
                {
                    export = await JsonNode.ParseAsync(request.Body, cancellationToken: ct) as JsonObject;
                    if (export is null) return Results.BadRequest();
                    using var document = JsonDocument.Parse(export.ToJsonString());
                    records = OtlpLogs.Read(document.RootElement);
                }
                catch (JsonException)
                {
                    return Results.BadRequest();
                }

                var result = await ingest.Store(records, ct);
                if (result.Rejected > 0) logger.LogWarning("Telemetry: refused {Rejected} records without a valid token", result.Rejected);
                if (result.Duplicates > 0) logger.LogInformation("Telemetry: {Duplicates} records were in already", result.Duplicates);
                // Stored first: when passing on fails, the collector sends the batch again and the database keeps it once.
                if (await PassOn(forwarder, "logs", export, logger, ct) is { } failed) return failed;
                return Results.Ok(result.Rejected == 0
                    ? new { }
                    : (object)new { partialSuccess = new { rejectedLogRecords = result.Rejected, errorMessage = "no valid Foreman telemetry token" } });
            })
            .AllowAnonymous()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodySize))
            .ExcludeFromDescription();

        // Metrics and traces Foreman keeps nothing of: it checks each resource's token and passes them on.
        foreach (var (path, signal) in new[] { (MetricsPath, "metrics"), (TracesPath, "traces") })
            app.MapPost(path, async (HttpRequest request, TelemetryForwarder forwarder, ILogger<TelemetryForwarder> logger, CancellationToken ct) =>
                {
                    if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                    JsonObject? export;
                    try
                    {
                        export = await JsonNode.ParseAsync(request.Body, cancellationToken: ct) as JsonObject;
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest();
                    }
                    if (export is null) return Results.BadRequest();
                    return await PassOn(forwarder, signal, export, logger, ct) ?? Results.Ok(new { });
                })
                .AllowAnonymous()
                .WithMetadata(new RequestSizeLimitAttribute(MaxBodySize))
                .ExcludeFromDescription();
        return app;
    }

    /// <summary>Passes the export on when Foreman has a shared collector; a 503 when that did not take it, so that it comes again.</summary>
    private static async Task<IResult?> PassOn(TelemetryForwarder forwarder, string signal, JsonObject export, ILogger logger, CancellationToken ct)
    {
        if (!forwarder.Enabled) return null;
        try
        {
            var result = await forwarder.Forward(signal, export, ct);
            if (result.Rejected > 0) logger.LogWarning("Telemetry: dropped {Rejected} {Signal} resources without a valid token", result.Rejected, signal);
            return null;
        }
        catch (TelemetryForwardException e)
        {
            logger.LogWarning("Telemetry: passing {Signal} on failed: {Message}", signal, e.Message);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
