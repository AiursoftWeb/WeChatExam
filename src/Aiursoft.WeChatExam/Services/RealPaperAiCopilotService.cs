// ReSharper disable NotAccessedPositionalProperty.Global
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Services;

public class AiGenerateQuestionAnswerRequest
{
    public QuestionType QuestionType { get; set; } = QuestionType.ShortAnswer;

    [Required]
    [MaxLength(2000)]
    public string Content { get; set; } = string.Empty;

    public List<string>? Options { get; set; }
}

public record AiGenerateQuestionAnswerResponse(
    string StandardAnswer,
    string Explanation);

public class RealPaperAiCopilotService(IOllamaService ollamaService)
{
    public async Task<AiGenerateQuestionAnswerResponse> GenerateAsync(
        AiGenerateQuestionAnswerRequest request,
        CancellationToken cancellationToken = default)
    {
        var content = request.Content.Trim();
        if (string.IsNullOrEmpty(content))
            throw new InvalidOperationException("请先填写题干再使用 AI 生成答案。");

        var prompt = BuildPrompt(request.QuestionType, content, request.Options);
        var raw = await ollamaService.AskQuestion(prompt, cancellationToken);
        return ParseAiResponse(raw, request.QuestionType, request.Options);
    }

    public static string BuildPrompt(QuestionType questionType, string content, List<string>? options)
    {
        var typeDesc = questionType switch
        {
            QuestionType.Choice => "单项选择题",
            QuestionType.Blank => "填空题",
            QuestionType.Bool => "判断题",
            QuestionType.NounExplanation => "名词解释",
            QuestionType.ShortAnswer => "简答题",
            QuestionType.Essay => "论述题",
            _ => "题目"
        };

        var optionsText = questionType == QuestionType.Choice && options is { Count: > 0 }
            ? "\n选项列表：\n" + string.Join("\n", options.Select((o, i) => $"{(char)('A' + i)}. {o}"))
            : string.Empty;

        var styleRule = questionType switch
        {
            QuestionType.Choice => "standardAnswer 必须严格等于正确选项的原文（不要带 A./B. 前缀）；explanation 用 2-3 句话简洁说明原因。",
            QuestionType.Blank => "standardAnswer 只写最精简的标准填空词；explanation 用 2-3 句话说明出处与背景。",
            QuestionType.Bool => "standardAnswer 写“正确”或“错误”；explanation 用 1-2 句话说明理由。",
            _ => "standardAnswer 和 explanation 均按音乐学考研高分规范，以“得分点：”开头，分条列出 ① **核心要点**：详细阐述 ② ... ③ ...。"
        };

        return $"""
                你是音乐学考研教研专家。请为以下{typeDesc}生成标准参考答案与解析。
                题干：{content}{optionsText}

                格式要求：
                1. {styleRule}
                2. 必须且仅返回一个合法 JSON 对象，不要包含任何额外说明文字：
                {"{"}"standardAnswer": "...", "explanation": "..."{"}"}
                """;
    }

    public static AiGenerateQuestionAnswerResponse ParseAiResponse(
        string raw,
        QuestionType questionType,
        List<string>? options)
    {
        var cleaned = raw.Trim();
        if (cleaned.StartsWith("```"))
        {
            var firstNewLine = cleaned.IndexOf('\n');
            if (firstNewLine >= 0)
                cleaned = cleaned[(firstNewLine + 1)..];
            var lastFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0)
                cleaned = cleaned[..lastFence];
            cleaned = cleaned.Trim();
        }

        var startBrace = cleaned.IndexOf('{');
        var endBrace = cleaned.LastIndexOf('}');
        if (startBrace >= 0 && endBrace > startBrace)
        {
            var jsonSlice = cleaned[startBrace..(endBrace + 1)];
            try
            {
                using var doc = JsonDocument.Parse(jsonSlice);
                var root = doc.RootElement;
                var ans = root.TryGetProperty("standardAnswer", out var a) ? a.GetString()?.Trim() ?? string.Empty : string.Empty;
                var exp = root.TryGetProperty("explanation", out var e) ? e.GetString()?.Trim() ?? string.Empty : string.Empty;
                ans = NormalizeChoiceAnswer(ans, questionType, options);
                return new AiGenerateQuestionAnswerResponse(ans, exp);
            }
            catch (JsonException)
            {
                // Fall through to plain text fallback.
            }
        }

        return new AiGenerateQuestionAnswerResponse(cleaned, cleaned);
    }

    private static string NormalizeChoiceAnswer(string answer, QuestionType questionType, List<string>? options)
    {
        if (questionType != QuestionType.Choice || options == null || options.Count == 0 || string.IsNullOrEmpty(answer))
            return answer;

        if (options.Contains(answer))
            return answer;

        // Handle "B" or "B. 亨德尔" -> map back to exact option text
        var upper = answer.ToUpperInvariant();
        if (upper.Length >= 1 && upper[0] >= 'A' && upper[0] <= 'H')
        {
            var idx = upper[0] - 'A';
            if (idx < options.Count && (upper.Length == 1 || upper[1] is '.' or '、' or ' ' or ')' or '）'))
                return options[idx].Trim();
        }

        var matched = options.FirstOrDefault(o => answer.Contains(o.Trim(), StringComparison.Ordinal));
        return matched?.Trim() ?? answer;
    }
}
