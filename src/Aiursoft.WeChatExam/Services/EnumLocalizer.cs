using Aiursoft.Scanner.Abstractions;
using Aiursoft.WeChatExam.Entities;
using Microsoft.Extensions.Localization;

namespace Aiursoft.WeChatExam.Services;

public class EnumLocalizer(IStringLocalizer<EnumLocalizer> localizer) : IScopedDependency
{
    public string GetQuestionType(QuestionType type) => type switch
    {
        QuestionType.Choice => localizer["Multiple Choice"],
        QuestionType.Blank => localizer["Fill in the Blank"],
        QuestionType.Bool => localizer["True / False"],
        QuestionType.ShortAnswer => localizer["Short Answer"],
        QuestionType.Essay => localizer["Essay"],
        QuestionType.NounExplanation => localizer["Noun Explanation"],
        _ => type.ToString()
    };

    public string GetGradingStrategy(GradingStrategy strategy) => strategy switch
    {
        GradingStrategy.ExactMatch => localizer["Exact Match"],
        GradingStrategy.FuzzyMatch => localizer["Fuzzy Match"],
        GradingStrategy.AiEval => localizer["AI Grading"],
        _ => strategy.ToString()
    };

    public string GetFeedbackType(FeedbackType type) => type switch
    {
        FeedbackType.Suggestion => localizer["Feature Suggestion"],
        FeedbackType.ContentError => localizer["Content Error"],
        FeedbackType.Bug => localizer["Bug Report"],
        FeedbackType.Other => localizer["Other"],
        _ => type.ToString()
    };

    public string GetPaperStatus(PaperStatus status) => status switch
    {
        PaperStatus.Draft => localizer["Draft"],
        PaperStatus.Publishable => localizer["Publishable"],
        PaperStatus.Frozen => localizer["Frozen"],
        _ => status.ToString()
    };
}
