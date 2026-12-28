using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.VipProductsViewModels;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using MySqlConnector;
using Microsoft.Extensions.Options;
using Aiursoft.WeChatExam.Configuration;

namespace Aiursoft.WeChatExam.Controllers.Management;

[Authorize]
[LimitPerMin]
public class VipProductsController(
    IVipProductService vipProductService,
    ProductSalesService productSalesService,
    WeChatExamDbContext dbContext,
    IStringLocalizer<VipProductsController> localizer,
    VirtualPaymentGoodsCatalog goodsCatalog, IOptions<AppSettings> options) : Controller
{
    [Authorize(Policy = AppPermissionNames.CanReadVipProducts)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Payment Management",
        CascadedLinksIcon = "credit-card",
        CascadedLinksOrder = 70,
        LinkText = "VIP Products",
        LinkOrder = 0)]
    public async Task<IActionResult> Index(string? search, Guid? institutionId, Guid? totalCategoryId, bool showDisabled = false, int days = 30)
    {
        if (institutionId.HasValue && totalCategoryId.HasValue) return BadRequest();
        if (days is not (7 or 30 or 90)) return BadRequest();
        var course = totalCategoryId.HasValue
            ? await dbContext.TotalCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == totalCategoryId.Value) : null;
        if (totalCategoryId.HasValue && course == null) return NotFound();
        var products = await vipProductService.GetAllAsync();
        if (totalCategoryId.HasValue)
            products = products.Where(p => p.CoversCategory(totalCategoryId.Value)).ToList();

        if (institutionId.HasValue)
            products = products.Where(p => p.CoversInstitution(institutionId.Value)).ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            products = products
                .Where(p => p.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                            (p.TotalCategory?.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                            (p.Institution?.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                            p.GetCoveredTargetNames().Any(t => t.Contains(search, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        var enabledCount = products.Count(p => p.IsEnabled);
        var disabledCount = products.Count - enabledCount;
        var visibleProducts = products.Where(p => p.IsEnabled != showDisabled).ToList();
        var canReadSales = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanReadPaymentOrders);
        var sales = canReadSales
            ? await productSalesService.SummariesAsync(visibleProducts.Select(p => p.Id).ToList()) : [];
        visibleProducts = visibleProducts.OrderByDescending(p => sales.GetValueOrDefault(p.Id)?.RevenueInFen ?? 0)
            .ThenByDescending(p => sales.GetValueOrDefault(p.Id)?.PaidOrderCount ?? 0)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();

        ViewData["VirtualGoodsStates"] = await goodsCatalog.GetDisplayAsync(products);
        return this.StackView(new IndexViewModel
        {
            Products = visibleProducts,
            CanReadSales = canReadSales, Sales = sales,
            Trend = canReadSales
                ? await productSalesService.DailyTrendAsync(visibleProducts.Select(p => p.Id).ToList(), days, DateTime.UtcNow) : null,
            PayingBuyerCount = canReadSales
                ? await productSalesService.PayingBuyerCountAsync(visibleProducts.Select(p => p.Id).ToList()) : 0,
            SearchQuery = search,
            ShowDisabled = showDisabled,
            EnabledCount = enabledCount,
            DisabledCount = disabledCount,
            InstitutionId = institutionId, TotalCategoryId = totalCategoryId, ScopeTitle = course?.Title
        });
    }

    [Authorize(Policy = AppPermissionNames.CanReadVipProducts)]
    [Authorize(Policy = AppPermissionNames.CanReadPaymentOrders)]
    public async Task<IActionResult> Sales(Guid id, string kind = "paid", int page = 1, int days = 30)
    {
        if (kind is not ("paid" or "free" or "refunded") || days is not (7 or 30 or 90)) return BadRequest();
        var product = await vipProductService.GetByIdAsync(id);
        if (product == null) return NotFound();
        return this.StackView(await productSalesService.DetailsAsync(product, kind, page, days));
    }

    [Authorize(Policy = AppPermissionNames.CanAddVipProducts)]
    public async Task<IActionResult> Create(Guid? institutionId, Guid? totalCategoryId)
    {
        if (institutionId.HasValue && totalCategoryId.HasValue) return BadRequest();
        var categories = await dbContext.TotalCategories.OrderBy(c => c.Title).ToListAsync();
        if (totalCategoryId.HasValue && categories.All(c => c.Id != totalCategoryId.Value)) return NotFound();
        var selectedInstitution = institutionId.HasValue && await dbContext.Institutions.AnyAsync(i => i.Id == institutionId.Value)
            ? institutionId : null;
        return this.StackView(new CreateViewModel
        {
            Type = selectedInstitution.HasValue ? VipProductType.Institution : VipProductType.Category,
            InstitutionId = selectedInstitution,
            TotalCategoryId = totalCategoryId,
            TotalCategories = categories.Select(c => new SelectListItem(c.Title, c.Id.ToString())).ToList(),
            Institutions = await InstitutionOptionsAsync()
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanAddVipProducts)]
    public async Task<IActionResult> Create(CreateViewModel model)
    {
        ValidateGoodsName(model.Name);
        await ValidateTargetAsync(model.Type, model.TotalCategoryId, model.InstitutionId, model.BundleCategoryIds, model.BundleInstitutionIds);
        ValidateReferralSettings(model.PriceInFen, model.ReferralDiscountInFen, model.ReferralRewardInFen);
        if (!ModelState.IsValid)
        {
            var categories = await dbContext.TotalCategories.OrderBy(c => c.Title).ToListAsync();
            model.TotalCategories = categories.Select(c => new SelectListItem(c.Title, c.Id.ToString())).ToList();
            model.Institutions = await InstitutionOptionsAsync();
            return this.StackView(model);
        }

        await vipProductService.CreateAsync(
            model.Name,
            model.Type,
            model.TotalCategoryId,
            model.PriceInFen,
            model.DurationDays,
            model.InstitutionId,
            model.MaxPurchasesPerUser,
            model.BundleCategoryIds,
            model.BundleInstitutionIds,
            model.ReferralDiscountInFen,
            model.ReferralRewardInFen);
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = AppPermissionNames.CanEditVipProducts)]
    public async Task<IActionResult> Edit(Guid? id, string? checkReturnUrl = null)
    {
        ViewData["CheckReturnUrl"] = Url.IsLocalUrl(checkReturnUrl) ? checkReturnUrl : null;
        if (id == null) return NotFound();

        var product = await vipProductService.GetByIdAsync(id.Value);
        if (product == null) return NotFound();
        if (product.Type == VipProductType.RealExam) return NotFound();

        var categories = await dbContext.TotalCategories.OrderBy(c => c.Title).ToListAsync();
        ViewData["VirtualGoodsStates"] = await goodsCatalog.GetDisplayAsync([product]);
        return this.StackView(new EditViewModel
        {
            Id = product.Id,
            Name = product.Name,
            Type = product.Type,
            TotalCategoryId = product.TotalCategoryId,
            InstitutionId = product.InstitutionId,
            BundleCategoryIds = product.BundleCategories.Select(c => c.TotalCategoryId).ToList(),
            BundleInstitutionIds = product.BundleInstitutions.Select(i => i.InstitutionId).ToList(),
            TargetLocked = await vipProductService.HasPurchasesAsync(product.Id),
            PriceInFen = product.PriceInFen,
            DurationDays = product.DurationDays,
            MaxPurchasesPerUser = product.MaxPurchasesPerUser,
            ReferralDiscountInFen = product.ReferralDiscountInFen,
            ReferralRewardInFen = product.ReferralRewardInFen,
            IsEnabled = product.IsEnabled,
            TotalCategories = categories.Select(c => new SelectListItem(c.Title, c.Id.ToString())).ToList(),
            Institutions = await InstitutionOptionsAsync()
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditVipProducts)]
    public async Task<IActionResult> Edit(Guid id, EditViewModel model, string? checkReturnUrl = null)
    {
        ViewData["CheckReturnUrl"] = Url.IsLocalUrl(checkReturnUrl) ? checkReturnUrl : null;
        if (id != model.Id) return NotFound();
        var product = await vipProductService.GetByIdAsync(id);
        if (product == null) return NotFound();
        if (product.Type == VipProductType.RealExam) return NotFound();
        model.TargetLocked = await vipProductService.HasPurchasesAsync(id);
        ViewData["VirtualGoodsStates"] = await goodsCatalog.GetDisplayAsync([product]);
        if (model.TargetLocked)
        {
            var existingBundleCategories = product.BundleCategories.Select(c => c.TotalCategoryId).ToHashSet();
            var existingBundleInstitutions = product.BundleInstitutions.Select(i => i.InstitutionId).ToHashSet();
            var postedBundleCategories = model.Type == VipProductType.Bundle
                ? model.BundleCategoryIds.ToHashSet()
                : new HashSet<Guid>();
            var postedBundleInstitutions = model.Type == VipProductType.Bundle
                ? model.BundleInstitutionIds.ToHashSet()
                : new HashSet<Guid>();
            if (model.Type != product.Type ||
                model.TotalCategoryId != product.TotalCategoryId ||
                model.InstitutionId != product.InstitutionId ||
                !existingBundleCategories.SetEquals(postedBundleCategories) ||
                !existingBundleInstitutions.SetEquals(postedBundleInstitutions))
                ModelState.AddModelError(string.Empty, localizer["This product has orders or memberships. Create a new product to change its access scope."]);
            model.Type = product.Type;
            model.TotalCategoryId = product.TotalCategoryId;
            model.InstitutionId = product.InstitutionId;
            model.BundleCategoryIds = existingBundleCategories.ToList();
            model.BundleInstitutionIds = existingBundleInstitutions.ToList();
            ModelState.Remove(nameof(model.Type));
            ModelState.Remove(nameof(model.TotalCategoryId));
            ModelState.Remove(nameof(model.InstitutionId));
            ModelState.Remove(nameof(model.BundleCategoryIds));
            ModelState.Remove(nameof(model.BundleInstitutionIds));
        }
        ValidateGoodsName(model.Name);
        await ValidateTargetAsync(model.Type, model.TotalCategoryId, model.InstitutionId, model.BundleCategoryIds, model.BundleInstitutionIds);
        ValidateReferralSettings(model.PriceInFen, model.ReferralDiscountInFen, model.ReferralRewardInFen);
        if (!ModelState.IsValid)
        {
            var categories = await dbContext.TotalCategories.OrderBy(c => c.Title).ToListAsync();
            model.TotalCategories = categories.Select(c => new SelectListItem(c.Title, c.Id.ToString())).ToList();
            model.Institutions = await InstitutionOptionsAsync();
            return this.StackView(model);
        }

        try
        {
            await vipProductService.UpdateAsync(
                id,
                model.Name,
                model.Type,
                model.TotalCategoryId,
                model.PriceInFen,
                model.DurationDays,
                model.IsEnabled,
                model.InstitutionId,
                model.MaxPurchasesPerUser,
                model.BundleCategoryIds,
                model.BundleInstitutionIds,
                model.ReferralDiscountInFen,
                model.ReferralRewardInFen);
        }
        catch (InvalidOperationException)
        {
            ModelState.AddModelError(string.Empty, localizer["This product has orders or memberships. Create a new product to change its access scope."]);
            model.TotalCategories = await dbContext.TotalCategories.OrderBy(c => c.Title)
                .Select(c => new SelectListItem(c.Title, c.Id.ToString())).ToListAsync();
            model.Institutions = await InstitutionOptionsAsync();
            return this.StackView(model);
        }
        if (Url.IsLocalUrl(checkReturnUrl)) return LocalRedirect(checkReturnUrl);

        return RedirectToAction(nameof(Index));
    }

    private void ValidateGoodsName(string? name)
    {
        if (goodsCatalog.Enabled && !VirtualPaymentGoodsCatalog.IsValidGoodsName(name))
            ModelState.AddModelError("Name", localizer["WeChat product names must contain 1 to 20 letters, digits, hyphens (-), or underscores (_), with no spaces or special characters."]);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditVipProducts)]
    public async Task<IActionResult> RetryGoods(Guid id)
    {
        if (!goodsCatalog.Enabled) return NotFound();
        var product = await dbContext.VipProducts
            .Include(p => p.BundleCategories)
            .Include(p => p.BundleInstitutions)
            .AsSplitQuery()
            .SingleOrDefaultAsync(p => p.Id == id);
        if (product == null) return NotFound();
        var settings = options.Value.WeChat.VirtualPayment;
        var fingerprint = VirtualPaymentGoodsCatalog.Fingerprint(product, settings.GoodsSync.PictureUrl);
        var row = await dbContext.VirtualPaymentGoods.Where(g => g.SourceProductId == id &&
            g.AppId == options.Value.WeChat.AppId && g.Environment == settings.Environment &&
            g.OfferId == settings.OfferId && g.Fingerprint == fingerprint)
            .OrderByDescending(g => g.Attempt).FirstOrDefaultAsync();
        if (row?.State == VirtualGoodsState.Failed)
            product.VirtualGoodsRevision = Guid.NewGuid(); // New ID; never overwrite an existing platform item.
        else if (row != null && row.State != VirtualGoodsState.Published)
            row.NextAttemptAt = DateTime.UtcNow; // Recover the SAME uncertain task by querying it.
        await dbContext.SaveChangesAsync();
        return RedirectToAction(nameof(Edit), new { id });
    }

    private Task<List<SelectListItem>> InstitutionOptionsAsync() => dbContext.Institutions
        .OrderBy(i => i.OrderIndex).ThenBy(i => i.Title)
        .Select(i => new SelectListItem(i.Title, i.Id.ToString())).ToListAsync();

    private async Task ValidateTargetAsync(
        VipProductType type,
        Guid? totalCategoryId,
        Guid? institutionId,
        IReadOnlyCollection<Guid> bundleCategoryIds,
        IReadOnlyCollection<Guid> bundleInstitutionIds)
    {
        if (type is not (VipProductType.Category or VipProductType.Institution or VipProductType.Bundle))
            ModelState.AddModelError("Type", localizer["Invalid VIP product type."]);
        if (type == VipProductType.Category &&
            (!totalCategoryId.HasValue || !await dbContext.TotalCategories.AnyAsync(c => c.Id == totalCategoryId.Value)))
        {
            ModelState.AddModelError("TotalCategoryId", localizer["Select an existing total category."]);
        }
        if (type == VipProductType.Institution &&
            (!institutionId.HasValue || !await dbContext.Institutions.AnyAsync(i => i.Id == institutionId.Value)))
        {
            ModelState.AddModelError("InstitutionId", localizer["Select an existing institution."]);
        }
        if (type == VipProductType.Bundle)
        {
            var distinctCategories = bundleCategoryIds.Distinct().ToList();
            var distinctInstitutions = bundleInstitutionIds.Distinct().ToList();
            if (distinctCategories.Count == 0 && distinctInstitutions.Count == 0)
            {
                ModelState.AddModelError("BundleCategoryIds", localizer["Select at least one course or institution for the bundle."]);
            }
            else
            {
                if (distinctCategories.Count > 0 &&
                    await dbContext.TotalCategories.CountAsync(c => distinctCategories.Contains(c.Id)) != distinctCategories.Count)
                {
                    ModelState.AddModelError("BundleCategoryIds", localizer["Select existing total categories."]);
                }
                if (distinctInstitutions.Count > 0 &&
                    await dbContext.Institutions.CountAsync(i => distinctInstitutions.Contains(i.Id)) != distinctInstitutions.Count)
                {
                    ModelState.AddModelError("BundleInstitutionIds", localizer["Select existing institutions."]);
                }
            }
        }
    }

    private void ValidateReferralSettings(int priceInFen, int referralDiscountInFen, int referralRewardInFen)
    {
        if (referralDiscountInFen < 0)
            ModelState.AddModelError("ReferralDiscountInFen", localizer["Referral discount cannot be negative."]);
        else if (referralDiscountInFen > priceInFen)
            ModelState.AddModelError("ReferralDiscountInFen", localizer["Referral discount cannot exceed the product price."]);
        if (referralRewardInFen < 0)
            ModelState.AddModelError("ReferralRewardInFen", localizer["Referral reward cannot be negative."]);
    }

    [Authorize(Policy = AppPermissionNames.CanDeleteVipProducts)]
    public async Task<IActionResult> Delete(Guid? id)
    {
        if (id == null) return NotFound();

        var product = await vipProductService.GetByIdAsync(id.Value);
        if (product == null) return NotFound();

        return this.StackView(new DeleteViewModel
        {
            Product = product
        });
    }

    [HttpPost]
    [ActionName("Delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanDeleteVipProducts)]
    public async Task<IActionResult> DeleteConfirmed(Guid id)
    {
        try
        {
            await vipProductService.DeleteAsync(id);
        }
        catch (InvalidOperationException ex) when (ex.Message == "This product has orders or memberships. Disable it instead of deleting it.")
        {
            ModelState.AddModelError(string.Empty, localizer["This product has orders or memberships. Disable it instead of deleting it."]);
            return this.StackView(new DeleteViewModel { Product = (await vipProductService.GetByIdAsync(id))! }, nameof(Delete));
        }
        catch (Exception ex) when (
            ex is InvalidOperationException { Message: "This product has audit history. Disable it instead of deleting it." } ||
            ex is DbUpdateException { InnerException: MySqlException { Number: 1451 } mysql } &&
            mysql.Message.Contains("`FK_Changes_VipProducts_VipProductId`", StringComparison.Ordinal))
        {
            ModelState.AddModelError(string.Empty, localizer["This product has audit history. Disable it instead of deleting it."]);
            return this.StackView(new DeleteViewModel { Product = (await vipProductService.GetByIdAsync(id))! }, nameof(Delete));
        }
        return RedirectToAction(nameof(Index));
    }
}
