namespace Aiursoft.WeChatExam.Services;

/// <summary>
/// Service for interacting with Ollama AI
/// </summary>
public interface IOllamaService
{
    /// <summary>
    /// Ask a question using the real-time interactive model (for user-blocking requests such as AI grading).
    /// </summary>
    /// <param name="question">The question to ask</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The AI-generated response</returns>
    Task<string> AskQuestion(string question, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ask a question using the background task model (for asynchronous, non-blocking batch jobs).
    /// Falls back to the interactive model when no dedicated background model is configured.
    /// </summary>
    /// <param name="question">The question to ask</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The AI-generated response</returns>
    Task<string> AskBackgroundQuestion(string question, CancellationToken cancellationToken = default);
}
