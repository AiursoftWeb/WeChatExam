using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.QuestionsViewModels;
using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Rendering;
using Newtonsoft.Json;

using Microsoft.Extensions.Localization;

namespace Aiursoft.WeChatExam.Controllers.Management;

/// <summary>
/// This controller is used to handle questions related actions like create, edit, delete, etc.
/// </summary>
[Authorize]
[LimitPerMin]
public class QuestionsController(
    WeChatExamDbContext context,
    KnowledgeExerciseValidation exerciseValidation,
    MockPaperValidation mockPaperValidation,
    RealPaperValidation realPaperValidation,
    ITagService tagService,
    IStringLocalizer<QuestionsController> localizer,
    EnumLocalizer enumLocalizer) : Controller
{
    // GET: questions
    [Authorize(Policy = AppPermissionNames.CanReadQuestions)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Question Bank Management",
        CascadedLinksIcon = "library-big",
        CascadedLinksOrder = 30,
        LinkText = "Questions",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(
        [FromQuery(Name = "mtql")] string? filterMtql,
        string? tag,
        Guid? totalCategoryId,
        QuestionType? questionType,
        DateTime? startDate,
        DateTime? endDate,
        string sortBy = "CreatedAt",
        string sortOrder = "desc",
        int page = 1,
        int pageSize = 20,
        string? period = null)
    {
        // Retired filters must not silently return an unfiltered question list.
        if (!ModelState.IsValid || Request.Query.ContainsKey("legacyCategoryId") || Request.Query.ContainsKey("categoryId")) return BadRequest();
        var query = context.Questions.AsQueryable();
        if (totalCategoryId.HasValue)
        {
            if (!await context.TotalCategories.AnyAsync(c => c.Id == totalCategoryId)) return NotFound();
            query = query.Where(q => q.QuestionCategory != null && q.QuestionCategory.TotalCategoryId == totalCategoryId);
        }

        if (!string.IsNullOrEmpty(period))
        {
            if (!Guid.TryParse(period, out var periodId)) return BadRequest();
            var selectedPeriod = await context.QuestionCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == periodId);
            if (selectedPeriod == null) return NotFound();
            if (totalCategoryId.HasValue && selectedPeriod.TotalCategoryId != totalCategoryId) return BadRequest();
            query = query.Where(q => q.QuestionCategoryId == periodId);
        }

        // Filter by QuestionType
        if (questionType.HasValue)
        {
            query = query.Where(q => q.QuestionType == questionType.Value);
        }

        // Filter by Date Range
        if (startDate.HasValue)
        {
            query = query.Where(q => q.CreationTime >= startDate.Value.ToUniversalTime());
        }
        if (endDate.HasValue)
        {
            // Add 1 day to include the end date
            query = query.Where(q => q.CreationTime < endDate.Value.AddDays(1).ToUniversalTime());
        }

        // Filter by MTQL (Priority) or Tag
        if (!string.IsNullOrWhiteSpace(filterMtql))
        {
            try
            {
                var tokens = MTQL.Services.Tokenizer.Tokenize(filterMtql);
                var rpn = MTQL.Services.Parser.ToRpn(tokens);
                var ast = MTQL.Services.AstBuilder.Build(rpn);
                var predicate = MTQL.Services.PredicateBuilder.Build(ast);
                query = query.Where(predicate);
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(nameof(IndexViewModel.FilterMtql), $"Invalid MTQL: {ex.Message}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(tag))
        {
            var normalizedTag = tag.Trim().ToUpperInvariant();
            query = query.Where(q => q.QuestionTags.Any(qt => qt.Tag.NormalizedName == normalizedTag));
        }

        // Sorting
        query = (sortBy, sortOrder.ToLowerInvariant()) switch
        {
            ("OrderIndex", "asc") => query.OrderBy(q => q.OrderIndex == null).ThenBy(q => q.OrderIndex).ThenBy(q => q.CreationTime),
            ("OrderIndex", "desc") => query.OrderBy(q => q.OrderIndex == null).ThenByDescending(q => q.OrderIndex).ThenByDescending(q => q.CreationTime),
            ("CreatedAt", "asc") => query.OrderBy(q => q.CreationTime),
            ("CreatedAt", "desc") => query.OrderByDescending(q => q.CreationTime),
            ("QuestionType", "asc") => query.OrderBy(q => q.QuestionType),
            ("QuestionType", "desc") => query.OrderByDescending(q => q.QuestionType),
            _ => query.OrderBy(q => q.OrderIndex == null).ThenBy(q => q.OrderIndex).ThenBy(q => q.CreationTime)
        };

        // Pagination
        var totalCount = await query.CountAsync();
        var questions = await query
            .Include(q => q.QuestionCategory).ThenInclude(c => c!.TotalCategory)
            .Include(q => q.QuestionTags)
            .ThenInclude(qt => qt.Tag)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        // Prepare Dropdown Options
        var questionTypeOptions = Enum.GetValues<QuestionType>()
            .Select(t => new SelectListItem
            {
                Value = t.ToString(),
                Text = enumLocalizer.GetQuestionType(t),
                Selected = questionType == t
            });

        var pageSizeOptions = new List<SelectListItem>
        {
            new SelectListItem { Value = "10", Text = "10", Selected = pageSize == 10 },
            new SelectListItem { Value = "20", Text = "20", Selected = pageSize == 20 },
            new SelectListItem { Value = "50", Text = "50", Selected = pageSize == 50 },
            new SelectListItem { Value = "100", Text = "100", Selected = pageSize == 100 }
        };

        return this.StackView(new IndexViewModel
        {
            Questions = questions,
            QuestionCategories = await GetQuestionCategories(),
            SelectedPeriod = period,
            TotalCategories = await context.TotalCategories.AsNoTracking().OrderBy(c => c.OrderIndex).ThenBy(c => c.Title).ToListAsync(),
            TotalCategoryId = totalCategoryId,

            // Pagination
            CurrentPage = page,
            PageSize = pageSize,
            TotalCount = totalCount,

            // Filters
            FilterQuestionType = questionType,
            FilterStartDate = startDate,
            FilterEndDate = endDate,
            FilterTag = tag,
            FilterMtql = filterMtql,

            // Sorting
            SortBy = sortBy,
            SortOrder = sortOrder,

            // Options
            QuestionTypeOptions = questionTypeOptions,
            PageSizeOptions = pageSizeOptions
        });
    }

    [Authorize(Policy = AppPermissionNames.CanReadQuestions)]
    public async Task<IActionResult> Search(string? mtql, QuestionType? questionType)
    {
        var query = context.Questions.AsQueryable();

        if (questionType.HasValue)
        {
            query = query.Where(q => q.QuestionType == questionType.Value);
        }

        if (!string.IsNullOrWhiteSpace(mtql))
        {
            try
            {
                var tokens = MTQL.Services.Tokenizer.Tokenize(mtql);
                var rpn = MTQL.Services.Parser.ToRpn(tokens);
                var ast = MTQL.Services.AstBuilder.Build(rpn);
                var predicate = MTQL.Services.PredicateBuilder.Build(ast);
                query = query.Where(predicate);
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = $"Invalid MTQL: {ex.Message}" });
            }
        }

        var questions = await query
            .OrderByDescending(q => q.CreationTime)
            .Take(50)
            .Select(q => new
            {
                q.Id,
                Content = q.Content.Length > 100 ? q.Content.Substring(0, 100) + "..." : q.Content,
                QuestionType = q.QuestionType.ToString()
            })
            .ToListAsync();

        return Json(questions);
    }

    // GET: questions/create
    [Authorize(Policy = AppPermissionNames.CanAddQuestions)]
    public async Task<IActionResult> Create(Guid? questionCategoryId, string? returnUrl, Guid? totalCategoryId)
    {
        if (!ModelState.IsValid) return BadRequest();
        var course = totalCategoryId.HasValue
            ? await context.TotalCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == totalCategoryId.Value) : null;
        if (totalCategoryId.HasValue && course == null) return NotFound();
        var questionCategories = await GetQuestionCategories(totalCategoryId);
        if (questionCategoryId.HasValue && totalCategoryId.HasValue && questionCategories.All(c => c.Id != questionCategoryId)) return BadRequest();
        var maxOrderIndex = await context.Questions
            .Where(q => q.OrderIndex.HasValue)
            .MaxAsync(q => q.OrderIndex);

        var model = new CreateViewModel
        {
            TotalCategoryId = totalCategoryId, Course = course,
            QuestionCategories = questionCategories,
            QuestionCategoryId = questionCategories.Any(c => c.Id == questionCategoryId) ? questionCategoryId : null,
            ReturnUrl = returnUrl,
            OrderIndex = (maxOrderIndex ?? 0) + 1,
            CurrentMaxOrderIndex = maxOrderIndex
        };

        return this.StackView(model);
    }

    // POST: questions
    [Authorize(Policy = AppPermissionNames.CanAddQuestions)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateViewModel model)
    {
        if (ModelState.TryGetValue(nameof(model.TotalCategoryId), out var courseState) && courseState.Errors.Count > 0) return BadRequest();
        model.Course = model.TotalCategoryId.HasValue
            ? await context.TotalCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == model.TotalCategoryId.Value) : null;
        if (model.TotalCategoryId.HasValue && model.Course == null) return NotFound();
        model.QuestionCategories = await GetQuestionCategories(model.TotalCategoryId);
        if (model.QuestionCategoryId.HasValue && model.QuestionCategories.All(c => c.Id != model.QuestionCategoryId))
            ModelState.AddModelError(nameof(model.QuestionCategoryId), localizer["Choose an existing period."]);
        if (!ModelState.IsValid)
        {
            return this.StackView(model);
        }

        // Handle Options and Metadata
        if (model.QuestionType == QuestionType.Choice || model.QuestionType == QuestionType.Bool)
        {
            model.Options = model.Options.Where(o => !string.IsNullOrWhiteSpace(o)).ToList();
            if (!model.Options.Any())
            {
                ModelState.AddModelError(nameof(model.Options), "Options are required for Choice and Bool questions.");
                return this.StackView(model);
            }

            if (!model.Options.Contains(model.StandardAnswer ?? string.Empty))
            {
                ModelState.AddModelError(nameof(model.StandardAnswer), "Standard Answer must be one of the options.");
                return this.StackView(model);
            }

            model.Metadata = JsonConvert.SerializeObject(new { options = model.Options });
        }
        else
        {
            model.Metadata = string.Empty;
        }

        var question = new Question
        {
            Id = Guid.NewGuid(),
            Content = model.Content,
            QuestionType = model.QuestionType,
            GradingStrategy = model.GradingStrategy,
            Metadata = model.Metadata ?? string.Empty,
            StandardAnswer = model.StandardAnswer ?? string.Empty,
            Explanation = model.Explanation ?? string.Empty,
            QuestionCategoryId = model.QuestionCategoryId!.Value,
            OrderIndex = model.OrderIndex
        };

        context.Questions.Add(question);
        await context.SaveChangesAsync();


        // Process tags
        if (!string.IsNullOrWhiteSpace(model.Tags))
        {
            var tagNames = model.Tags.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            foreach (var tagName in tagNames)
            {
                var tag = await tagService.AddTagAsync(tagName);
                await tagService.AddTagToQuestionAsync(question.Id, tag.Id);
            }
        }

        if (!string.IsNullOrWhiteSpace(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
        {
            return Redirect(model.ReturnUrl);
        }
        return RedirectToAction(nameof(Details), new { id = question.Id });
    }

    private Task<List<QuestionCategory>> GetQuestionCategories(Guid? totalCategoryId = null) => context.QuestionCategories.AsNoTracking()
        .Where(c => !totalCategoryId.HasValue || c.TotalCategoryId == totalCategoryId.Value)
        .Include(c => c.TotalCategory)
        .OrderBy(c => c.TotalCategory!.OrderIndex).ThenBy(c => c.TotalCategoryId)
        .ThenBy(c => c.OrderIndex).ThenBy(c => c.Title).ThenBy(c => c.Id).ToListAsync();

    [Authorize(Policy = AppPermissionNames.CanEditQuestions)]
    public async Task<IActionResult> Period(Guid id, string? returnUrl)
    {
        var question = await context.Questions.AsNoTracking().SingleOrDefaultAsync(q => q.Id == id);
        if (question == null) return NotFound();
        return this.StackView(new PeriodViewModel
        {
            Id = id, Content = question.Content, QuestionCategoryId = question.QuestionCategoryId,
            Periods = await GetQuestionCategories(), ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditQuestions)]
    public async Task<IActionResult> Period(Guid id, PeriodViewModel model)
    {
        if (id != model.Id) return NotFound();
        var question = await context.Questions.SingleOrDefaultAsync(q => q.Id == id);
        if (question == null) return NotFound();
        model.Content = question.Content;
        model.ReturnUrl = Url.IsLocalUrl(model.ReturnUrl) ? model.ReturnUrl : null;
        model.Periods = await GetQuestionCategories();
        if (model.QuestionCategoryId.HasValue && model.Periods.All(c => c.Id != model.QuestionCategoryId))
        {
            ModelState.AddModelError(nameof(model.QuestionCategoryId), localizer["Choose an existing period."]);
        }
        if (model.QuestionCategoryId.HasValue)
        {
            var error = await exerciseValidation.ValidateQuestionPeriodsAsync(new Dictionary<Guid, Guid> { [id] = model.QuestionCategoryId.Value })
                ?? await mockPaperValidation.ValidateQuestionPeriodsAsync(new Dictionary<Guid, Guid> { [id] = model.QuestionCategoryId.Value });
            if (error != null) ModelState.AddModelError(nameof(model.QuestionCategoryId), error);
        }
        if (!ModelState.IsValid) return this.StackView(model);

        // Classification is reviewed independently of content and legacy pricing.
        // Never infer a period from a tag name or silently rewrite legacy fields.
        question.QuestionCategoryId = model.QuestionCategoryId!.Value;
        await context.SaveChangesAsync();
        if (model.ReturnUrl != null) return LocalRedirect(model.ReturnUrl);
        return RedirectToAction(nameof(Details), new { id });
    }

    // GET: questions/{id}
    [Authorize(Policy = AppPermissionNames.CanReadQuestions)]
    public async Task<IActionResult> Details(Guid? id, string? returnUrl)
    {
        if (id == null) return NotFound();

        var question = await context.Questions
            .Include(q => q.QuestionCategory).ThenInclude(c => c!.TotalCategory)
            .Include(q => q.QuestionTags)
            .ThenInclude(qt => qt.Tag)
            .FirstOrDefaultAsync(q => q.Id == id);

        if (question == null) return NotFound();

        return this.StackView(new DetailsViewModel
        {
            Question = question,
            ReturnUrl = returnUrl
        });
    }

    // GET: questions/{id}/edit
    [Authorize(Policy = AppPermissionNames.CanEditQuestions)]
    public async Task<IActionResult> Edit(Guid? id, string? returnUrl, string? checkReturnUrl = null)
    {
        ViewData["CheckReturnUrl"] = Url.IsLocalUrl(checkReturnUrl) ? checkReturnUrl : null;
        if (id == null) return NotFound();

        var question = await context.Questions.FindAsync(id);
        if (question == null) return NotFound();

        var questionCategories = await GetQuestionCategories();
        var tags = await tagService.GetTagsForQuestionAsync(id.Value);
        var maxOrderIndex = await context.Questions
            .Where(q => q.OrderIndex.HasValue)
            .MaxAsync(q => q.OrderIndex);

        var model = new EditViewModel
        {
            Id = id.Value,
            Content = question.Content,
            QuestionType = question.QuestionType,
            GradingStrategy = question.GradingStrategy,
            Metadata = question.Metadata,
            StandardAnswer = question.StandardAnswer,
            Explanation = question.Explanation,
            QuestionCategoryId = question.QuestionCategoryId,
            QuestionCategories = questionCategories,
            Tags = string.Join(" ", tags.Select(t => t.DisplayName)),
            ReturnUrl = returnUrl,
            OrderIndex = question.OrderIndex,
            CurrentMaxOrderIndex = maxOrderIndex
        };

        // Deserialize Metadata to Options
        if (!string.IsNullOrWhiteSpace(question.Metadata) &&
            (question.QuestionType == QuestionType.Choice || question.QuestionType == QuestionType.Bool))
        {
            try
            {
                var definition = new { options = new List<string>() };
                var metadataObj = JsonConvert.DeserializeAnonymousType(question.Metadata, definition);
                model.Options = metadataObj?.options ?? new List<string>();
            }
            catch
            {
                // Ignore parsing errors, options will be empty
            }
        }

        return this.StackView(model);
    }

    // POST: questions/{id}
    [Authorize(Policy = AppPermissionNames.CanEditQuestions)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Guid id, EditViewModel model, string? checkReturnUrl = null)
    {
        ViewData["CheckReturnUrl"] = Url.IsLocalUrl(checkReturnUrl) ? checkReturnUrl : null;
        if (id != model.Id) return NotFound();

        if (!ModelState.IsValid)
        {
            model.QuestionCategories = await GetQuestionCategories();
            return this.StackView(model);
        }

        // Handle Options and Metadata
        if (model.QuestionType == QuestionType.Choice || model.QuestionType == QuestionType.Bool)
        {
            model.Options = model.Options.Where(o => !string.IsNullOrWhiteSpace(o)).ToList();
            if (!model.Options.Any())
            {
                ModelState.AddModelError(nameof(model.Options), "Options are required for Choice and Bool questions.");
                model.QuestionCategories = await GetQuestionCategories();
                return this.StackView(model);
            }

            if (!model.Options.Contains(model.StandardAnswer ?? string.Empty))
            {
                 ModelState.AddModelError(nameof(model.StandardAnswer), "Standard Answer must be one of the options.");
                 model.QuestionCategories = await GetQuestionCategories();
                 return this.StackView(model);
            }

            model.Metadata = JsonConvert.SerializeObject(new { options = model.Options });
        }
        else
        {
            model.Metadata = string.Empty;
        }

        var question = await context.Questions.FindAsync(id);
        if (question == null) return NotFound();

        // Changing a linked choice to a text question would break the knowledge card.
        // Leave pre-existing text links alone so unrelated edits remain possible.
        if (model.QuestionType != QuestionType.Choice && model.QuestionType != question.QuestionType &&
            await context.KnowledgePointQuestions.AnyAsync(k => k.QuestionId == id))
        {
            ModelState.AddModelError(nameof(model.QuestionType), exerciseValidation.ChoiceOnly());
            model.QuestionCategories = await GetQuestionCategories();
            return this.StackView(model);
        }

        if (!await context.QuestionCategories.AnyAsync(c => c.Id == model.QuestionCategoryId))
        {
            ModelState.AddModelError(nameof(model.QuestionCategoryId), localizer["Choose an existing period."]);
            model.QuestionCategories = await GetQuestionCategories();
            return this.StackView(model);
        }

        var exerciseError = await exerciseValidation.ValidateQuestionPeriodsAsync(new Dictionary<Guid, Guid> { [id] = model.QuestionCategoryId!.Value })
                ?? await mockPaperValidation.ValidateQuestionPeriodsAsync(new Dictionary<Guid, Guid> { [id] = model.QuestionCategoryId!.Value });
        if (exerciseError != null)
        {
            ModelState.AddModelError(nameof(model.QuestionCategoryId), exerciseError);
            model.QuestionCategories = await GetQuestionCategories();
            return this.StackView(model);
        }

        question.Content = model.Content;
        question.QuestionType = model.QuestionType;
        question.GradingStrategy = model.GradingStrategy;
        question.Metadata = model.Metadata ?? string.Empty;
        question.StandardAnswer = model.StandardAnswer ?? string.Empty;
        question.Explanation = model.Explanation ?? string.Empty;
        // Legacy category consumers migrate separately. Never let this form overwrite
        // that field or make teachers maintain two competing classifications.
        question.QuestionCategoryId = model.QuestionCategoryId!.Value;
        question.OrderIndex = model.OrderIndex;

        await context.SaveChangesAsync();

        // Process tags
        if (!string.IsNullOrWhiteSpace(model.Tags))
        {
            var tagNames = model.Tags.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            var currentTags = await tagService.GetTagsForQuestionAsync(id);

            // Remove tags not in new list
            foreach (var t in currentTags)
            {
                if (!tagNames.Contains(t.DisplayName))
                {
                    await tagService.RemoveTagFromQuestionAsync(id, t.Id);
                }
            }

            // Add new tags
            foreach (var tagName in tagNames)
            {
                if (!currentTags.Any(t => t.DisplayName == tagName))
                {
                    var tag = await tagService.AddTagAsync(tagName);
                    await tagService.AddTagToQuestionAsync(id, tag.Id);
                }
            }
        }

        if (Url.IsLocalUrl(checkReturnUrl)) return LocalRedirect(checkReturnUrl);

        if (!string.IsNullOrWhiteSpace(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
        {
            return Redirect(model.ReturnUrl);
        }
        return RedirectToAction(nameof(Details), new { id = question.Id });
    }

    // GET: questions/{id}/delete
    [Authorize(Policy = AppPermissionNames.CanDeleteQuestions)]
    public async Task<IActionResult> Delete(Guid? id, string? returnUrl)
    {
        if (id == null) return NotFound();

        var question = await context.Questions
            .Include(q => q.QuestionCategory).ThenInclude(c => c!.TotalCategory)
            .FirstOrDefaultAsync(q => q.Id == id);

        if (question == null) return NotFound();

        return this.StackView(new DeleteViewModel
        {
            Question = question,
            ReturnUrl = returnUrl
        });
    }

    // POST: questions/{id}/delete
    [Authorize(Policy = AppPermissionNames.CanDeleteQuestions)]
    [HttpPost]
    [ActionName("Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(Guid id, string? returnUrl)
    {
        var question = await context.Questions.Include(q => q.QuestionCategory).ThenInclude(c => c!.TotalCategory)
            .SingleOrDefaultAsync(q => q.Id == id);
        if (question == null) return NotFound();

        var deletionError = await mockPaperValidation.ValidateDeletionAsync([id])
            ?? await realPaperValidation.ValidateDeletionAsync([id]);
        if (deletionError != null)
        {
            ModelState.AddModelError(string.Empty, deletionError);
            return this.StackView(new DeleteViewModel { Question = question, ReturnUrl = returnUrl }, "Delete");
        }

        var questionCategoryId = question.QuestionCategoryId;

        context.Questions.Remove(question);
        await context.SaveChangesAsync();

        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return Redirect(returnUrl);
        }
        return RedirectToAction(nameof(Index), new { period = questionCategoryId });
    }

    // POST: questions/batch-delete
    [Authorize(Policy = AppPermissionNames.CanDeleteQuestions)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BatchDelete([FromBody] BatchDeleteRequest request)
    {
        if (!request.QuestionIds.Any())
        {
            return BadRequest("No questions selected for deletion.");
        }

        var deletionError = await mockPaperValidation.ValidateDeletionAsync(request.QuestionIds)
            ?? await realPaperValidation.ValidateDeletionAsync(request.QuestionIds);
        if (deletionError != null) return BadRequest(deletionError);

        var questionsToDelete = await context.Questions
            .Where(q => request.QuestionIds.Contains(q.Id))
            .ToListAsync();

        if (questionsToDelete.Any())
        {
            context.Questions.RemoveRange(questionsToDelete);
            await context.SaveChangesAsync();
        }

        return Json(new BatchDeleteResult
        {
            DeletedCount = questionsToDelete.Count,
            DeletedIds = questionsToDelete.Select(q => q.Id).ToArray()
        });
    }
}
