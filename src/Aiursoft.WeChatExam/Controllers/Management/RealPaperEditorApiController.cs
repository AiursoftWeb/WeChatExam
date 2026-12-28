using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Models.RealPapersViewModels;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.WeChatExam.Controllers.Management;

[ApiController]
[Route("api/admin/real-paper-editor")]
[Authorize(Policy = AppPermissionNames.CanEditPapers)]
public class RealPaperEditorApiController(
    RealPaperEditorService editorService,
    RealPaperAiCopilotService aiCopilot) : ControllerBase
{
    [HttpGet("workbench")]
    [ProducesResponseType(typeof(RealPaperWorkbenchResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Workbench(Guid? institutionId, string? search, CancellationToken cancellationToken)
    {
        var result = await editorService.GetWorkbenchAsync(institutionId, search, cancellationToken);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(RealPaperEditorDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var paper = await editorService.GetEditorPaperAsync(id, cancellationToken);
        return paper == null ? NotFound() : Ok(paper);
    }

    [HttpPost]
    [Authorize(Policy = AppPermissionNames.CanAddPapers)]
    [ProducesResponseType(typeof(RealPaperEditorDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateDraft(
        [FromBody] CreateRealPaperDraftRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var created = await editorService.CreateDraftAsync(request, cancellationToken);
            return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { ex.Message });
        }
    }

    [HttpPut("{id:guid}/draft")]
    [ProducesResponseType(typeof(RealPaperEditorDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveDraft(
        Guid id,
        [FromBody] SaveRealPaperDraftRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var updated = await editorService.SaveDraftAsync(id, request, cancellationToken);
            return updated == null ? NotFound() : Ok(updated);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { ex.Message });
        }
    }

    [HttpPost("{id:guid}/publish")]
    [ProducesResponseType(typeof(PublishRealPaperResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Publish(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var result = await editorService.PublishAsync(id, cancellationToken);
            return result == null ? NotFound() : Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { ex.Message });
        }
    }

    [HttpPost("{id:guid}/clone")]
    [Authorize(Policy = AppPermissionNames.CanAddPapers)]
    [ProducesResponseType(typeof(RealPaperEditorDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Clone(
        Guid id,
        [FromBody] CloneRealPaperRequest? request,
        CancellationToken cancellationToken)
    {
        var cloned = await editorService.CloneAsync(id, request?.Title, cancellationToken);
        return cloned == null ? NotFound() : CreatedAtAction(nameof(Get), new { id = cloned.Id }, cloned);
    }

    [HttpPost("{id:guid}/unpublish")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Unpublish(Guid id, CancellationToken cancellationToken)
    {
        var ok = await editorService.UnpublishAsync(id, cancellationToken);
        return ok ? Ok(new { Unpublished = true }) : NotFound();
    }

    [HttpPost("parse-import")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [ProducesResponseType(typeof(ParsedPaperImportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ParseImport(
        [FromForm] IFormFile? file,
        [FromForm] string? rawText,
        [FromForm] string? title)
    {
        try
        {
            var text = await ExtractTextAsync(file, rawText);
            if (string.IsNullOrWhiteSpace(text))
                return BadRequest(new { Message = "请上传 .docx/.txt 文件或粘贴试卷文字。" });

            var fallbackTitle = !string.IsNullOrWhiteSpace(title)
                ? title
                : (file != null ? Path.GetFileNameWithoutExtension(file.FileName) : null);
            var parsed = RealPaperImportParserService.ParseRawText(text, fallbackTitle);
            return Ok(parsed);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { ex.Message });
        }
    }

    [HttpPost("import-draft")]
    [Authorize(Policy = AppPermissionNames.CanAddPapers)]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [ProducesResponseType(typeof(RealPaperEditorDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ImportDraft(
        [FromForm] Guid institutionId,
        [FromForm] string? title,
        [FromForm] int timeLimit,
        [FromForm] IFormFile? file,
        [FromForm] string? rawText,
        CancellationToken cancellationToken)
    {
        try
        {
            var text = await ExtractTextAsync(file, rawText);
            if (string.IsNullOrWhiteSpace(text))
                return BadRequest(new { Message = "请上传 .docx/.txt 文件或粘贴试卷文字。" });

            var fallbackTitle = !string.IsNullOrWhiteSpace(title)
                ? title
                : (file != null ? Path.GetFileNameWithoutExtension(file.FileName) : null);
            var parsed = RealPaperImportParserService.ParseRawText(text, fallbackTitle);
            if (parsed.Questions.Count == 0)
                return BadRequest(new { Message = "未能从文档中识别出题目，请检查格式或改用空白新建。" });

            var created = await editorService.CreateDraftAsync(new CreateRealPaperDraftRequest
            {
                InstitutionId = institutionId,
                Title = !string.IsNullOrWhiteSpace(title) ? title.Trim() : parsed.SuggestedTitle,
                TimeLimit = timeLimit > 0 ? timeLimit : 180
            }, cancellationToken);

            var saved = await editorService.SaveDraftAsync(created.Id, new SaveRealPaperDraftRequest
            {
                Title = created.Title,
                TimeLimit = created.TimeLimit,
                Questions = parsed.Questions
            }, cancellationToken);

            return CreatedAtAction(nameof(Get), new { id = created.Id }, saved);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { ex.Message });
        }
    }

    [HttpPost("ai-generate-answer")]
    [ProducesResponseType(typeof(AiGenerateQuestionAnswerResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AiGenerateAnswer(
        [FromBody] AiGenerateQuestionAnswerRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await aiCopilot.GenerateAsync(request, cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { ex.Message });
        }
    }

    private static async Task<string> ExtractTextAsync(IFormFile? file, string? rawText)
    {
        if (file is { Length: > 0 })
        {
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext == ".docx")
            {
                await using var stream = file.OpenReadStream();
                return RealPaperImportParserService.ExtractDocxText(stream);
            }
            if (ext is ".txt" or ".md")
            {
                using var reader = new StreamReader(file.OpenReadStream());
                return await reader.ReadToEndAsync();
            }
            throw new InvalidOperationException("仅支持 .docx 或 .txt 文件。");
        }

        return rawText ?? string.Empty;
    }
}
