// ReSharper disable NotAccessedPositionalProperty.Global
using System.ComponentModel.DataAnnotations;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Models.RealPapersViewModels;

public record WorkbenchInstitutionDto(
    Guid Id,
    string Title,
    int OrderIndex,
    int TotalPaperCount,
    int PublishedPaperCount);

public record WorkbenchPaperSummaryDto(
    Guid Id,
    Guid InstitutionId,
    string InstitutionTitle,
    string Title,
    int TimeLimit,
    PaperStatus Status,
    int QuestionCount,
    int TotalScore,
    int? LatestVersion,
    Guid? LatestSnapshotId,
    DateTime CreationTime);

public record RealPaperWorkbenchResponse(
    List<WorkbenchInstitutionDto> Institutions,
    List<WorkbenchPaperSummaryDto> Papers);

public record EditorQuestionDto(
    Guid? Id,
    int Order,
    int Score,
    QuestionType QuestionType,
    string Content,
    List<string> Options,
    string StandardAnswer,
    string Explanation);

public record EditorHealthIssueDto(
    int? QuestionOrder,
    string Severity,
    string Message);

public record RealPaperEditorDto(
    Guid Id,
    Guid InstitutionId,
    string InstitutionTitle,
    string Title,
    int TimeLimit,
    PaperStatus Status,
    bool HasPublishedVersion,
    int? LatestVersion,
    Guid? LatestSnapshotId,
    int TotalScore,
    List<EditorQuestionDto> Questions,
    List<EditorHealthIssueDto> Issues);

public class CreateRealPaperDraftRequest
{
    [Required]
    public Guid InstitutionId { get; set; }

    [Required]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Range(1, 600)]
    public int TimeLimit { get; set; } = 180;
}

public class SaveEditorQuestionItem
{
    public Guid? Id { get; set; }

    [Range(1, 500)]
    public int Score { get; set; } = 10;

    public QuestionType QuestionType { get; set; } = QuestionType.ShortAnswer;

    [MaxLength(2000)]
    public string Content { get; set; } = string.Empty;

    public List<string>? Options { get; set; }

    [MaxLength(5000)]
    public string StandardAnswer { get; set; } = string.Empty;

    [MaxLength(3000)]
    public string Explanation { get; set; } = string.Empty;
}

public class SaveRealPaperDraftRequest
{
    [Required]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    public Guid? InstitutionId { get; set; }

    [Range(1, 600)]
    public int TimeLimit { get; set; } = 180;

    public List<SaveEditorQuestionItem> Questions { get; set; } = [];
}

public class CloneRealPaperRequest
{
    [MaxLength(200)]
    public string? Title { get; set; }
}

public record PublishRealPaperResultDto(
    Guid PaperId,
    Guid SnapshotId,
    int Version,
    string Title,
    int QuestionCount,
    int TotalScore);
