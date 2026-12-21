using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.VipMembersViewModels;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.WeChatExam.Controllers.Management;

[Authorize]
[LimitPerMin]
public class VipMembersController(
    WeChatExamDbContext dbContext,
    UserManager<User> userManager,
    ChangeService changeService,
    IStringLocalizer<VipMembersController> localizer) : Controller
{
    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Payment Management",
        CascadedLinksIcon = "credit-card",
        CascadedLinksOrder = 70,
        LinkText = "VIP Members",
        LinkOrder = 2)]
    public async Task<IActionResult> Index(string? userId, string? search, int page = 1, int pageSize = 15)
    {
        var query = dbContext.VipMemberships
            .Include(v => v.User)
            .Include(v => v.VipProduct)
            .AsQueryable();

        User? targetUser = null;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            targetUser = await userManager.FindByIdAsync(userId);
            if (targetUser != null)
            {
                query = query.Where(v => v.UserId == userId);
            }
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(v =>
                (v.User != null && (v.User.UserName!.Contains(search) || v.User.DisplayName.Contains(search))) ||
                (v.VipProduct != null && v.VipProduct.Name.Contains(search))
            );
        }

        var totalCount = await query.CountAsync();
        var memberships = await query.OrderByDescending(v => v.EndTime)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return this.StackView(new IndexViewModel
        {
            VipMembers = memberships,
            SearchQuery = search,
            UserId = userId,
            TargetUser = targetUser,
            TotalCount = totalCount,
            CurrentPage = page,
            PageSize = pageSize
        });
    }

    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    [HttpGet]
    public async Task<IActionResult> SearchUsers(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Json(new List<object>());
        }

        var users = await userManager.Users
            .Where(u => (u.UserName != null && u.UserName.Contains(query)) || u.DisplayName.Contains(query) || (u.Email != null && u.Email.Contains(query)))
            .Take(10)
            .Select(u => new { u.Id, u.UserName, u.DisplayName, u.Email })
            .ToListAsync();

        return Json(users);
    }

    private SelectListItem ToProductOption(VipProduct product)
    {
        var typeLabel = product.Type switch
        {
            VipProductType.Bundle => localizer["Bundle VIP"].Value,
            VipProductType.Institution => localizer["Institution VIP"].Value,
            _ => localizer["Total Category VIP"].Value
        };
        var statusSuffix = product.IsEnabled ? string.Empty : $" [{localizer["Disabled"].Value}]";
        return new SelectListItem($"[{typeLabel}] {product.Name} ({product.DurationDays} {localizer["days"].Value}){statusSuffix}", product.Id.ToString());
    }

    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    public async Task<IActionResult> Create(string? userId)
    {
        var products = await dbContext.VipProducts
            .Where(p => p.Type == VipProductType.Category || p.Type == VipProductType.Institution || p.Type == VipProductType.Bundle)
            .OrderByDescending(p => p.IsEnabled)
            .ThenBy(p => p.Type == VipProductType.Bundle ? 0 : 1)
            .ThenBy(p => p.Name).ToListAsync();
        var model = new CreateViewModel
        {
            VipProducts = products.Select(ToProductOption).ToList(),
            StartTime = DateTime.UtcNow,
            EndTime = DateTime.UtcNow.AddYears(1)
        };

        if (!string.IsNullOrWhiteSpace(userId))
        {
            var user = await userManager.FindByIdAsync(userId);
            if (user != null)
            {
                model.UserId = user.Id;
                model.UserName = user.DisplayName;
            }
        }

        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    public async Task<IActionResult> Create(CreateViewModel model)
    {
        var user = await userManager.FindByIdAsync(model.UserId);
        if (user == null)
        {
            ModelState.AddModelError(nameof(model.UserId), "User not found.");
        }
        if (!await dbContext.VipProducts.AnyAsync(p => p.Id == model.VipProductId &&
            (p.Type == VipProductType.Category || p.Type == VipProductType.Institution || p.Type == VipProductType.Bundle)))
        {
            ModelState.AddModelError(nameof(model.VipProductId), "Select an available VIP product.");
        }

        if (!ModelState.IsValid)
        {
            var products = await dbContext.VipProducts
                .Where(p => p.Type == VipProductType.Category || p.Type == VipProductType.Institution || p.Type == VipProductType.Bundle)
                .OrderByDescending(p => p.IsEnabled)
                .ThenBy(p => p.Type == VipProductType.Bundle ? 0 : 1)
                .ThenBy(p => p.Name).ToListAsync();
            model.VipProducts = products.Select(ToProductOption).ToList();
            if (user != null) model.UserName = user.DisplayName;
            return this.StackView(model);
        }

        var membership = new VipMembership
        {
            UserId = model.UserId,
            VipProductId = model.VipProductId,
            StartTime = DateTime.SpecifyKind(model.StartTime, DateTimeKind.Utc),
            EndTime = DateTime.SpecifyKind(model.EndTime, DateTimeKind.Utc)
        };

        dbContext.VipMemberships.Add(membership);
        await dbContext.SaveChangesAsync();

        await changeService.RecordChange(
            type: ChangeType.VipActivatedViaAdmin,
            targetUserId: membership.UserId,
            triggerUserId: userManager.GetUserId(User),
            vipProductId: membership.VipProductId,
            details: $"Manually created by admin. Start: {membership.StartTime}, End: {membership.EndTime}"
        );

        return RedirectToAction(nameof(Index), new { userId = model.UserId });
    }

    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    public async Task<IActionResult> Edit(Guid? id)
    {
        if (id == null) return NotFound();

        var membership = await dbContext.VipMemberships
            .Include(v => v.User)
            .Include(v => v.VipProduct)
            .FirstOrDefaultAsync(v => v.Id == id.Value);

        if (membership == null) return NotFound();

        return this.StackView(new EditViewModel
        {
            Id = membership.Id,
            StartTime = membership.StartTime,
            EndTime = membership.EndTime,
            UserName = membership.User?.DisplayName,
            ProductName = membership.VipProduct?.Name
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    public async Task<IActionResult> Edit(Guid id, EditViewModel model)
    {
        if (!ModelState.IsValid)
        {
            return this.StackView(model);
        }

        var membership = await dbContext.VipMemberships.FirstOrDefaultAsync(v => v.Id == id);
        if (membership == null) return NotFound();

        membership.StartTime = DateTime.SpecifyKind(model.StartTime, DateTimeKind.Utc);
        membership.EndTime = DateTime.SpecifyKind(model.EndTime, DateTimeKind.Utc);

        await dbContext.SaveChangesAsync();

        await changeService.RecordChange(
            type: ChangeType.VipActivatedViaAdmin,
            targetUserId: membership.UserId,
            triggerUserId: userManager.GetUserId(User),
            vipProductId: membership.VipProductId,
            details: $"Manually edited by admin. New Start: {membership.StartTime}, New End: {membership.EndTime}"
        );

        return RedirectToAction(nameof(Index), new { userId = membership.UserId });
    }

    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    public async Task<IActionResult> Delete(Guid? id)
    {
        if (id == null) return NotFound();

        var membership = await dbContext.VipMemberships
            .Include(v => v.User)
            .Include(v => v.VipProduct)
            .FirstOrDefaultAsync(v => v.Id == id.Value);

        if (membership == null) return NotFound();

        return this.StackView(new DeleteViewModel
        {
            VipMembership = membership
        });
    }

    [HttpPost]
    [ActionName("Delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageVipMembers)]
    public async Task<IActionResult> DeleteConfirmed(Guid id)
    {
        var membership = await dbContext.VipMemberships.FirstOrDefaultAsync(v => v.Id == id);
        if (membership == null) return NotFound();

        dbContext.VipMemberships.Remove(membership);
        await dbContext.SaveChangesAsync();

        return RedirectToAction(nameof(Index), new { userId = membership.UserId });
    }
}
