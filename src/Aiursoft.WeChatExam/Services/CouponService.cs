using Aiursoft.WeChatExam.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Services;

public class CouponService(WeChatExamDbContext context) : ICouponService
{
    internal static string NormalizeCode(string code) => code.Trim().ToUpperInvariant();

    private async Task<List<Guid>> FindMatchingIdsAsync(string normalizedCode)
    {
        // Legacy rows may contain Unicode boundary whitespace that SQL TRIM does
        // not remove consistently. Narrow candidates in SQL, then compare identities
        // in .NET; internal spaces remain meaningful and must never be discarded.
        var candidates = await context.Coupons
            .Where(c => c.Code.ToUpper().Contains(normalizedCode))
            .Select(c => new { c.Id, c.Code }).ToListAsync();
        return candidates.Where(c => NormalizeCode(c.Code) == normalizedCode)
            .Select(c => c.Id).Take(2).ToList();
    }

    public async Task<Coupon?> GetByCodeAsync(string code)
    {
        var normalized = NormalizeCode(code);
        if (normalized.Length == 0) return null;
        var matches = await FindMatchingIdsAsync(normalized);
        // Never choose an arbitrary discount if old rows normalize to the same code.
        return matches.Count == 1 ? await context.Coupons
            .Include(c => c.DistributionChannel)
            .Include(c => c.TargetVipProducts)
            .SingleAsync(c => c.Id == matches[0]) : null;
    }

    public async Task<Coupon?> GetByIdAsync(Guid id)
    {
        return await context.Coupons
            .Include(c => c.DistributionChannel)
            .Include(c => c.TargetVipProducts)
            .ThenInclude(tp => tp.VipProduct)
            .AsSplitQuery()
            .FirstOrDefaultAsync(c => c.Id == id);
    }

    public async Task<List<Coupon>> GetByChannelAsync(Guid channelId)
    {
        return await context.Coupons
            .Include(c => c.TargetVipProducts)
            .ThenInclude(tp => tp.VipProduct)
            .AsSplitQuery()
            .Where(c => c.DistributionChannelId == channelId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
    }

    public async Task<Coupon> CreateAsync(
        Guid channelId,
        string code,
        int amountInFen,
        bool isSingleUse,
        List<Guid>? targetVipProductIds = null,
        IReadOnlyDictionary<Guid, int?>? productDiscountsInFen = null)
    {
        code = NormalizeCode(code);
        if (code.Length == 0) throw new InvalidOperationException("Coupon code cannot be empty.");
        if ((await FindMatchingIdsAsync(code)).Count > 0)
        {
            throw new InvalidOperationException($"Coupon code {code} already exists.");
        }

        var distinctTargets = targetVipProductIds?.Distinct().ToList() ?? [];
        var normalizedOverrides = NormalizeOverrides(distinctTargets, productDiscountsInFen);

        await ValidateDiscountsAsync(amountInFen, distinctTargets, normalizedOverrides);

        var coupon = new Coupon
        {
            DistributionChannelId = channelId,
            Code = code,
            AmountInFen = amountInFen,
            IsSingleUse = isSingleUse,
            IsEnabled = true
        };

        context.Coupons.Add(coupon);

        foreach (var productId in distinctTargets)
        {
            normalizedOverrides.TryGetValue(productId, out var overrideDiscount);
            context.CouponVipProducts.Add(new CouponVipProduct
            {
                CouponId = coupon.Id,
                VipProductId = productId,
                DiscountInFen = overrideDiscount
            });
        }

        await context.SaveChangesAsync();
        return coupon;
    }

    private static Dictionary<Guid, int?> NormalizeOverrides(
        IReadOnlyCollection<Guid> distinctTargets,
        IReadOnlyDictionary<Guid, int?>? productDiscountsInFen)
    {
        var result = new Dictionary<Guid, int?>();
        if (productDiscountsInFen == null || distinctTargets.Count == 0)
        {
            return result;
        }

        foreach (var productId in distinctTargets)
        {
            if (productDiscountsInFen.TryGetValue(productId, out var discount) && discount.HasValue)
            {
                result[productId] = discount.Value;
            }
        }

        return result;
    }

    private async Task ValidateDiscountsAsync(
        int amountInFen,
        IReadOnlyCollection<Guid>? targetVipProductIds,
        IReadOnlyDictionary<Guid, int?>? productDiscountsInFen = null)
    {
        if (amountInFen < 0)
        {
            throw new InvalidOperationException("Discount amount cannot be negative.");
        }

        // Validation: Ensure effective discount amount does not exceed the price of any applicable products
        if (targetVipProductIds != null && targetVipProductIds.Count > 0)
        {
            var products = await context.VipProducts
                .Where(p => targetVipProductIds.Contains(p.Id))
                .ToListAsync();

            if (products.Count != targetVipProductIds.Count)
            {
                throw new InvalidOperationException("One or more selected VIP products do not exist.");
            }

            foreach (var product in products)
            {
                int? overrideDiscount = null;
                if (productDiscountsInFen != null && productDiscountsInFen.TryGetValue(product.Id, out var specified))
                {
                    overrideDiscount = specified;
                }

                if (overrideDiscount is < 0)
                {
                    throw new InvalidOperationException($"Discount amount for product '{product.Name}' cannot be negative.");
                }

                var effectiveDiscount = overrideDiscount ?? amountInFen;
                if (effectiveDiscount > product.PriceInFen)
                {
                    throw new InvalidOperationException($"Discount amount ({effectiveDiscount / 100.0} CNY) cannot exceed the price of product '{product.Name}' ({product.PriceInFen / 100.0} CNY).");
                }
            }
        }
        else
        {
            // If it's a global coupon, it shouldn't exceed the price of any available enabled products
            var minProductPrice = await context.VipProducts
                .Where(p => p.IsEnabled)
                .MinAsync(p => (int?)p.PriceInFen);

            if (minProductPrice.HasValue && amountInFen > minProductPrice.Value)
            {
                throw new InvalidOperationException($"Global discount amount ({amountInFen / 100.0} CNY) cannot exceed the minimum product price ({minProductPrice.Value / 100.0} CNY).");
            }
        }
    }

    public async Task UpdateAmountAsync(Guid id, int amountInFen)
    {
        var coupon = await context.Coupons.Include(c => c.TargetVipProducts).FirstOrDefaultAsync(c => c.Id == id);
        if (coupon == null) return;
        if (coupon.UseProductReferralRules)
        {
            throw new InvalidOperationException("Self-service referral coupons follow product referral rules and cannot edit fixed amounts.");
        }
        var existingTargets = coupon.TargetVipProducts.Select(p => p.VipProductId).Distinct().ToList();
        var existingOverrides = coupon.TargetVipProducts
            .GroupBy(p => p.VipProductId)
            .ToDictionary(g => g.Key, g => g.First().DiscountInFen);
        await ValidateDiscountsAsync(amountInFen, existingTargets, existingOverrides);
        // Claims refer to the current coupon. Only future orders use this amount;
        // pending and completed orders retain their saved discount and payment amount.
        coupon.AmountInFen = amountInFen;
        await context.SaveChangesAsync();
    }

    public async Task UpdateDiscountsAsync(
        Guid id,
        int amountInFen,
        List<Guid>? targetVipProductIds,
        IReadOnlyDictionary<Guid, int?>? productDiscountsInFen = null)
    {
        var coupon = await context.Coupons.Include(c => c.TargetVipProducts).FirstOrDefaultAsync(c => c.Id == id);
        if (coupon == null) return;
        if (coupon.UseProductReferralRules)
        {
            throw new InvalidOperationException("Self-service referral coupons follow product referral rules and cannot edit fixed amounts.");
        }

        var distinctTargets = targetVipProductIds?.Distinct().ToList() ?? [];
        var normalizedOverrides = NormalizeOverrides(distinctTargets, productDiscountsInFen);
        await ValidateDiscountsAsync(amountInFen, distinctTargets, normalizedOverrides);

        coupon.AmountInFen = amountInFen;

        var targetSet = distinctTargets.ToHashSet();
        var seenProducts = new HashSet<Guid>();
        var toRemove = new List<CouponVipProduct>();
        foreach (var existing in coupon.TargetVipProducts)
        {
            if (!targetSet.Contains(existing.VipProductId) || !seenProducts.Add(existing.VipProductId))
            {
                toRemove.Add(existing);
            }
            else
            {
                existing.DiscountInFen = normalizedOverrides.TryGetValue(existing.VipProductId, out var overrideDiscount)
                    ? overrideDiscount
                    : null;
            }
        }

        foreach (var removed in toRemove)
        {
            coupon.TargetVipProducts.Remove(removed);
            context.CouponVipProducts.Remove(removed);
        }

        foreach (var addedProductId in distinctTargets.Where(pid => !seenProducts.Contains(pid)))
        {
            normalizedOverrides.TryGetValue(addedProductId, out var overrideDiscount);
            context.CouponVipProducts.Add(new CouponVipProduct
            {
                CouponId = coupon.Id,
                VipProductId = addedProductId,
                DiscountInFen = overrideDiscount
            });
        }

        await context.SaveChangesAsync();
    }

    private static bool IsSelfReferral(Coupon coupon, string userId) =>
        coupon.DistributionChannel is { IsSelfService: true, OwnerUserId: var ownerId } &&
        string.Equals(ownerId, userId, StringComparison.Ordinal);

    public async Task<(bool IsValid, string? ErrorMessage, Coupon? Coupon)> ValidateCouponAsync(string code, Guid vipProductId, string userId)
    {
        var coupon = await GetByCodeAsync(code);

        if (coupon == null)
        {
            return (false, "优惠码无效", null);
        }

        if (!coupon.IsEnabled)
        {
            return (false, "优惠码已禁用", coupon);
        }

        if (coupon.DistributionChannel != null && !coupon.DistributionChannel.IsEnabled)
        {
            return (false, "该分销渠道已关闭", coupon);
        }

        if (IsSelfReferral(coupon, userId))
        {
            return (false, "不能使用自己的专属推广码", coupon);
        }

        if (coupon.IsSingleUse)
        {
            if (coupon.UsedByUserId != null)
            {
                return (false, "该优惠码已被使用", coupon);
            }

            // Checkout accepts codes directly, so it must honor the same existing
            // claimant restriction as ClaimCouponAsync before granting a discount.
            if (await context.UserClaimedCoupons.AnyAsync(c => c.CouponId == coupon.Id && c.UserId != userId))
            {
                return (false, "该一次性优惠券已被他人领取", coupon);
            }
        }

        // Check if user has already used this multi-use coupon
        if (!coupon.IsSingleUse)
        {
            var used = await context.CouponUsages
                .AnyAsync(u => u.CouponId == coupon.Id && u.UserId == userId);
            if (used)
            {
                // Note: One user might be allowed to use one public coupon multiple times for different orders.
            }
        }

        if (coupon.UseProductReferralRules)
        {
            var product = await context.VipProducts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == vipProductId);
            if (product == null || !coupon.AppliesToProduct(product))
            {
                return (false, "该优惠码不适用于此商品", coupon);
            }
        }
        else if (!coupon.AppliesToProduct(vipProductId))
        {
            return (false, "该优惠码不适用于此商品", coupon);
        }

        return (true, null, coupon);
    }

    public async Task<(bool Success, string? ErrorMessage)> ClaimCouponAsync(string userId, string code)
    {
        var coupon = await GetByCodeAsync(code);
        if (coupon == null || !coupon.IsEnabled)
        {
            return (false, "优惠码无效或已禁用");
        }

        // A stopped channel must not acquire new claims or referral bindings.
        if (coupon.DistributionChannel is { IsEnabled: false })
        {
            return (false, "该分销渠道已关闭");
        }

        if (IsSelfReferral(coupon, userId))
        {
            return (false, "不能使用自己的专属推广码");
        }

        // --- 补强逻辑开始 ---
        if (coupon.IsSingleUse)
        {
            // 检查该券是否已被使用（无论是谁使用的）
            if (coupon.UsedByUserId != null)
            {
                return (false, "该一次性优惠券已被使用");
            }

            // 检查该券是否已被他人领取（即使还没支付）
            var claimedByOthers = await context.UserClaimedCoupons
                .AnyAsync(c => c.CouponId == coupon.Id && c.UserId != userId);
            if (claimedByOthers)
            {
                return (false, "该一次性优惠券已被他人领取");
            }
        }
        // --- 补强逻辑结束 ---

        // 1. 检查是否需要绑定渠道（如果用户当前没有绑定）
        var bound = await context.UserDistributionChannels.AnyAsync(b => b.UserId == userId);
        if (!bound)
        {
            context.UserDistributionChannels.Add(new UserDistributionChannel
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                DistributionChannelId = coupon.DistributionChannelId
            });
        }

        // 2. 检查该用户是否已领取该优惠券且未使用
        var alreadyClaimed = await context.UserClaimedCoupons
            .AnyAsync(c => c.UserId == userId && c.CouponId == coupon.Id && !c.IsUsed);

        if (alreadyClaimed)
        {
            return (true, null); // 已经领取过，直接成功
        }

        // 3. 记录领取
        context.UserClaimedCoupons.Add(new UserClaimedCoupon
        {
            UserId = userId,
            CouponId = coupon.Id,
            IsUsed = false
        });

        await context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<Coupon?> GetBestApplicableCouponAsync(string userId, Guid vipProductId)
    {
        // Checkout must apply the same current eligibility as the available-benefits list.
        var available = await GetMyAvailableCouponsAsync(userId);
        var product = await context.VipProducts.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == vipProductId);

        var bestCoupon = available
            .Where(c => !IsSelfReferral(c, userId) &&
                        (product != null
                            ? c.AppliesToProduct(product)
                            : !c.UseProductReferralRules && c.AppliesToProduct(vipProductId)))
            .Select(c => new
            {
                Coupon = c,
                Configured = product != null
                    ? (c.GetConfiguredDiscountInFen(product) ?? -1)
                    : (c.GetConfiguredDiscountInFen(vipProductId) ?? -1)
            })
            .Where(x => x.Configured >= 0)
            .OrderByDescending(x => product != null ? Math.Min(product.PriceInFen, x.Configured) : x.Configured)
            .ThenByDescending(x => x.Configured) // 优先选择当前商品实际立减力度最大的优惠码
            .Select(x => x.Coupon)
            .FirstOrDefault();

        return bestCoupon;
    }

    public async Task<List<Coupon>> GetMyAvailableCouponsAsync(string userId)
    {
        var claimed = await context.UserClaimedCoupons
            .Include(c => c.Coupon)
            .ThenInclude(co => co!.DistributionChannel)
            .Include(c => c.Coupon)
            .ThenInclude(co => co!.TargetVipProducts)
            .Where(c => c.UserId == userId && !c.IsUsed && c.Coupon != null && c.Coupon.IsEnabled)
            // Claiming is not a permanent discount grant: channels can be stopped and
            // single-use coupons can be consumed after a claim was recorded.
            // Self-service referral coupons cannot be redeemed by their own owner.
            .Where(c => (c.Coupon!.DistributionChannel == null ||
                         (c.Coupon.DistributionChannel.IsEnabled &&
                          (!c.Coupon.DistributionChannel.IsSelfService || c.Coupon.DistributionChannel.OwnerUserId != userId))) &&
                        (!c.Coupon.IsSingleUse || c.Coupon.UsedByUserId == null))
            .ToListAsync();

        return claimed.Select(c => c.Coupon!).ToList();
    }

    public async Task RecordUsageAsync(Guid couponId, string userId, Guid paymentOrderId, int discountInFen)
    {
        var coupon = await context.Coupons.FindAsync(couponId);
        if (coupon == null) return;

        // 1. 标记领取记录为已使用
        var claimRecord = await context.UserClaimedCoupons
            .FirstOrDefaultAsync(c => c.UserId == userId && c.CouponId == couponId && !c.IsUsed);
        if (claimRecord != null)
        {
            claimRecord.IsUsed = true;
        }

        // 2. 记录实际使用统计
        var usage = new CouponUsage
        {
            CouponId = couponId,
            UserId = userId,
            PaymentOrderId = paymentOrderId,
            DiscountInFen = discountInFen
        };

        context.CouponUsages.Add(usage);

        if (coupon.IsSingleUse)
        {
            coupon.UsedByUserId = userId;
            coupon.UsedAt = DateTime.UtcNow;
        }

        await context.SaveChangesAsync();
    }

    public async Task SetEnabledAsync(Guid id, bool isEnabled)
    {
        var coupon = await context.Coupons.FindAsync(id);
        if (coupon == null) return;
        // Only availability changes. Claims, pending orders and single-use history
        // keep their original terms and remain available for reconciliation.
        coupon.IsEnabled = isEnabled;
        await context.SaveChangesAsync();
    }

    public Task<CouponDeletionSummary> GetDeletionSummaryAsync(Guid id) =>
        CouponDeletionSummary.LoadAsync(context, context.Coupons.Where(c => c.Id == id));

    public Task DeleteAsync(Guid id) => context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
    {
        context.ChangeTracker.Clear();
        // Keep the checks and deletion together: new claims/orders must not slip
        // between them and be erased by the existing cascading relationships.
        await using var transaction = context.Database.IsRelational()
            ? await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        if (!(await GetDeletionSummaryAsync(id)).CanDelete)
            throw new InvalidOperationException(CouponDeletionSummary.HistoryExists);

        var coupon = await context.Coupons.FindAsync(id);
        if (coupon != null)
        {
            context.Coupons.Remove(coupon);
            await context.SaveChangesAsync();
        }
        if (transaction != null) await transaction.CommitAsync();
    });
}
