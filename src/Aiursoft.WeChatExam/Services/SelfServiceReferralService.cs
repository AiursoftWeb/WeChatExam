using System.Globalization;
using System.Security.Cryptography;
using Aiursoft.Scanner.Abstractions;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Services;

public enum ReferralOrderSettlementState
{
    Settleable,
    CoolingOffCurrentMonth,
    DeferredToNextMonth,
    RefundedExcluded
}

public sealed record MonthlyReferralPromoterRow(
    Guid ChannelId,
    string PromoterName,
    string? CouponCode,
    string? PayoutContact,
    bool IsEnabled,
    int SettleableOrderCount,
    long SettleableRewardInFen,
    int CoolingOffOrderCount,
    long CoolingOffRewardInFen,
    int DeferredToNextMonthCount,
    long DeferredToNextMonthRewardInFen,
    int RefundedOrderCount,
    bool RequiresTaxNotice);

public sealed record MonthlyReferralOrderRow(
    Guid OrderId,
    string OutTradeNo,
    DateTime? PaidAtUtc,
    DateTime? MaturesAtUtc,
    string PromoterName,
    string? CouponCode,
    string? PayoutContact,
    string StudentName,
    string ProductName,
    long StandardPriceInFen,
    int DiscountInFen,
    int PaidAmountInFen,
    int ReferralRewardInFen,
    ReferralOrderSettlementState State,
    string TargetSettlementMonth);

public sealed record MonthlyReferralSettlementReport(
    string MonthLabel,
    int CoolingOffDays,
    int TaxNoticeThresholdInFen,
    IReadOnlyList<MonthlyReferralPromoterRow> Promoters,
    IReadOnlyList<MonthlyReferralOrderRow> Orders)
{
    public int SettleablePromoterCount => Promoters.Count(p => p.SettleableOrderCount > 0);
    public int TotalSettleableOrderCount => Promoters.Sum(p => p.SettleableOrderCount);
    public long TotalSettleableRewardInFen => Promoters.Sum(p => p.SettleableRewardInFen);
    public int TotalPendingCoolingOffOrderCount => Promoters.Sum(p => p.CoolingOffOrderCount + p.DeferredToNextMonthCount);
    public long TotalPendingCoolingOffRewardInFen => Promoters.Sum(p => p.CoolingOffRewardInFen + p.DeferredToNextMonthRewardInFen);
    public int TaxNoticePromoterCount => Promoters.Count(p => p.RequiresTaxNotice);
}

/// <summary>
/// Manages single-tier self-service referral enrollment ("好友学习推荐礼遇"),
/// payout contacts, and cooling-off monthly settlement reporting.
/// </summary>
public class SelfServiceReferralService(
    WeChatExamDbContext db,
    IGlobalSettingsService globalSettings) : IScopedDependency
{
    public const int DefaultCoolingOffDays = 7;
    public const int MonthlyTaxNoticeThresholdInFen = 80000; // ¥800.00
    private const string CodePrefix = "YFXT";
    // 31 unambiguous Base32 characters (excludes 0, O, 1, I, L); 31^6 ≈ 887M codes.
    private const string UnambiguousAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static TimeZoneInfo ShanghaiTimeZone
    {
        get
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
            }
        }
    }

    public async Task<int> GetCoolingOffDaysAsync()
    {
        var raw = await globalSettings.GetSettingValueAsync(SettingsMap.ReferralSettlementCoolingOffDays);
        if (string.IsNullOrWhiteSpace(raw) ||
            !double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
            !double.IsFinite(parsed))
        {
            return DefaultCoolingOffDays;
        }

        return Math.Clamp((int)Math.Round(parsed, MidpointRounding.AwayFromZero), 0, 90);
    }

    public async Task<ReferralOverviewResponse> GetOverviewAsync(string userId, DateTime? nowUtc = null)
    {
        var effectiveNow = nowUtc ?? DateTime.UtcNow;
        var coolingOffDays = await GetCoolingOffDaysAsync();
        var operatorName = await globalSettings.GetSettingValueAsync(SettingsMap.PublicOperatorName);
        if (string.IsNullOrWhiteSpace(operatorName)) operatorName = "乐府学堂";
        var technicalProvider = await globalSettings.GetSettingValueAsync(SettingsMap.PublicTechnicalProvider);

        var eligibleProducts = await db.VipProducts.AsNoTracking()
            .Include(p => p.TotalCategory)
            .Include(p => p.Institution)
            .Include(p => p.BundleCategories).ThenInclude(bc => bc.TotalCategory)
            .Include(p => p.BundleInstitutions).ThenInclude(bi => bi.Institution)
            .AsSplitQuery()
            .Where(p => p.IsEnabled &&
                        (p.Type == VipProductType.Category || p.Type == VipProductType.Institution || p.Type == VipProductType.Bundle) &&
                        (p.ReferralDiscountInFen > 0 || p.ReferralRewardInFen > 0))
            .ToListAsync();

        var productDtos = eligibleProducts
            .Where(p => p.HasValidTarget())
            .OrderByDescending(p => p.ReferralRewardInFen)
            .ThenByDescending(p => p.PriceInFen)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new ReferralEligibleProductDto
            {
                Id = p.Id,
                Name = p.Name,
                Type = p.Type.ToString(),
                PriceInFen = p.PriceInFen,
                DurationDays = p.DurationDays,
                ReferralDiscountInFen = p.ReferralDiscountInFen,
                ReferralRewardInFen = p.ReferralRewardInFen,
                CoveredTargetNames = p.GetCoveredTargetNames()
            })
            .ToList();

        var channel = await db.DistributionChannels.AsNoTracking()
            .Include(c => c.Coupons)
            .FirstOrDefaultAsync(c => c.IsSelfService && c.OwnerUserId == userId);

        if (channel == null)
        {
            return new ReferralOverviewResponse
            {
                Enrolled = false,
                IsEnabled = false,
                Code = null,
                SharePath = null,
                PayoutContact = null,
                CoolingOffDays = coolingOffDays,
                OperatorName = operatorName,
                TechnicalProvider = technicalProvider,
                EligibleProducts = productDtos,
                Summary = new ReferralSummaryDto(),
                RecentOrders = []
            };
        }

        var coupon = channel.Coupons
            .OrderByDescending(c => c.UseProductReferralRules)
            .ThenByDescending(c => c.CreatedAt)
            .FirstOrDefault();

        var couponIds = channel.Coupons.Select(c => c.Id).ToList();
        var orders = couponIds.Count == 0
            ? []
            : await db.PaymentOrders.AsNoTracking()
                .Include(o => o.User)
                .Include(o => o.VipProduct)
                .Where(o => o.CouponId.HasValue && couponIds.Contains(o.CouponId.Value) &&
                            o.ReferralRewardInFen > 0 &&
                            (o.Status == PaymentOrderStatus.Paid || o.Status == PaymentOrderStatus.Refunded))
                .OrderByDescending(o => o.PaidAt ?? o.CreatedAt)
                .ToListAsync();

        var boundCount = await db.UserDistributionChannels.AsNoTracking()
            .CountAsync(u => u.DistributionChannelId == channel.Id && u.UserId != userId);
        var buyerIds = orders.Select(o => o.UserId).Distinct().Count();
        var totalInvited = Math.Max(boundCount, buyerIds);

        var (currentMonthStartUtc, currentMonthEndUtc) = GetShanghaiMonthBoundsUtc(effectiveNow);
        var localToday = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(effectiveNow, DateTimeKind.Utc),
            ShanghaiTimeZone).Date;
        var chartStartDate = localToday.AddDays(-29);
        var dailyCounts = new int[30];
        var dailyRewards = new long[30];

        var paidCount = 0;
        var refundedCount = 0;
        long currentMonthSettleable = 0;
        long inCoolingOff = 0;
        long totalMatured = 0;
        var recentDtos = new List<ReferralOrderItemDto>(Math.Min(30, orders.Count));

        foreach (var order in orders)
        {
            DateTime? paidAtUtc = order.PaidAt.HasValue
                ? DateTime.SpecifyKind(order.PaidAt.Value, DateTimeKind.Utc)
                : null;
            DateTime? maturesAtUtc = paidAtUtc?.AddDays(coolingOffDays);
            string status;
            string? settlementMonth = null;

            if (order.Status == PaymentOrderStatus.Refunded)
            {
                refundedCount++;
                status = "refunded";
            }
            else
            {
                paidCount++;
                var eventUtc = paidAtUtc ?? DateTime.SpecifyKind(order.CreatedAt, DateTimeKind.Utc);
                var localOrderDate = TimeZoneInfo.ConvertTimeFromUtc(eventUtc, ShanghaiTimeZone).Date;
                var dayIndex = (localOrderDate - chartStartDate).Days;
                if (dayIndex is >= 0 and < 30)
                {
                    dailyCounts[dayIndex]++;
                    dailyRewards[dayIndex] += order.ReferralRewardInFen;
                }

                if (maturesAtUtc.HasValue)
                {
                    var localMature = TimeZoneInfo.ConvertTimeFromUtc(maturesAtUtc.Value, ShanghaiTimeZone);
                    settlementMonth = $"{localMature.Year:D4}-{localMature.Month:D2}";
                }

                if (maturesAtUtc.HasValue && maturesAtUtc.Value <= effectiveNow)
                {
                    status = "settleable";
                    totalMatured += order.ReferralRewardInFen;
                    if (maturesAtUtc.Value >= currentMonthStartUtc && maturesAtUtc.Value < currentMonthEndUtc)
                    {
                        currentMonthSettleable += order.ReferralRewardInFen;
                    }
                }
                else
                {
                    status = "cooling_off";
                    inCoolingOff += order.ReferralRewardInFen;
                }
            }

            if (recentDtos.Count < 30)
            {
                recentDtos.Add(new ReferralOrderItemDto
                {
                    MaskedStudentName = MaskDisplayName(order.User?.DisplayName),
                    ProductName = order.VipProduct?.Name ?? order.Description,
                    PaidAmountInFen = order.AmountInFen,
                    DiscountInFen = order.DiscountInFen,
                    ReferralRewardInFen = order.Status == PaymentOrderStatus.Refunded ? 0 : order.ReferralRewardInFen,
                    PaidAtUtc = paidAtUtc,
                    MaturesAtUtc = maturesAtUtc,
                    SettlementStatus = status,
                    SettlementMonth = settlementMonth
                });
            }
        }

        var last30DaysStats = new List<ReferralDailyStatDto>(30);
        for (var i = 0; i < 30; i++)
        {
            last30DaysStats.Add(new ReferralDailyStatDto
            {
                Date = chartStartDate.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                PaidOrderCount = dailyCounts[i],
                RewardInFen = dailyRewards[i]
            });
        }

        var code = coupon?.Code.Trim();
        var isEnabled = channel.IsEnabled && coupon is { IsEnabled: true };
        var sharePath = string.IsNullOrWhiteSpace(code) ? null : $"pages/index/index?code={Uri.EscapeDataString(code)}";

        return new ReferralOverviewResponse
        {
            Enrolled = true,
            IsEnabled = isEnabled,
            Code = code,
            SharePath = sharePath,
            PayoutContact = channel.PayoutContact,
            CoolingOffDays = coolingOffDays,
            OperatorName = operatorName,
            TechnicalProvider = technicalProvider,
            EligibleProducts = productDtos,
            Summary = new ReferralSummaryDto
            {
                TotalInvitedCount = totalInvited,
                PaidOrderCount = paidCount,
                RefundedOrderCount = refundedCount,
                CurrentMonthSettleableRewardInFen = currentMonthSettleable,
                InCoolingOffRewardInFen = inCoolingOff,
                TotalMaturedRewardInFen = totalMatured
            },
            Last30DaysStats = last30DaysStats,
            RecentOrders = recentDtos
        };
    }

    public async Task<ReferralOverviewResponse> EnrollAsync(string userId, DateTime? nowUtc = null)
    {
        var existing = await db.DistributionChannels
            .Include(c => c.Coupons)
            .FirstOrDefaultAsync(c => c.IsSelfService && c.OwnerUserId == userId);

        if (existing != null)
        {
            if (!existing.Coupons.Any(c => c.UseProductReferralRules))
            {
                var code = await GenerateUniqueReferralCodeAsync();
                db.Coupons.Add(new Coupon
                {
                    DistributionChannelId = existing.Id,
                    Code = code,
                    AmountInFen = 0,
                    IsSingleUse = false,
                    IsEnabled = true,
                    UseProductReferralRules = true
                });
                await db.SaveChangesAsync();
            }

            return await GetOverviewAsync(userId, nowUtc);
        }

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        var displayName = string.IsNullOrWhiteSpace(user?.DisplayName) ? "微信学员" : user.DisplayName.Trim();
        var agencyName = $"自助推广 · {displayName}";
        if (agencyName.Length > 200) agencyName = agencyName[..200];

        var channel = new DistributionChannel
        {
            Id = Guid.NewGuid(),
            AgencyName = agencyName,
            IsEnabled = true,
            IsSelfService = true,
            OwnerUserId = userId
        };
        var referralCode = await GenerateUniqueReferralCodeAsync();
        var coupon = new Coupon
        {
            DistributionChannelId = channel.Id,
            Code = referralCode,
            AmountInFen = 0,
            IsSingleUse = false,
            IsEnabled = true,
            UseProductReferralRules = true
        };

        db.DistributionChannels.Add(channel);
        db.Coupons.Add(coupon);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Concurrent double-tap enroll on the same account: the unique OwnerUserId index
            // prevented duplicates. Clear tracked conflict entities and return the existing enrollment.
            db.ChangeTracker.Clear();
            var alreadyEnrolled = await db.DistributionChannels.AsNoTracking()
                .AnyAsync(c => c.IsSelfService && c.OwnerUserId == userId);
            if (!alreadyEnrolled)
            {
                throw;
            }
        }

        return await GetOverviewAsync(userId, nowUtc);
    }

    public async Task<(bool Success, string? ErrorMessage, string? SavedContact)> UpdatePayoutContactAsync(
        string userId,
        string? payoutContact)
    {
        var channel = await db.DistributionChannels
            .FirstOrDefaultAsync(c => c.IsSelfService && c.OwnerUserId == userId);
        if (channel == null)
        {
            return (false, "请先报名参与推荐活动后再填写收款微信号", null);
        }

        var trimmed = string.IsNullOrWhiteSpace(payoutContact) ? null : payoutContact.Trim();
        if (trimmed is { Length: > 128 })
        {
            return (false, "收款联系方式长度不能超过 128 个字符", null);
        }

        channel.PayoutContact = trimmed;
        await db.SaveChangesAsync();
        return (true, null, channel.PayoutContact);
    }

    public async Task<(bool Available, string? ErrorMessage, Coupon? Coupon)> GetActiveQrCouponAsync(string userId)
    {
        var channel = await db.DistributionChannels.AsNoTracking()
            .Include(c => c.Coupons)
            .FirstOrDefaultAsync(c => c.IsSelfService && c.OwnerUserId == userId);
        if (channel == null)
        {
            return (false, "请先报名参与推荐活动", null);
        }

        var coupon = channel.Coupons
            .OrderByDescending(c => c.UseProductReferralRules)
            .ThenByDescending(c => c.CreatedAt)
            .FirstOrDefault();
        if (!channel.IsEnabled || coupon is not { IsEnabled: true })
        {
            return (false, "当前推广码未启用", null);
        }

        return (true, null, coupon);
    }

    public async Task<MonthlyReferralSettlementReport> BuildMonthlySettlementAsync(
        int year,
        int month,
        string? search = null,
        DateTime? nowUtc = null)
    {
        var effectiveNow = nowUtc ?? DateTime.UtcNow;
        var coolingOffDays = await GetCoolingOffDaysAsync();
        var (monthStartUtc, monthEndUtc) = GetShanghaiMonthBoundsUtc(year, month);
        var monthLabel = $"{year:D4}-{month:D2}";

        var channels = await db.DistributionChannels.AsNoTracking()
            .Include(c => c.OwnerUser)
            .Include(c => c.Coupons)
            .Where(c => c.IsSelfService)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();

        var trimmedSearch = search?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedSearch))
        {
            channels = channels.Where(c =>
                    c.AgencyName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ||
                    (c.OwnerUser?.DisplayName.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (c.PayoutContact?.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    c.Coupons.Any(co => co.Code.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        var channelByCouponId = new Dictionary<Guid, (DistributionChannel Channel, Coupon Coupon)>();
        foreach (var ch in channels)
        {
            foreach (var co in ch.Coupons)
            {
                channelByCouponId[co.Id] = (ch, co);
            }
        }

        var couponIds = channelByCouponId.Keys.ToList();
        // Pull candidate orders that either were paid in [monthStartUtc - coolingOffDays, monthEndUtc)
        // so both matured-in-month (from previous late month) and deferred-from-this-month orders are captured.
        var queryPaidStartUtc = monthStartUtc.AddDays(-coolingOffDays);
        var candidateOrders = couponIds.Count == 0
            ? []
            : await db.PaymentOrders.AsNoTracking()
                .Include(o => o.User)
                .Include(o => o.VipProduct)
                .Where(o => o.CouponId.HasValue && couponIds.Contains(o.CouponId.Value) &&
                            o.ReferralRewardInFen > 0 &&
                            (o.Status == PaymentOrderStatus.Paid || o.Status == PaymentOrderStatus.Refunded) &&
                            o.PaidAt.HasValue &&
                            o.PaidAt.Value >= queryPaidStartUtc &&
                            o.PaidAt.Value < monthEndUtc)
                .OrderByDescending(o => o.PaidAt)
                .ThenBy(o => o.Id)
                .ToListAsync();

        var orderRows = new List<MonthlyReferralOrderRow>();
        var promoterAgg = channels.ToDictionary(
            c => c.Id,
            c => new PromoterAccumulator(c));

        foreach (var order in candidateOrders)
        {
            if (!order.CouponId.HasValue || !channelByCouponId.TryGetValue(order.CouponId.Value, out var ownerInfo))
            {
                continue;
            }

            var paidAtUtc = DateTime.SpecifyKind(order.PaidAt!.Value, DateTimeKind.Utc);
            var maturesAtUtc = paidAtUtc.AddDays(coolingOffDays);
            var localMature = TimeZoneInfo.ConvertTimeFromUtc(maturesAtUtc, ShanghaiTimeZone);
            var targetMonth = $"{localMature.Year:D4}-{localMature.Month:D2}";

            var paidInThisMonth = paidAtUtc >= monthStartUtc && paidAtUtc < monthEndUtc;
            var maturesInThisMonth = maturesAtUtc >= monthStartUtc && maturesAtUtc < monthEndUtc;

            ReferralOrderSettlementState? state = null;
            if (order.Status == PaymentOrderStatus.Refunded)
            {
                if (paidInThisMonth || maturesInThisMonth)
                {
                    state = ReferralOrderSettlementState.RefundedExcluded;
                }
            }
            else if (maturesInThisMonth)
            {
                state = maturesAtUtc <= effectiveNow
                    ? ReferralOrderSettlementState.Settleable
                    : ReferralOrderSettlementState.CoolingOffCurrentMonth;
            }
            else if (paidInThisMonth && maturesAtUtc >= monthEndUtc)
            {
                state = ReferralOrderSettlementState.DeferredToNextMonth;
            }

            if (!state.HasValue)
            {
                continue;
            }

            var acc = promoterAgg[ownerInfo.Channel.Id];
            switch (state.Value)
            {
                case ReferralOrderSettlementState.Settleable:
                    acc.SettleableOrderCount++;
                    acc.SettleableRewardInFen += order.ReferralRewardInFen;
                    break;
                case ReferralOrderSettlementState.CoolingOffCurrentMonth:
                    acc.CoolingOffOrderCount++;
                    acc.CoolingOffRewardInFen += order.ReferralRewardInFen;
                    break;
                case ReferralOrderSettlementState.DeferredToNextMonth:
                    acc.DeferredToNextMonthCount++;
                    acc.DeferredToNextMonthRewardInFen += order.ReferralRewardInFen;
                    break;
                case ReferralOrderSettlementState.RefundedExcluded:
                    acc.RefundedOrderCount++;
                    break;
            }

            orderRows.Add(new MonthlyReferralOrderRow(
                OrderId: order.Id,
                OutTradeNo: order.OutTradeNo,
                PaidAtUtc: paidAtUtc,
                MaturesAtUtc: maturesAtUtc,
                PromoterName: acc.PromoterName,
                CouponCode: ownerInfo.Coupon.Code.Trim(),
                PayoutContact: ownerInfo.Channel.PayoutContact,
                StudentName: string.IsNullOrWhiteSpace(order.User?.DisplayName) ? "未命名学员" : order.User!.DisplayName,
                ProductName: order.VipProduct?.Name ?? order.Description,
                StandardPriceInFen: (long)order.AmountInFen + order.DiscountInFen,
                DiscountInFen: order.DiscountInFen,
                PaidAmountInFen: order.AmountInFen,
                ReferralRewardInFen: state.Value == ReferralOrderSettlementState.RefundedExcluded ? 0 : order.ReferralRewardInFen,
                State: state.Value,
                TargetSettlementMonth: targetMonth));
        }

        var promoterRows = promoterAgg.Values
            .Select(a => a.ToRow())
            .OrderByDescending(p => p.SettleableRewardInFen)
            .ThenByDescending(p => p.CoolingOffRewardInFen + p.DeferredToNextMonthRewardInFen)
            .ThenBy(p => p.PromoterName, StringComparer.Ordinal)
            .ToList();

        return new MonthlyReferralSettlementReport(
            MonthLabel: monthLabel,
            CoolingOffDays: coolingOffDays,
            TaxNoticeThresholdInFen: MonthlyTaxNoticeThresholdInFen,
            Promoters: promoterRows,
            Orders: orderRows);
    }

    public static (DateTime StartUtc, DateTime EndUtc) GetShanghaiMonthBoundsUtc(DateTime nowUtc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), ShanghaiTimeZone);
        return GetShanghaiMonthBoundsUtc(local.Year, local.Month);
    }

    public static (DateTime StartUtc, DateTime EndUtc) GetShanghaiMonthBoundsUtc(int year, int month)
    {
        var startLocal = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var endLocal = startLocal.AddMonths(1);
        return (
            TimeZoneInfo.ConvertTimeToUtc(startLocal, ShanghaiTimeZone),
            TimeZoneInfo.ConvertTimeToUtc(endLocal, ShanghaiTimeZone));
    }

    public static string MaskDisplayName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return "微信学员";
        var trimmed = displayName.Trim();
        var runes = trimmed.EnumerateRunes().ToArray();
        if (runes.Length == 1) return $"{runes[0]}*";
        if (runes.Length == 2) return $"{runes[0]}*";
        return $"{runes[0]}*{runes[^1]}";
    }

    private async Task<string> GenerateUniqueReferralCodeAsync()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var candidate = GenerateCandidateCode();
            if (!await db.Coupons.AnyAsync(c => c.Code == candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Unable to generate a unique referral code.");
    }

    private static string GenerateCandidateCode()
    {
        Span<char> suffix = stackalloc char[6];
        for (var i = 0; i < suffix.Length; i++)
        {
            suffix[i] = UnambiguousAlphabet[RandomNumberGenerator.GetInt32(UnambiguousAlphabet.Length)];
        }

        return CodePrefix + new string(suffix);
    }

    private sealed class PromoterAccumulator(DistributionChannel channel)
    {
        public string PromoterName { get; } = !string.IsNullOrWhiteSpace(channel.OwnerUser?.DisplayName)
            ? channel.OwnerUser!.DisplayName
            : channel.AgencyName;

        private string? PrimaryCouponCode { get; } = channel.Coupons
            .OrderByDescending(c => c.UseProductReferralRules)
            .ThenByDescending(c => c.CreatedAt)
            .FirstOrDefault()?.Code.Trim();

        public int SettleableOrderCount { get; set; }
        public long SettleableRewardInFen { get; set; }
        public int CoolingOffOrderCount { get; set; }
        public long CoolingOffRewardInFen { get; set; }
        public int DeferredToNextMonthCount { get; set; }
        public long DeferredToNextMonthRewardInFen { get; set; }
        public int RefundedOrderCount { get; set; }

        public MonthlyReferralPromoterRow ToRow() => new(
            ChannelId: channel.Id,
            PromoterName: PromoterName,
            CouponCode: PrimaryCouponCode,
            PayoutContact: channel.PayoutContact,
            IsEnabled: channel.IsEnabled && channel.Coupons.Any(c => c.IsEnabled),
            SettleableOrderCount: SettleableOrderCount,
            SettleableRewardInFen: SettleableRewardInFen,
            CoolingOffOrderCount: CoolingOffOrderCount,
            CoolingOffRewardInFen: CoolingOffRewardInFen,
            DeferredToNextMonthCount: DeferredToNextMonthCount,
            DeferredToNextMonthRewardInFen: DeferredToNextMonthRewardInFen,
            RefundedOrderCount: RefundedOrderCount,
            RequiresTaxNotice: SettleableRewardInFen > MonthlyTaxNoticeThresholdInFen);
    }
}
