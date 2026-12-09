using Aiursoft.GptClient.Services;
using Aiursoft.WeChatExam.Configuration;
using Microsoft.Extensions.Options;

namespace Aiursoft.WeChatExam.Services;

/// <summary>
/// Service for interacting with Ollama AI using GptClient
/// </summary>
public class OllamaService : IOllamaService
{
    private readonly ChatClient _chatClient;
    private readonly OpenAIConfiguration _configuration;

    public OllamaService(ChatClient chatClient, IOptions<OpenAIConfiguration> configuration)
    {
        _chatClient = chatClient;
        _configuration = configuration.Value;
    }

    /// <inheritdoc/>
    public Task<string> AskQuestion(string question, CancellationToken cancellationToken = default)
    {
        return AskWithModel(_configuration.GetEffectiveModel(), question, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string> AskBackgroundQuestion(string question, CancellationToken cancellationToken = default)
    {
        return AskWithModel(_configuration.GetEffectiveBackgroundModel(), question, cancellationToken);
    }

    private async Task<string> AskWithModel(string model, string question, CancellationToken cancellationToken)
    {
        var response = await _chatClient.AskString(
            modelType: model,
            completionApiUrl: _configuration.CompletionApiUrl,
            token: _configuration.Token,
            content: [question],
            cancellationToken: cancellationToken);

        return response.GetAnswerPart();
    }
}
