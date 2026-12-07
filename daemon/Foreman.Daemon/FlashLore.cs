using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Foreman.Daemon;

/// <summary>
/// FlashLore for the sessions (section "Foreman:FlashLore"). Sessions may only read it:
/// the token must be one FlashLore itself keeps from writing, a project API key (flp_…)
/// or an MCP connection switched to read only. Without both, sessions get no FlashLore.
/// </summary>
public sealed class FlashLoreOptions
{
    /// <summary>FlashLore's MCP endpoint, e.g. "https://flashlore.com/api/mcp".</summary>
    public string Url { get; set; } = "";

    /// <summary>The read-only token, sent as "Authorization: Bearer …". A secret: never logged.</summary>
    public string Token { get; set; } = "";
}

/// <summary>
/// The FlashLore MCP server a turn may use: read only, checked with FlashLore itself.
/// <see cref="WriteTools"/>: the tools Claude Code is to leave out, all FlashLore does not mark read-only.
/// </summary>
public sealed record FlashLoreGrant(string Url, string Token, IReadOnlyList<string> WriteTools);

/// <summary>
/// Gives a turn FlashLore only when FlashLore confirms the token may not write.
/// Anything else (not set up, unreachable, a token that may write, an answer it
/// cannot read) gives no FlashLore at all: the turn runs without it.
/// </summary>
public sealed class FlashLoreAccess(DaemonOptions options, ILogger<FlashLoreAccess> logger)
{
    public const string ServerName = "flashlore";

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    public async Task<FlashLoreGrant?> ReadOnly(CancellationToken ct)
    {
        var settings = options.FlashLore;
        if (string.IsNullOrWhiteSpace(settings.Url) && string.IsNullOrWhiteSpace(settings.Token)) return null;
        if (!Uri.TryCreate(settings.Url, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http") || string.IsNullOrWhiteSpace(settings.Token))
        {
            logger.LogWarning("FlashLore needs both a URL and a token; sessions get no FlashLore");
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CheckTimeout);
            var token = settings.Token.Trim();
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = url,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
            }), cancellationToken: timeout.Token);

            var guidance = await client.CallToolAsync("read_guidance", cancellationToken: timeout.Token);
            if (CanWrite(guidance) is not false)
            {
                logger.LogWarning("FlashLore's token may write, or FlashLore does not say it may not; sessions get no FlashLore. " +
                                  "Use a project API key or an MCP connection set to read only");
                return null;
            }

            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            return new FlashLoreGrant(url.ToString(), token, WriteToolsOf(tools.Select(t => t.ProtocolTool)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // The type alone: a message may quote what the server answered.
            logger.LogWarning("FlashLore at {Url} could not be checked ({Error}); this turn gets no FlashLore", url, e.GetType().Name);
            return null;
        }
    }

    /// <summary>What read_guidance says of the connection: false only when it says, plainly, that it may not write.</summary>
    internal static bool? CanWrite(CallToolResult result)
    {
        if (result.IsError == true) return null;
        if (result.StructuredContent is { } structured && Flag(structured) is { } fromStructured) return fromStructured;
        foreach (var text in result.Content.OfType<TextContentBlock>())
        {
            try
            {
                using var document = JsonDocument.Parse(text.Text);
                if (Flag(document.RootElement) is { } flag) return flag;
            }
            catch (JsonException)
            {
            }
        }
        return null;

        static bool? Flag(JsonElement element) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty("canWrite", out var value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : null;
    }

    /// <summary>Every tool not marked read-only: one FlashLore adds later is left out until it says it only reads.</summary>
    internal static IReadOnlyList<string> WriteToolsOf(IEnumerable<Tool> tools) =>
        tools.Where(t => t.Annotations?.ReadOnlyHint != true).Select(t => t.Name).ToList();
}
