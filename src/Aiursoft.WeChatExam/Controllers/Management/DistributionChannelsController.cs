using System.Globalization;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Models.DistributionChannelsViewModels;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Aiursoft.WeChatExam.Controllers.Management;

[Authorize]
[LimitPerMin]
public class DistributionChannelsController(
    IDistributionChannelService distributionChannelService,
    ICouponService couponService,
    IVipProductService vipProductService,
    SelfServiceReferralService selfServiceReferralService,
    IMiniProgramQrCodeService qrCodeService,
    IOptions<AppSettings> appSettings,
    WeChatExamDbContext dbContext,
    IAuthorizationService authorizationService,
    IStringLocalizer<DistributionChannelsController> localizer,
    ILogger<DistributionChannelsController> logger) : Controller
{
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Marketing Management",
        CascadedLinksIcon = "megaphone",
        CascadedLinksOrder = 80,
        LinkText = "Distribution Channels",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(string? search, string tab = "agency")
    {
        var activeTab = string.Equals(tab, "selfservice", StringComparison.OrdinalIgnoreCase)
            ? "selfservice"
            : "agency";
        var allChannels = await distributionChannelService.GetAllAsync();
        var agencyCount = allChannels.Count(c => !c.IsSelfService);
        var selfServiceCount = allChannels.Count(c => c.IsSelfService);

        var channels = allChannels
            .Where(c => activeTab == "selfservice" ? c.IsSelfService : !c.IsSelfService)
            .ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var trimmed = search.Trim();
            channels = channels
                .Where(c => c.AgencyName.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                            (c.OwnerUser?.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false) ||
                            (c.PayoutContact?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false) ||
                            c.Coupons.Any(co => co.Code.Contains(trimmed, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        var channelStats = new Dictionary<Guid, ChannelStats>();
        foreach (var channel in channels)
        {
            channelStats[channel.Id] = await distributionChannelService.GetStatsAsync(channel.Id);
        }

        return this.StackView(new IndexViewModel
        {
            Channels = channels,
            ChannelStats = channelStats,
            SearchQuery = search,
            ActiveTab = activeTab,
            AgencyChannelCount = agencyCount,
            SelfServiceChannelCount = selfServiceCount
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Marketing Management",
        CascadedLinksIcon = "megaphone",
        CascadedLinksOrder = 80,
        LinkText = "Referral Settlement",
        LinkOrder = 2)]
    public async Task<IActionResult> ReferralSettlement(string? month, string? search)
    {
        if (!(await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadPaymentOrders)).Succeeded)
        {
            return Forbid();
        }

        var (year, monthNum, monthLabel) = ResolveSettlementMonth(month);
        var report = await selfServiceReferralService.BuildMonthlySettlementAsync(year, monthNum, search);
        return this.StackView(new ReferralSettlementViewModel
        {
            Report = report,
            Month = monthLabel,
            Search = search?.Trim()
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    [Authorize(Policy = AppPermissionNames.CanReadPaymentOrders)]
    public async Task<IActionResult> ExportReferralSettlementSummary(string? month, string? search)
    {
        var (year, monthNum, monthLabel) = ResolveSettlementMonth(month);
        var report = await selfServiceReferralService.BuildMonthlySettlementAsync(year, monthNum, search);
        var bytes = CsvExportHelper.BuildReferralSettlementSummaryCsv(report);
        return File(bytes, "text/csv; charset=utf-8", $"referral-settlement-summary-{monthLabel}.csv");
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    [Authorize(Policy = AppPermissionNames.CanReadPaymentOrders)]
    public async Task<IActionResult> ExportReferralSettlementOrders(string? month, string? search)
    {
        var (year, monthNum, monthLabel) = ResolveSettlementMonth(month);
        var report = await selfServiceReferralService.BuildMonthlySettlementAsync(year, monthNum, search);
        var bytes = CsvExportHelper.BuildReferralSettlementOrdersCsv(report);
        return File(bytes, "text/csv; charset=utf-8", $"referral-settlement-orders-{monthLabel}.csv");
    }

    private static (int Year, int Month, string MonthLabel) ResolveSettlementMonth(string? month)
    {
        if (!string.IsNullOrWhiteSpace(month) &&
            DateOnly.TryParseExact(month.Trim() + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) &&
            parsed.Year is >= 2000 and <= 2100)
        {
            return (parsed.Year, parsed.Month, $"{parsed.Year:D4}-{parsed.Month:D2}");
        }

        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SelfServiceReferralService.ShanghaiTimeZone);
        return (localNow.Year, localNow.Month, $"{localNow.Year:D4}-{localNow.Month:D2}");
    }

    [Authorize(Policy = AppPermissionNames.CanAddDistributionChannels)]
    public IActionResult Create()
    {
        return this.StackView(new CreateViewModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanAddDistributionChannels)]
    public async Task<IActionResult> Create(CreateViewModel model)
    {
        if (!ModelState.IsValid)
        {
            return this.StackView(model);
        }

        await distributionChannelService.CreateAsync(model.AgencyName);
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    public async Task<IActionResult> Details(Guid? id, string? returnUrl = null)
    {
        if (id == null) return NotFound();

        var channel = await distributionChannelService.GetByIdAsync(id.Value);
        if (channel == null) return NotFound();

        var stats = await distributionChannelService.GetStatsAsync(id.Value);

        var couponCounts = new Dictionary<Guid, int>();
        if ((await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadPaymentOrders)).Succeeded)
        {
            var couponIds = channel.Coupons.Select(c => c.Id).ToArray();
            couponCounts = await dbContext.PaymentOrders.AsNoTracking()
                .Where(o => o.Status == PaymentOrderStatus.Paid && o.CouponId.HasValue && couponIds.Contains(o.CouponId.Value))
                .GroupBy(o => o.CouponId!.Value)
                .Select(g => new { Id = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Id, g => g.Count);
        }

        return this.StackView(new DetailsViewModel
        {
            Channel = channel,
            Stats = stats,
            CouponPaidOrderCounts = couponCounts,
            ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null
        });
    }

    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    [Authorize(Policy = AppPermissionNames.CanReadPaymentOrders)]
    public async Task<IActionResult> CouponDetails(Guid id, DateOnly? from, DateOnly? to, string? search, int page = 1, string timeZone = "Asia/Shanghai")
    {
        var coupon = await dbContext.Coupons.AsNoTracking()
            .Include(c => c.DistributionChannel)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (coupon == null) return NotFound();

        var filterWindow = ResolveDateWindow(from, to, timeZone);
        if (filterWindow.ErrorMessage != null)
        {
            ModelState.AddModelError(nameof(from), filterWindow.ErrorMessage);
        }

        // The order's actual coupon and settlement values are authoritative. Claims,
        // channel attribution and today's product/coupon prices are not sales history.
        search = search?.Trim();
        var orders = ModelState.IsValid
            ? BuildFilteredCouponOrdersQuery(id, filterWindow.StartUtc, filterWindow.EndUtc, search)
            : dbContext.PaymentOrders.AsNoTracking().Where(_ => false);

        var count = await orders.CountAsync();
        var discount = await orders.SumAsync(o => (long?)o.DiscountInFen) ?? 0;
        var paid = await orders.SumAsync(o => (long?)o.AmountInFen) ?? 0;
        const int pageSize = 25;
        page = Math.Clamp(page, 1, Math.Max(1, (int)Math.Ceiling(count / (double)pageSize)));
        return this.StackView(new CouponDetailsViewModel
        {
            Coupon = coupon,
            Orders = await orders.Include(o => o.User)
                .OrderByDescending(o => o.PaidAt).ThenByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
                .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(),
            TotalCount = count,
            TotalDiscountInFen = discount,
            TotalPaidInFen = paid,
            From = from,
            To = to,
            Search = search,
            CurrentPage = page,
            TimeZone = timeZone
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    [Authorize(Policy = AppPermissionNames.CanReadPaymentOrders)]
    public async Task<IActionResult> ExportCouponPurchases(Guid id, DateOnly? from, DateOnly? to, string? search, string timeZone = "Asia/Shanghai")
    {
        var coupon = await dbContext.Coupons.AsNoTracking()
            .Include(c => c.DistributionChannel)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (coupon == null) return NotFound();

        var filterWindow = ResolveDateWindow(from, to, timeZone);
        if (filterWindow.ErrorMessage != null || filterWindow.Zone == null)
        {
            return BadRequest(filterWindow.ErrorMessage ?? localizer["The date range or time zone is not valid."].Value);
        }

        var orders = await BuildFilteredCouponOrdersQuery(id, filterWindow.StartUtc, filterWindow.EndUtc, search?.Trim())
            .Include(o => o.User)
            .OrderByDescending(o => o.PaidAt).ThenByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .ToListAsync();

        var channelName = coupon.DistributionChannel?.AgencyName ?? string.Empty;
        var rows = orders.Select(o => new DistributionPurchaseExportRow(
            PaidAtUtc: o.PaidAt,
            OutTradeNo: o.OutTradeNo,
            ChannelName: channelName,
            CouponCode: coupon.Code,
            AttributionType: "优惠码直推",
            StudentName: string.IsNullOrWhiteSpace(o.User?.DisplayName) ? localizer["Unnamed Student"].Value : o.User!.DisplayName,
            Description: o.Description,
            OriginalAmountInFen: (long)o.AmountInFen + o.DiscountInFen,
            DiscountInFen: o.DiscountInFen,
            PaidAmountInFen: o.AmountInFen));

        var bytes = CsvExportHelper.BuildDistributionPurchasesCsv(rows, filterWindow.Zone, timeZone);
        var codeSegment = ReferralSceneCodec.SanitizeFileNameSegment(coupon.Code, "coupon");
        var fileName = $"coupon-purchases-{codeSegment}.csv";
        return File(bytes, "text/csv; charset=utf-8", fileName);
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    [Authorize(Policy = AppPermissionNames.CanReadPaymentOrders)]
    public async Task<IActionResult> ExportChannelPurchases(Guid id, DateOnly? from, DateOnly? to, string timeZone = "Asia/Shanghai")
    {
        var channel = await dbContext.DistributionChannels.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id);
        if (channel == null) return NotFound();

        var filterWindow = ResolveDateWindow(from, to, timeZone);
        if (filterWindow.ErrorMessage != null || filterWindow.Zone == null)
        {
            return BadRequest(filterWindow.ErrorMessage ?? localizer["The date range or time zone is not valid."].Value);
        }

        var boundUserIdsQuery = dbContext.UserDistributionChannels
            .Where(b => b.DistributionChannelId == id)
            .Select(b => b.UserId);

        var query = dbContext.PaymentOrders.AsNoTracking()
            .Where(o => o.Status == PaymentOrderStatus.Paid &&
                        (boundUserIdsQuery.Contains(o.UserId) ||
                         (o.Coupon != null && o.Coupon.DistributionChannelId == id)));

        if (filterWindow.StartUtc.HasValue) query = query.Where(o => o.PaidAt >= filterWindow.StartUtc);
        if (filterWindow.EndUtc.HasValue) query = query.Where(o => o.PaidAt < filterWindow.EndUtc);

        var orders = await query
            .Include(o => o.User)
            .Include(o => o.Coupon)
            .OrderByDescending(o => o.PaidAt).ThenByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .ToListAsync();

        var rows = orders.Select(o =>
        {
            var usedChannelCoupon = o.Coupon != null && o.Coupon.DistributionChannelId == id;
            return new DistributionPurchaseExportRow(
                PaidAtUtc: o.PaidAt,
                OutTradeNo: o.OutTradeNo,
                ChannelName: channel.AgencyName,
                CouponCode: o.Coupon?.Code,
                AttributionType: usedChannelCoupon ? "优惠码成交" : "绑定学员复购",
                StudentName: string.IsNullOrWhiteSpace(o.User?.DisplayName) ? localizer["Unnamed Student"].Value : o.User!.DisplayName,
                Description: o.Description,
                OriginalAmountInFen: (long)o.AmountInFen + o.DiscountInFen,
                DiscountInFen: o.DiscountInFen,
                PaidAmountInFen: o.AmountInFen);
        });

        var bytes = CsvExportHelper.BuildDistributionPurchasesCsv(rows, filterWindow.Zone, timeZone);
        var channelSegment = ReferralSceneCodec.SanitizeFileNameSegment(channel.AgencyName, "channel");
        var fileName = $"channel-purchases-{channelSegment}.csv";
        return File(bytes, "text/csv; charset=utf-8", fileName);
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    public async Task<IActionResult> CouponPromo(Guid id, Guid channelId, string page = "pages/index/index", string env = "release")
    {
        var coupon = await couponService.GetByIdAsync(id);
        if (coupon == null || coupon.DistributionChannelId != channelId) return NotFound();

        var normalizedPage = MiniProgramQrCodeService.AllowedPages.Contains(page) ? page : "pages/index/index";
        var normalizedEnv = MiniProgramQrCodeService.AllowedEnvironments.Contains(env) ? env : "release";
        var scene = ReferralSceneCodec.BuildScene(coupon);
        var usesShortToken = !ReferralSceneCodec.CanEncodeDirectCode(coupon.Code);
        var miniProgramPath = $"{normalizedPage}?code={Uri.EscapeDataString(coupon.Code.Trim())}";
        var referralEligibleProducts = coupon.UseProductReferralRules
            ? (await vipProductService.GetAllAsync())
                .Where(p => p.IsEnabled &&
                            p.HasValidTarget() &&
                            (p.ReferralDiscountInFen > 0 || p.ReferralRewardInFen > 0))
                .OrderByDescending(p => p.ReferralRewardInFen)
                .ThenByDescending(p => p.PriceInFen)
                .ToList()
            : [];

        return this.StackView(new CouponPromoViewModel
        {
            Coupon = coupon,
            ChannelName = coupon.DistributionChannel?.AgencyName ?? string.Empty,
            Scene = scene,
            UsesShortToken = usesShortToken,
            MiniProgramPath = miniProgramPath,
            PagePath = normalizedPage,
            EnvVersion = normalizedEnv,
            WeChatEnabled = appSettings.Value.WeChatEnabled,
            ReferralEligibleProducts = referralEligibleProducts
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanReadDistributionChannels)]
    public async Task<IActionResult> CouponQrCode(
        Guid id,
        Guid channelId,
        string page = "pages/index/index",
        string env = "release",
        bool download = false,
        CancellationToken cancellationToken = default)
    {
        var coupon = await couponService.GetByIdAsync(id);
        if (coupon == null || coupon.DistributionChannelId != channelId) return NotFound();

        if (!appSettings.Value.WeChatEnabled)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                localizer["WeChat Mini Program integration is not enabled on this server."].Value);
        }

        var normalizedPage = MiniProgramQrCodeService.AllowedPages.Contains(page) ? page : "pages/index/index";
        var normalizedEnv = MiniProgramQrCodeService.AllowedEnvironments.Contains(env) ? env : "release";
        var scene = ReferralSceneCodec.BuildScene(coupon);

        try
        {
            var result = await qrCodeService.GenerateUnlimitedQrCodeAsync(
                scene, normalizedPage, normalizedEnv, width: 430, cancellationToken);
            Response.Headers.CacheControl = "private, max-age=300";
            if (!download)
            {
                return File(result.ImageBytes, result.ContentType);
            }

            var extension = result.ContentType == "image/jpeg" ? "jpg" : "png";
            var agencySegment = ReferralSceneCodec.SanitizeFileNameSegment(coupon.DistributionChannel?.AgencyName, "channel");
            var codeSegment = ReferralSceneCodec.SanitizeFileNameSegment(coupon.Code, "coupon");
            return File(result.ImageBytes, result.ContentType, $"promo-{agencySegment}-{codeSegment}.{extension}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to generate WeChat QR code for coupon {CouponId}", id);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                localizer["Unable to generate Mini Program QR code right now. Please try again later."].Value);
        }
    }

    private (DateTime? StartUtc, DateTime? EndUtc, TimeZoneInfo? Zone, string? ErrorMessage) ResolveDateWindow(
        DateOnly? from, DateOnly? to, string timeZone)
    {
        if (from > to)
            return (null, null, null, localizer["The start date must not be after the end date."].Value);
        if (from < new DateOnly(1900, 1, 1) || to < new DateOnly(1900, 1, 1))
            return (null, null, null, localizer["Choose dates on or after January 1, 1900."].Value);

        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            DateTime? startUtc = from.HasValue
                ? TimeZoneInfo.ConvertTimeToUtc(from.Value.ToDateTime(TimeOnly.MinValue), zone)
                : null;
            DateTime? endUtc = to.HasValue
                ? TimeZoneInfo.ConvertTimeToUtc(to.Value.ToDateTime(TimeOnly.MinValue).AddDays(1), zone)
                : null;
            return (startUtc, endUtc, zone, null);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return (null, null, null, localizer["The date range or time zone is not valid."].Value);
        }
    }

    private IQueryable<PaymentOrder> BuildFilteredCouponOrdersQuery(Guid couponId, DateTime? startUtc, DateTime? endUtc, string? search)
    {
        var orders = dbContext.PaymentOrders.AsNoTracking()
            .Where(o => o.CouponId == couponId && o.Status == PaymentOrderStatus.Paid);

        if (startUtc.HasValue) orders = orders.Where(o => o.PaidAt >= startUtc);
        if (endUtc.HasValue) orders = orders.Where(o => o.PaidAt < endUtc);

        if (!string.IsNullOrEmpty(search))
        {
            orders = orders.Where(o => (o.User != null && o.User.DisplayName.Contains(search)) ||
                                       o.Description.Contains(search) || o.OutTradeNo.Contains(search));
        }

        return orders;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> ToggleEnabled(Guid id, string? returnUrl = null)
    {
        var channel = await distributionChannelService.GetByIdAsync(id);
        if (channel == null) return NotFound();

        await distributionChannelService.SetEnabledAsync(id, !channel.IsEnabled);
        if (Url.IsLocalUrl(returnUrl)) return LocalRedirect(returnUrl);
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = AppPermissionNames.CanDeleteDistributionChannels)]
    public async Task<IActionResult> Delete(Guid? id)
    {
        if (id == null) return NotFound();

        var channel = await distributionChannelService.GetByIdAsync(id.Value);
        if (channel == null) return NotFound();

        var stats = await distributionChannelService.GetStatsAsync(id.Value);

        return this.StackView(new DeleteViewModel
        {
            Channel = channel,
            Deletion = await distributionChannelService.GetDeletionSummaryAsync(id.Value),
            RegistrationCount = stats.RegistrationCount
        }, nameof(Delete));
    }

    [HttpPost]
    [ActionName("Delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanDeleteDistributionChannels)]
    public async Task<IActionResult> DeleteConfirmed(Guid id)
    {
        try
        {
            await distributionChannelService.DeleteAsync(id);
            return RedirectToAction(nameof(Index));
        }
        catch (Exception ex) when (IsDeletionConflict(ex))
        {
            dbContext.ChangeTracker.Clear();
            ModelState.AddModelError(string.Empty, localizer["This channel has coupon history. Keep it for reference and disable the channel to stop future use."]);
            return await Delete(id);
        }
    }

    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> CreateCoupon(Guid channelId)
    {
        var channel = await distributionChannelService.GetByIdAsync(channelId);
        if (channel == null) return NotFound();

        var products = await vipProductService.GetAllAsync();

        return this.StackView(new CreateCouponViewModel
        {
            ChannelId = channelId,
            ChannelName = channel.AgencyName,
            AvailableVipProducts = products
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> CreateCoupon(CreateCouponViewModel model)
    {
        if (!ModelState.IsValid)
        {
            model.AvailableVipProducts = await vipProductService.GetAllAsync();
            return this.StackView(model);
        }

        try
        {
            await couponService.CreateAsync(
                model.ChannelId,
                model.Code,
                model.AmountInFen,
                model.IsSingleUse,
                model.TargetVipProductIds,
                model.ProductDiscountsInFen);

            return RedirectToAction(nameof(Details), new { id = model.ChannelId });
        }
        catch (InvalidOperationException ex)
        {
            var key = ex.Message.Contains("code", StringComparison.OrdinalIgnoreCase)
                ? nameof(model.Code)
                : string.Empty;
            ModelState.AddModelError(key, ex.Message);
            model.AvailableVipProducts = await vipProductService.GetAllAsync();
            return this.StackView(model);
        }
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> EditCouponAmount(Guid id, Guid channelId)
    {
        var coupon = await couponService.GetByIdAsync(id);
        if (coupon == null || coupon.DistributionChannelId != channelId) return NotFound();
        if (coupon.UseProductReferralRules)
        {
            TempData["SuccessMessage"] = localizer["Self-service referral codes automatically follow each VIP product's referral discount and reward rules. Edit the VIP products to adjust them."].Value;
            return RedirectToAction(nameof(Details), new { id = channelId });
        }

        var products = await vipProductService.GetAllAsync();
        return this.StackView(new EditCouponAmountViewModel
        {
            Id = id,
            ChannelId = channelId,
            Code = coupon.Code,
            ChannelName = coupon.DistributionChannel!.AgencyName,
            AmountInFen = coupon.AmountInFen,
            TargetVipProductIds = coupon.TargetVipProducts.Select(tp => tp.VipProductId).Distinct().ToList(),
            ProductDiscountsInFen = coupon.TargetVipProducts
                .GroupBy(tp => tp.VipProductId)
                .ToDictionary(g => g.Key, g => g.First().DiscountInFen),
            AvailableVipProducts = products
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> EditCouponAmount(Guid id, Guid channelId, EditCouponAmountViewModel model)
    {
        var coupon = await couponService.GetByIdAsync(id);
        if (coupon == null || coupon.DistributionChannelId != channelId) return NotFound();
        if (coupon.UseProductReferralRules)
        {
            TempData["SuccessMessage"] = localizer["Self-service referral codes automatically follow each VIP product's referral discount and reward rules. Edit the VIP products to adjust them."].Value;
            return RedirectToAction(nameof(Details), new { id = channelId });
        }
        if (ModelState.IsValid)
        {
            try
            {
                if (model.UpdateProductDiscounts)
                {
                    await couponService.UpdateDiscountsAsync(
                        id,
                        model.AmountInFen!.Value,
                        model.TargetVipProductIds,
                        model.ProductDiscountsInFen);
                }
                else
                {
                    await couponService.UpdateAmountAsync(id, model.AmountInFen!.Value);
                }
                TempData["SuccessMessage"] = localizer["Coupon amount saved. New orders use the new amount; existing orders and purchase history are unchanged."].Value;
                return RedirectToAction(nameof(Details), new { id = channelId });
            }
            catch (InvalidOperationException ex)
            {
                var errorMessage = ex.Message.Contains("negative", StringComparison.OrdinalIgnoreCase)
                    ? localizer["Discount amount cannot be negative."].Value
                    : localizer["The discount cannot exceed the price of any applicable product. Enter a smaller amount."].Value;
                ModelState.AddModelError(string.Empty, errorMessage);
            }
        }
        // Identity and navigation come from the stored coupon, never posted labels.
        model.Id = id;
        model.ChannelId = channelId;
        model.Code = coupon.Code;
        model.ChannelName = coupon.DistributionChannel!.AgencyName;
        model.AvailableVipProducts = await vipProductService.GetAllAsync();
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> SetCouponEnabled(Guid id, Guid channelId, bool? isEnabled, bool returnToReview = false)
    {
        if (!ModelState.IsValid || !isEnabled.HasValue) return BadRequest();
        var coupon = await couponService.GetByIdAsync(id);
        if (coupon == null || coupon.DistributionChannelId != channelId) return NotFound();

        // Send the desired state rather than toggling: retrying a request must
        // never accidentally re-enable a coupon that was just disabled.
        await couponService.SetEnabledAsync(id, isEnabled.Value);
        TempData["SuccessMessage"] = !isEnabled.Value
            ? localizer["Coupon disabled. Existing claims, orders and memberships have been kept."].Value
            : coupon.DistributionChannel is { IsEnabled: false }
                ? localizer["Coupon enabled, but the channel is disabled. It remains unavailable until the channel is enabled."].Value
                : localizer["Coupon enabled. Single-use history has not been reset."].Value;
        return returnToReview
            ? RedirectToAction(nameof(DeleteCoupon), new { id, channelId })
            : RedirectToAction(nameof(Details), new { id = channelId });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> DeleteCoupon(Guid id, Guid channelId)
    {
        var coupon = await couponService.GetByIdAsync(id);
        if (coupon == null || coupon.DistributionChannelId != channelId) return NotFound();
        return this.StackView(new DeleteCouponViewModel
        {
            Coupon = coupon,
            Deletion = await couponService.GetDeletionSummaryAsync(id)
        }, nameof(DeleteCoupon));
    }

    [HttpPost]
    [ActionName(nameof(DeleteCoupon))]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanEditDistributionChannels)]
    public async Task<IActionResult> DeleteCouponConfirmed(Guid id, Guid channelId)
    {
        var coupon = await couponService.GetByIdAsync(id);
        if (coupon == null || coupon.DistributionChannelId != channelId) return NotFound();
        try
        {
            await couponService.DeleteAsync(id);
            return RedirectToAction(nameof(Details), new { id = channelId });
        }
        catch (Exception ex) when (IsDeletionConflict(ex))
        {
            dbContext.ChangeTracker.Clear();
            ModelState.AddModelError(string.Empty, localizer["This coupon has history and cannot be deleted. Its orders, claims and membership records must be preserved."]);
            return await DeleteCoupon(id, channelId);
        }
    }

    // Only known reference conflicts are business rejections. Unexpected database
    // or programming errors must remain visible to error monitoring.
    private static bool IsDeletionConflict(Exception exception) =>
        exception is InvalidOperationException { Message: CouponDeletionSummary.HistoryExists } ||
        exception is DbUpdateException { InnerException: MySqlException { Number: 1451 } mysql } &&
        (mysql.Message.Contains("`FK_PaymentOrders_Coupons_CouponId`", StringComparison.Ordinal) ||
         mysql.Message.Contains("`FK_Changes_Coupons_CouponId`", StringComparison.Ordinal));
}
