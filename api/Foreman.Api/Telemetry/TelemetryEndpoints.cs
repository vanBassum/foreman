using System.Text.Json;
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
}

/// <summary>What the daemon gives Claude Code for a turn, so that its events reach Foreman.</summary>
public sealed record WorkerTelemetryDto(string LogsEndpoint, string Token, string? CollectorToken);

public static class TelemetryEndpoints
{
    public const string Path = "/api/telemetry";
    public const string LogsPath = $"{Path}/v1/logs";
    private const long MaxBodySize = 8 * 1024 * 1024;

    public static IServiceCollection AddForemanTelemetry(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<TelemetrySettings>(config.GetSection(TelemetrySettings.Section));
        services.AddSingleton<TelemetryTokens>();
        services.AddScoped<TelemetryIngest>();
        return services;
    }

    /// <summary>
    /// OTLP/HTTP with JSON, as the collector forwards it (or Claude Code itself, in development). Anonymous: each
    /// record proves itself with its turn's token. Answers as OTLP does, records refused counted as a partial
    /// success, so that the collector does not send them again.
    /// </summary>
    public static IEndpointRouteBuilder MapTelemetryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(LogsPath, async (HttpRequest request, TelemetryIngest ingest, ILogger<TelemetryIngest> logger, CancellationToken ct) =>
            {
                if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                List<OtlpLogRecord> records;
                try
                {
                    using var export = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
                    records = OtlpLogs.Read(export.RootElement);
                }
                catch (JsonException)
                {
                    return Results.BadRequest();
                }

                var result = await ingest.Store(records, ct);
                if (result.Rejected > 0) logger.LogWarning("Telemetry: refused {Rejected} records without a valid token", result.Rejected);
                if (result.Duplicates > 0) logger.LogInformation("Telemetry: {Duplicates} records were in already", result.Duplicates);
                return Results.Ok(result.Rejected == 0
                    ? new { }
                    : (object)new { partialSuccess = new { rejectedLogRecords = result.Rejected, errorMessage = "no valid Foreman telemetry token" } });
            })
            .AllowAnonymous()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodySize))
            .ExcludeFromDescription();
        return app;
    }
}
