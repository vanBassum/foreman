using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Endpoints;
using Foreman.Api.Forwarding;
using Foreman.Api.Mcp;
using Foreman.Api.Security;
using Foreman.Api.Storage;
using Foreman.Api.Telemetry;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

builder.Services.AddDbContext<ForemanDbContext>(o => o.UseNpgsql(config.GetConnectionString("Foreman")));
builder.Services.AddDataProtection()
    .SetApplicationName("foreman")
    .PersistKeysToDbContext<ForemanDbContext>();
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddForemanForwardedHeaders(config);
builder.Services.AddForemanRateLimiting();
builder.Services.AddForemanAuth(config, builder.Environment);
builder.Services.AddForemanMcp(config);
builder.Services.AddScoped<WorkspaceService>();
builder.Services.AddSingleton<UploadLinks>();
builder.Services.AddSingleton<IAttachmentFetcher, SafeHttpFetcher>();
builder.Services.AddScoped<EnvironmentStore>();
builder.Services.AddForemanObjectStore(config);
builder.Services.AddForemanWorkers();
builder.Services.AddForemanForwarding(config);
builder.Services.AddForemanTelemetry(config);
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

var app = builder.Build();

if (config.GetValue("Database:MigrateOnStartup", false))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ForemanDbContext>().Database.MigrateAsync();
}

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}
// A ping every 15 seconds; no pong within 15 more and the socket is dropped:
// a worker whose network went away loses its tunnel, and connects again.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
// Apps on workers have hosts of their own; their requests end here (see Forwarding).
app.UseMiddleware<ForwardingMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<CsrfProtectionMiddleware>();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi("/api/openapi/{documentName}.json").AllowAnonymous();
}

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous().ExcludeFromDescription();
app.MapAuthEndpoints();
app.MapUserEndpoints();
app.MapWorkspaceEndpoints();
app.MapAttachmentEndpoints();
app.MapTranscriptEndpoints();
app.MapWorkerEndpoints();
app.MapForwardingEndpoints();
app.MapTelemetryEndpoints();
app.MapForemanMcp();

app.Run();

public partial class Program;
