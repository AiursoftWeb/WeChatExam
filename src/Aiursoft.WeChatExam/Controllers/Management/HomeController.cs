using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Aiursoft.WeChatExam.Models.HomeViewModels;
using Aiursoft.WeChatExam.Services;
using Aiursoft.Canon.TaskQueue;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.WeChatExam.Controllers.Management;

[Authorize]
[LimitPerMin]
public class HomeController : Controller
{
    [AllowAnonymous]
    public IActionResult Index()
    {
        return this.SimpleView(new IndexViewModel());
    }

    [HttpGet]
    [Authorize]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Advanced Management",
        CascadedLinksIcon = "settings",
        CascadedLinksOrder = 110,
        LinkText = "AI Assistant",
        LinkOrder = 5)]
    public IActionResult AskOllama()
    {
        return this.StackView(new AskOllamaViewModel
        {
            PageTitle = "Ask Ollama"
        });
    }

    [HttpPost]
    [Authorize]
    public IActionResult AskOllama(string question, [FromServices] ServiceTaskQueue taskQueue)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return this.StackView(new AskOllamaViewModel
            {
                Question = question
            });
        }

        taskQueue.QueueWithDependency<IOllamaService>(
            queueName: "OllamaChat",
            taskName: $"Ask Ollama: {question}",
            task: async (ollamaService) => await ollamaService.AskBackgroundQuestion(question)
        );

        return RedirectToAction("Index", "Jobs");
    }
}
