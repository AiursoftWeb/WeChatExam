using System.Net;
using System.Text;
using Aiursoft.GptClient.Services;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Tests.TestServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Aiursoft.WeChatExam.Tests.ServiceTests;

[TestClass]
public class OllamaServiceTests
{
    private sealed class CapturingHttpMessageHandler(string responseJson) : HttpMessageHandler
    {
        public List<string> CapturedBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            CapturedBodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }

    private const string OllamaChatOkJson = """
        {
          "model": "stub",
          "message": { "role": "assistant", "content": "OK" },
          "done": true
        }
        """;

    [TestMethod]
    public async Task AskQuestion_UsesInteractiveModel()
    {
        var handler = new CapturingHttpMessageHandler(OllamaChatOkJson);
        using var httpClient = new HttpClient(handler);
        var chatClient = new ChatClient(httpClient, NullLogger<ChatClient>.Instance);
        var service = new OllamaService(chatClient, Options.Create(new OpenAIConfiguration
        {
            CompletionApiUrl = "https://ollama.example.test/api/chat",
            Model = " aiursoft-instruct:latest ",
            BackgroundModel = "aiursoft-background-jobs:latest",
            Token = "test-token"
        }));

        var answer = await service.AskQuestion("Grade this answer");

        Assert.AreEqual("OK", answer);
        Assert.HasCount(1, handler.CapturedBodies);
        var payload = JObject.Parse(handler.CapturedBodies[0]);
        Assert.AreEqual("aiursoft-instruct:latest", payload["model"]?.Value<string>());
    }

    [TestMethod]
    public async Task AskBackgroundQuestion_UsesBackgroundModel_WhenConfigured()
    {
        var handler = new CapturingHttpMessageHandler(OllamaChatOkJson);
        using var httpClient = new HttpClient(handler);
        var chatClient = new ChatClient(httpClient, NullLogger<ChatClient>.Instance);
        var service = new OllamaService(chatClient, Options.Create(new OpenAIConfiguration
        {
            CompletionApiUrl = "https://ollama.example.test/api/chat",
            Model = "aiursoft-instruct:latest",
            BackgroundModel = " aiursoft-background-jobs:latest ",
            Token = "test-token"
        }));

        var answer = await service.AskBackgroundQuestion("Generate explanation batch item");

        Assert.AreEqual("OK", answer);
        Assert.HasCount(1, handler.CapturedBodies);
        var payload = JObject.Parse(handler.CapturedBodies[0]);
        Assert.AreEqual("aiursoft-background-jobs:latest", payload["model"]?.Value<string>());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public async Task AskBackgroundQuestion_FallsBackToInteractiveModel_WhenBackgroundModelUnset(string backgroundModel)
    {
        var handler = new CapturingHttpMessageHandler(OllamaChatOkJson);
        using var httpClient = new HttpClient(handler);
        var chatClient = new ChatClient(httpClient, NullLogger<ChatClient>.Instance);
        var service = new OllamaService(chatClient, Options.Create(new OpenAIConfiguration
        {
            CompletionApiUrl = "https://ollama.example.test/api/chat",
            Model = "aiursoft-instruct:latest",
            BackgroundModel = backgroundModel,
            Token = "test-token"
        }));

        var answer = await service.AskBackgroundQuestion("Fallback background prompt");

        Assert.AreEqual("OK", answer);
        Assert.HasCount(1, handler.CapturedBodies);
        var payload = JObject.Parse(handler.CapturedBodies[0]);
        Assert.AreEqual("aiursoft-instruct:latest", payload["model"]?.Value<string>());
    }

    [TestMethod]
    public async Task ExtractService_GenerateJsonAsync_RoutesToBackgroundModel()
    {
        var stubOllama = new StubOllamaService { Response = "[]" };
        var extractService = new ExtractService(stubOllama, null!, null!, null!);

        var result = await extractService.GenerateJsonAsync("Source study text", "Extract knowledge points");

        Assert.AreEqual("[]", result);
        Assert.IsEmpty(stubOllama.InteractiveQuestions);
        Assert.HasCount(1, stubOllama.BackgroundQuestions);
    }
}
