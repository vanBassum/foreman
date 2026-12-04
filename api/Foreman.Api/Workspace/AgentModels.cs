namespace Foreman.Api.Workspace;

/// <summary>A model a session's agent can run on.</summary>
/// <param name="Id">The model's id, as Claude Code takes it (--model).</param>
/// <param name="Aliases">Other names it goes by: "opus", "Opus 5.5".</param>
public sealed record AgentModelDto(string Id, string Name, string Description, bool Default, int MaxContext)
{
    internal string[] Aliases { get; init; } = [];
}

/// <summary>A context limit to choose from: the agent's conversation is compacted before it grows past it.</summary>
public sealed record ContextLimitDto(int Tokens, string Name, bool Default);

/// <summary>What a session can run on, and what a new session gets when nothing is chosen.</summary>
public sealed record AgentModelOptionsDto(
    IReadOnlyList<AgentModelDto> Models,
    IReadOnlyList<ContextLimitDto> ContextLimits,
    string DefaultModel,
    int DefaultContextLimit);

/// <summary>
/// The models and context limits sessions choose from. One place for the
/// defaults: Claude Opus 5.5, with its conversation kept within 400k tokens.
/// </summary>
public static class AgentModels
{
    public const int IdMaxLength = 100;
    public const string DefaultModel = "claude-opus-5-5";
    public const int DefaultContextLimit = 400_000;

    /// <summary>The range Claude Code accepts for its auto-compact window.</summary>
    public const int MinContextLimit = 100_000;
    public const int MaxContextLimit = 1_000_000;

    public static readonly IReadOnlyList<AgentModelDto> Models =
    [
        new(DefaultModel, "Claude Opus 5.5", "The default: capable and fast enough for most coding work.", true, 1_000_000)
            { Aliases = ["opus", "opus 5.5", "opus-5.5", "claude opus 5.5"] },
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", "Faster and cheaper; good for everyday coding.", false, 1_000_000)
            { Aliases = ["sonnet", "sonnet 5.5", "sonnet-5.5", "claude sonnet 5.5"] },
        new("claude-haiku-5-5", "Claude Haiku 5.5", "The fastest and cheapest; for small, well-defined tasks.", false, 1_000_000)
            { Aliases = ["haiku", "haiku 5.5", "haiku-5.5", "claude haiku 5.5"] },
        new("claude-fable-5-2", "Claude Fable 5.2", "The most capable, and the most expensive; for the hardest work.", false, 1_000_000)
            { Aliases = ["fable", "fable 5.2", "fable-5.2", "claude fable 5.2"] },
    ];

    public static readonly IReadOnlyList<ContextLimitDto> ContextLimits =
    [
        new(200_000, "200k", false),
        new(DefaultContextLimit, "400k", true),
        new(600_000, "600k", false),
        new(800_000, "800k", false),
        new(1_000_000, "1M", false),
    ];

    public static AgentModelOptionsDto Options { get; } = new(Models, ContextLimits, DefaultModel, DefaultContextLimit);

    public static string ModelText => string.Join(", ", Models.Select(m => m.Default ? $"{m.Id} (default)" : m.Id));

    public static string ContextLimitText => string.Join(", ", ContextLimits.Select(l => l.Default ? $"{l.Tokens} (default)" : l.Tokens.ToString()));

    /// <summary>The model meant by an id, name or alias ("opus", "Claude Opus 5.5"); null for none given.</summary>
    public static string? ParseModel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var key = raw.Trim();
        var found = Models.FirstOrDefault(m =>
            m.Id.Equals(key, StringComparison.OrdinalIgnoreCase)
            || m.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
            || m.Aliases.Contains(key, StringComparer.OrdinalIgnoreCase));
        return found?.Id ?? throw WorkspaceException.Invalid("model_invalid", $"Unknown model \"{key}\". Choose one of: {ModelText}.");
    }

    /// <summary>A context limit in tokens, within what Claude Code accepts; null for none given.</summary>
    public static int? ParseContextLimit(int? tokens) => tokens switch
    {
        null => null,
        >= MinContextLimit and <= MaxContextLimit => tokens,
        _ => throw WorkspaceException.Invalid("context_limit_invalid",
            $"The context limit must be from {MinContextLimit} to {MaxContextLimit} tokens, e.g. one of: {ContextLimitText}."),
    };

    /// <summary>The model a session runs on: its own, or the default.</summary>
    public static string ModelOf(string? model) => model ?? DefaultModel;

    /// <summary>The context limit a session keeps to: its own, or the default.</summary>
    public static int ContextLimitOf(int? limit) => limit ?? DefaultContextLimit;
}
