namespace Aiursoft.WeChatExam.Configuration;

/// <summary>
/// Configuration for OpenAI/Ollama integration
/// </summary>
public class OpenAIConfiguration
{
    /// <summary>
    /// Authentication token for the API (can be empty for local Ollama)
    /// </summary>
    public string Token { get; init; } = string.Empty;

    /// <summary>
    /// API endpoint URL for completions
    /// </summary>
    public required string CompletionApiUrl { get; init; }

    /// <summary>
    /// Model name to use for real-time, user-blocking completions (e.g. AI grading and interactive paper import).
    /// </summary>
    public required string Model { get; init; }

    /// <summary>
    /// Optional model name to use for asynchronous, non-blocking background tasks (e.g. batch question explanations,
    /// auto-categorization, auto-tagging, answer generation, and material extraction).
    /// Falls back to <see cref="Model"/> when empty.
    /// </summary>
    public string BackgroundModel { get; init; } = string.Empty;

    /// <summary>
    /// Resolves the effective model name for real-time interactive requests.
    /// </summary>
    public string GetEffectiveModel() => Model.Trim();

    /// <summary>
    /// Resolves the effective model name for asynchronous background tasks,
    /// falling back to <see cref="Model"/> when <see cref="BackgroundModel"/> is empty.
    /// </summary>
    public string GetEffectiveBackgroundModel() =>
        string.IsNullOrWhiteSpace(BackgroundModel) ? GetEffectiveModel() : BackgroundModel.Trim();
}
