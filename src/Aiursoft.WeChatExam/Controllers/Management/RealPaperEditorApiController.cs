using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Models.RealPapersViewModels;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.WeChatExam.Controllers.Management;

[ApiController]
[Route("api/admin/real-paper-editor")]
[Authorize(Policy = AppPermissionNames.CanEditPapers)]
public class RealPaperEditorApiController(RealPaperEditorService editorService) : ControllerBase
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
            return BadRequest(new { Message = ex.Message });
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
            return BadRequest(new { Message = ex.Message });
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
            return BadRequest(new { Message = ex.Message });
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
}
