using System.Text.Json;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.RealPapersViewModels;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Services;

public class RealPaperEditorService(
    WeChatExamDbContext context,
    RealPaperPublishing publishing)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static GradingStrategy DefaultGradingStrategy(QuestionType questionType) =>
        questionType is QuestionType.Choice or QuestionType.Bool
            ? GradingStrategy.ExactMatch
            : GradingStrategy.AiEval;

    public static List<string> ParseOptions(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(metadata);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("options", out var optionsEl) &&
                optionsEl.ValueKind == JsonValueKind.Array)
            {
                return optionsEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString() ?? string.Empty)
                    .ToList();
            }
        }
        catch (JsonException)
        {
            // Legacy non-JSON metadata is ignored gracefully.
        }

        return [];
    }

    public static string SerializeMetadata(QuestionType questionType, List<string>? options)
    {
        if (questionType != QuestionType.Choice)
            return string.Empty;

        var cleaned = (options ?? [])
            .Select(o => o.Trim())
            .Where(o => !string.IsNullOrEmpty(o))
            .ToList();

        return JsonSerializer.Serialize(new { options = cleaned }, JsonOptions);
    }

    public async Task<RealPaperWorkbenchResponse> GetWorkbenchAsync(
        Guid? institutionId,
        string? search,
        CancellationToken cancellationToken = default)
    {
        var institutions = await context.Institutions.AsNoTracking()
            .OrderBy(i => i.OrderIndex).ThenBy(i => i.Title).ThenBy(i => i.Id)
            .Select(i => new WorkbenchInstitutionDto(
                i.Id,
                i.Title,
                i.OrderIndex,
                context.RealPapers.Count(p => p.InstitutionId == i.Id),
                context.RealPapers.Count(p => p.InstitutionId == i.Id &&
                    (p.Status == PaperStatus.Publishable || p.Status == PaperStatus.Frozen) &&
                    context.PaperSnapshots.Any(s => s.RealPaperId == p.Id))))
            .ToListAsync(cancellationToken);

        var query = context.RealPapers.AsNoTracking();
        if (institutionId.HasValue)
            query = query.Where(p => p.InstitutionId == institutionId.Value);
        var trimmedSearch = search?.Trim();
        if (!string.IsNullOrEmpty(trimmedSearch))
            query = query.Where(p => p.Title.Contains(trimmedSearch));

        var rawPapers = await query
            .Include(p => p.Institution)
            .OrderByDescending(p => p.CreationTime).ThenBy(p => p.Id)
            .Select(p => new
            {
                p.Id,
                p.InstitutionId,
                InstitutionTitle = p.Institution.Title,
                p.Title,
                p.TimeLimit,
                p.Status,
                p.CreationTime,
                QuestionCount = context.RealPaperQuestions.Count(q => q.RealPaperId == p.Id),
                TotalScore = context.RealPaperQuestions.Where(q => q.RealPaperId == p.Id).Sum(q => (int?)q.Score) ?? 0,
                LatestSnapshot = context.PaperSnapshots
                    .Where(s => s.RealPaperId == p.Id)
                    .OrderByDescending(s => s.Version)
                    .Select(s => new { s.Id, s.Version })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        var papers = rawPapers.Select(p => new WorkbenchPaperSummaryDto(
            p.Id,
            p.InstitutionId,
            p.InstitutionTitle,
            p.Title,
            p.TimeLimit,
            p.Status,
            p.QuestionCount,
            p.TotalScore,
            p.LatestSnapshot?.Version,
            p.LatestSnapshot?.Id,
            p.CreationTime)).ToList();

        return new RealPaperWorkbenchResponse(institutions, papers);
    }

    public async Task<RealPaperEditorDto?> GetEditorPaperAsync(Guid paperId, CancellationToken cancellationToken = default)
    {
        var paper = await context.RealPapers.AsNoTracking()
            .Include(p => p.Institution)
            .SingleOrDefaultAsync(p => p.Id == paperId, cancellationToken);
        if (paper == null)
            return null;

        var latestSnapshot = await context.PaperSnapshots.AsNoTracking()
            .Where(s => s.RealPaperId == paperId)
            .OrderByDescending(s => s.Version)
            .Select(s => new { s.Id, s.Version })
            .FirstOrDefaultAsync(cancellationToken);

        var links = await context.RealPaperQuestions.AsNoTracking()
            .Where(l => l.RealPaperId == paperId)
            .Include(l => l.Question)
            .OrderBy(l => l.Order).ThenBy(l => l.QuestionId)
            .ToListAsync(cancellationToken);

        var questions = links.Select((l, index) => new EditorQuestionDto(
            l.QuestionId,
            l.Order > 0 ? l.Order : index + 1,
            l.Score,
            l.Question.QuestionType,
            l.Question.Content,
            ParseOptions(l.Question.Metadata),
            l.Question.StandardAnswer,
            l.Question.Explanation)).ToList();

        var issues = BuildHealthIssues(paper.Title, paper.TimeLimit, questions);

        return new RealPaperEditorDto(
            paper.Id,
            paper.InstitutionId,
            paper.Institution.Title,
            paper.Title,
            paper.TimeLimit,
            paper.Status,
            latestSnapshot != null,
            latestSnapshot?.Version,
            latestSnapshot?.Id,
            questions.Sum(q => q.Score),
            questions,
            issues);
    }

    public async Task<RealPaperEditorDto> CreateDraftAsync(
        CreateRealPaperDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await context.Institutions.AnyAsync(i => i.Id == request.InstitutionId, cancellationToken))
            throw new InvalidOperationException("Institution not found.");

        var title = request.Title.Trim();
        if (string.IsNullOrEmpty(title))
            throw new InvalidOperationException("Title is required.");

        var paper = new RealPaper
        {
            Title = title,
            InstitutionId = request.InstitutionId,
            TimeLimit = request.TimeLimit,
            Status = PaperStatus.Draft
        };
        context.RealPapers.Add(paper);
        await context.SaveChangesAsync(cancellationToken);

        return (await GetEditorPaperAsync(paper.Id, cancellationToken))!;
    }

    public async Task<RealPaperEditorDto?> SaveDraftAsync(
        Guid paperId,
        SaveRealPaperDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        var paper = await context.RealPapers.SingleOrDefaultAsync(p => p.Id == paperId, cancellationToken);
        if (paper == null)
            return null;
        if (paper.Status is not (PaperStatus.Draft or PaperStatus.Publishable))
            throw new InvalidOperationException("This paper is read only.");

        var title = request.Title.Trim();
        if (string.IsNullOrEmpty(title))
            throw new InvalidOperationException("Title is required.");

        var hasPublished = await context.PaperSnapshots.AnyAsync(s => s.RealPaperId == paperId, cancellationToken);
        if (request.InstitutionId.HasValue && request.InstitutionId.Value != paper.InstitutionId)
        {
            if (hasPublished)
                throw new InvalidOperationException("The institution cannot change after this paper has a published version.");
            if (!await context.Institutions.AnyAsync(i => i.Id == request.InstitutionId.Value, cancellationToken))
                throw new InvalidOperationException("Institution not found.");
            paper.InstitutionId = request.InstitutionId.Value;
        }

        paper.Title = title;
        paper.TimeLimit = request.TimeLimit;

        var defaultCategoryId = await context.QuestionCategories.AsNoTracking()
            .OrderBy(c => c.Id)
            .Select(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (defaultCategoryId == Guid.Empty && request.Questions.Count > 0)
            throw new InvalidOperationException("No question category exists in the database.");

        var existingLinks = await context.RealPaperQuestions
            .Where(l => l.RealPaperId == paperId)
            .Include(l => l.Question)
            .ToListAsync(cancellationToken);
        var existingByQuestionId = existingLinks.ToDictionary(l => l.QuestionId);

        var retainedQuestionIds = new HashSet<Guid>();
        var now = DateTime.UtcNow;

        for (var i = 0; i < request.Questions.Count; i++)
        {
            var item = request.Questions[i];
            var order = i + 1;
            var content = (item.Content ?? string.Empty).Trim();
            var standardAnswer = (item.StandardAnswer ?? string.Empty).Trim();
            var explanation = (item.Explanation ?? string.Empty).Trim();
            var metadata = SerializeMetadata(item.QuestionType, item.Options);
            var gradingStrategy = DefaultGradingStrategy(item.QuestionType);

            if (item.Id.HasValue && existingByQuestionId.TryGetValue(item.Id.Value, out var existingLink))
            {
                var q = existingLink.Question;
                q.Content = content;
                q.QuestionType = item.QuestionType;
                q.GradingStrategy = gradingStrategy;
                q.Metadata = metadata;
                q.StandardAnswer = standardAnswer;
                q.Explanation = explanation;
                q.LastUpdatedAt = now;

                existingLink.Order = order;
                existingLink.Score = item.Score;
                retainedQuestionIds.Add(q.Id);
            }
            else
            {
                var q = new Question
                {
                    Id = Guid.NewGuid(),
                    Content = content,
                    QuestionType = item.QuestionType,
                    GradingStrategy = gradingStrategy,
                    Metadata = metadata,
                    StandardAnswer = standardAnswer,
                    Explanation = explanation,
                    QuestionCategoryId = defaultCategoryId,
                    CreationTime = now,
                    LastUpdatedAt = now
                };
                context.Questions.Add(q);
                context.RealPaperQuestions.Add(new RealPaperQuestion
                {
                    RealPaperId = paperId,
                    QuestionId = q.Id,
                    Order = order,
                    Score = item.Score
                });
                retainedQuestionIds.Add(q.Id);
            }
        }

        foreach (var staleLink in existingLinks.Where(l => !retainedQuestionIds.Contains(l.QuestionId)))
        {
            context.RealPaperQuestions.Remove(staleLink);
        }

        await context.SaveChangesAsync(cancellationToken);
        return await GetEditorPaperAsync(paperId, cancellationToken);
    }

    public async Task<PublishRealPaperResultDto?> PublishAsync(Guid paperId, CancellationToken cancellationToken = default)
    {
        var paper = await context.RealPapers.SingleOrDefaultAsync(p => p.Id == paperId, cancellationToken);
        if (paper == null)
            return null;

        var snapshot = await publishing.PublishAsync(paper);
        var stats = await context.QuestionSnapshots.AsNoTracking()
            .Where(q => q.PaperSnapshotId == snapshot.Id)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), TotalScore = g.Sum(x => x.Score) })
            .FirstOrDefaultAsync(cancellationToken);

        return new PublishRealPaperResultDto(
            paper.Id,
            snapshot.Id,
            snapshot.Version,
            snapshot.Title,
            stats?.Count ?? 0,
            stats?.TotalScore ?? 0);
    }

    public async Task<RealPaperEditorDto?> CloneAsync(
        Guid sourcePaperId,
        string? newTitle,
        CancellationToken cancellationToken = default)
    {
        var source = await context.RealPapers.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == sourcePaperId, cancellationToken);
        if (source == null)
            return null;

        var sourceLinks = await context.RealPaperQuestions.AsNoTracking()
            .Where(l => l.RealPaperId == sourcePaperId)
            .Include(l => l.Question)
            .OrderBy(l => l.Order).ThenBy(l => l.QuestionId)
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        var cloneTitle = string.IsNullOrWhiteSpace(newTitle)
            ? $"{source.Title}（副本）"
            : newTitle.Trim();
        if (cloneTitle.Length > 200)
            cloneTitle = cloneTitle[..200];

        var clone = new RealPaper
        {
            Title = cloneTitle,
            InstitutionId = source.InstitutionId,
            TimeLimit = source.TimeLimit,
            Status = PaperStatus.Draft,
            CreationTime = now
        };
        context.RealPapers.Add(clone);

        foreach (var link in sourceLinks)
        {
            var copyQuestion = new Question
            {
                Id = Guid.NewGuid(),
                Content = link.Question.Content,
                QuestionType = link.Question.QuestionType,
                GradingStrategy = link.Question.GradingStrategy,
                Metadata = link.Question.Metadata,
                StandardAnswer = link.Question.StandardAnswer,
                Explanation = link.Question.Explanation,
                QuestionCategoryId = link.Question.QuestionCategoryId,
                CreationTime = now,
                LastUpdatedAt = now
            };
            context.Questions.Add(copyQuestion);
            context.RealPaperQuestions.Add(new RealPaperQuestion
            {
                RealPaperId = clone.Id,
                QuestionId = copyQuestion.Id,
                Order = link.Order,
                Score = link.Score
            });
        }

        await context.SaveChangesAsync(cancellationToken);
        return await GetEditorPaperAsync(clone.Id, cancellationToken);
    }

    public async Task<bool> UnpublishAsync(Guid paperId, CancellationToken cancellationToken = default)
    {
        var paper = await context.RealPapers.SingleOrDefaultAsync(p => p.Id == paperId, cancellationToken);
        if (paper == null)
            return false;

        paper.Status = PaperStatus.Draft;
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static List<EditorHealthIssueDto> BuildHealthIssues(
        string title,
        int timeLimit,
        List<EditorQuestionDto> questions)
    {
        var issues = new List<EditorHealthIssueDto>();
        if (string.IsNullOrWhiteSpace(title))
            issues.Add(new EditorHealthIssueDto(null, "error", "Paper title is required."));
        if (timeLimit <= 0)
            issues.Add(new EditorHealthIssueDto(null, "error", "Time limit must be positive."));
        if (questions.Count == 0)
            issues.Add(new EditorHealthIssueDto(null, "error", "Add at least one question before publishing."));

        foreach (var q in questions)
        {
            if (string.IsNullOrWhiteSpace(q.Content))
                issues.Add(new EditorHealthIssueDto(q.Order, "error", $"Question {q.Order}: content is empty."));
            if (q.Score <= 0)
                issues.Add(new EditorHealthIssueDto(q.Order, "error", $"Question {q.Order}: score must be positive."));
            if (string.IsNullOrWhiteSpace(q.StandardAnswer))
                issues.Add(new EditorHealthIssueDto(q.Order, "error", $"Question {q.Order}: standard answer is empty."));
            if (q.QuestionType == QuestionType.Choice)
            {
                if (q.Options.Count < 2)
                    issues.Add(new EditorHealthIssueDto(q.Order, "error", $"Question {q.Order}: choice question needs at least 2 options."));
                else if (!string.IsNullOrWhiteSpace(q.StandardAnswer) && !q.Options.Contains(q.StandardAnswer))
                    issues.Add(new EditorHealthIssueDto(q.Order, "warning", $"Question {q.Order}: standard answer does not match any option text."));
            }
        }

        return issues;
    }
}
