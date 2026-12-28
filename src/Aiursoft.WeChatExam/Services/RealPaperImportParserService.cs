// ReSharper disable NotAccessedPositionalProperty.Global
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.RealPapersViewModels;

namespace Aiursoft.WeChatExam.Services;

public record ParsedPaperImportResult(
    string SuggestedTitle,
    int TotalScore,
    List<SaveEditorQuestionItem> Questions);

public partial class RealPaperImportParserService
{
    private static readonly XNamespace WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static string ExtractDocxText(Stream docxStream)
    {
        using var archive = new ZipArchive(docxStream, ZipArchiveMode.Read, leaveOpen: true);
        var docEntry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidOperationException("Invalid .docx file: word/document.xml not found.");

        using var xmlStream = docEntry.Open();
        var doc = XDocument.Load(xmlStream);
        var sb = new StringBuilder();
        foreach (var p in doc.Descendants(WordNs + "p"))
        {
            var line = string.Concat(p.Descendants(WordNs + "t").Select(t => t.Value)).Trim();
            if (!string.IsNullOrEmpty(line))
                sb.AppendLine(line);
        }

        return sb.ToString();
    }

    public static ParsedPaperImportResult ParseRawText(string rawText, string? fallbackTitle = null)
    {
        var lines = rawText
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        var suggestedTitle = fallbackTitle?.Trim() ?? string.Empty;
        var currentType = QuestionType.ShortAnswer;
        var currentScore = 10;
        var questions = new List<SaveEditorQuestionItem>();
        SaveEditorQuestionItem? currentQuestion = null;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            // Capture first non-section, non-numbered line as title if we don't have one yet
            if (i == 0 && string.IsNullOrEmpty(suggestedTitle) && !IsSectionHeader(line) && !IsQuestionStart(line))
            {
                suggestedTitle = line;
                continue;
            }

            if (TryParseSectionHeader(line, out var secType, out var secScore))
            {
                currentType = secType;
                currentScore = secScore;
                currentQuestion = null;
                continue;
            }

            // Check if this line is a choice option line (A. / B. / C. / D.)
            if (currentQuestion != null && currentQuestion.QuestionType == QuestionType.Choice && TryExtractOptionsFromLine(line, out var opts))
            {
                currentQuestion.Options ??= [];
                currentQuestion.Options.AddRange(opts);
                continue;
            }

            // Check if this line starts a new numbered question
            if (TryStripQuestionNumber(line, out var qBody))
            {
                var item = new SaveEditorQuestionItem
                {
                    QuestionType = currentType,
                    Score = currentScore,
                    Content = qBody,
                    Options = currentType == QuestionType.Choice ? [] : null,
                    StandardAnswer = string.Empty,
                    Explanation = string.Empty
                };

                // Handle inline options on the same line as the question stem
                if (currentType == QuestionType.Choice && TrySplitStemAndInlineOptions(qBody, out var stem, out var inlineOpts))
                {
                    item.Content = stem;
                    item.Options = inlineOpts;
                }

                questions.Add(item);
                currentQuestion = item;
                continue;
            }

            // Otherwise, inside a section, treat each non-option paragraph as a new question
            // (handles Word auto-numbered lists whose <w:t> omits the visible "1." prefix).
            if (i > 0)
            {
                var item = new SaveEditorQuestionItem
                {
                    QuestionType = currentType,
                    Score = currentScore,
                    Content = line,
                    Options = currentType == QuestionType.Choice ? [] : null,
                    StandardAnswer = string.Empty,
                    Explanation = string.Empty
                };
                if (currentType == QuestionType.Choice && TrySplitStemAndInlineOptions(line, out var stem, out var inlineOpts))
                {
                    item.Content = stem;
                    item.Options = inlineOpts;
                }
                questions.Add(item);
                currentQuestion = item;
            }
        }

        if (string.IsNullOrEmpty(suggestedTitle))
            suggestedTitle = "导入的真题试卷";

        return new ParsedPaperImportResult(
            suggestedTitle.Length > 200 ? suggestedTitle[..200] : suggestedTitle,
            questions.Sum(q => q.Score),
            questions);
    }

    private static bool IsSectionHeader(string line) => SectionHeaderRegex().IsMatch(line);

    private static bool TryParseSectionHeader(string line, out QuestionType type, out int score)
    {
        type = QuestionType.ShortAnswer;
        score = 10;
        if (!SectionHeaderRegex().IsMatch(line))
            return false;

        if (line.Contains("填空")) { type = QuestionType.Blank; score = 3; }
        else if (line.Contains("选择") || line.Contains("单选")) { type = QuestionType.Choice; score = 3; }
        else if (line.Contains("判断")) { type = QuestionType.Bool; score = 2; }
        else if (line.Contains("名词解释")) { type = QuestionType.NounExplanation; score = 10; }
        else if (line.Contains("论述")) { type = QuestionType.Essay; score = 20; }
        else if (line.Contains("简答")) { type = QuestionType.ShortAnswer; score = 10; }

        var scoreMatch = PerQuestionScoreRegex().Match(line);
        if (scoreMatch.Success && int.TryParse(scoreMatch.Groups[1].Value, out var parsedScore) && parsedScore > 0)
        {
            score = parsedScore;
        }

        return true;
    }

    private static bool IsQuestionStart(string line) => QuestionNumberRegex().IsMatch(line);

    private static bool TryStripQuestionNumber(string line, out string body)
    {
        var m = QuestionNumberRegex().Match(line);
        if (!m.Success)
        {
            body = line;
            return false;
        }

        body = line[m.Length..].Trim();
        return !string.IsNullOrEmpty(body);
    }

    private static bool TryExtractOptionsFromLine(string line, out List<string> options)
    {
        options = [];
        if (!OptionStartRegex().IsMatch(line))
            return false;

        var matches = OptionMarkerRegex().Matches(line);
        if (matches.Count == 0)
            return false;

        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : line.Length;
            var text = line[start..end].Trim();
            if (!string.IsNullOrEmpty(text))
                options.Add(text);
        }

        return options.Count > 0;
    }

    private static bool TrySplitStemAndInlineOptions(string text, out string stem, out List<string> options)
    {
        stem = text;
        options = [];
        var matches = OptionMarkerRegex().Matches(text);
        if (matches.Count < 2)
            return false;

        stem = text[..matches[0].Index].Trim();
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
            var opt = text[start..end].Trim();
            if (!string.IsNullOrEmpty(opt))
                options.Add(opt);
        }

        return !string.IsNullOrEmpty(stem) && options.Count >= 2;
    }

    [GeneratedRegex(@"^(?:[一二三四五六七八九十]+[、.．\s]+)?(?:填空题|选择题|单选题|判断题|名词解释|简答题|论述题)(?:[\(（：:\s]|$)")]
    private static partial Regex SectionHeaderRegex();

    [GeneratedRegex(@"(?:每[小]?题|各)\s*(\d+)\s*分")]
    private static partial Regex PerQuestionScoreRegex();

    [GeneratedRegex(@"^(?:\d+[、.．\)\）]\s*|[\(（]\d+[\)）]\s*)")]
    private static partial Regex QuestionNumberRegex();

    [GeneratedRegex(@"^[A-H](?:[、.．\)\）\s]+|(?=[\u4e00-\u9fff《“""]))")]
    private static partial Regex OptionStartRegex();

    [GeneratedRegex(@"(?:^|\s)[A-H](?:[、.．\)\）]\s*|(?=[\u4e00-\u9fff《“""]))")]
    private static partial Regex OptionMarkerRegex();
}
