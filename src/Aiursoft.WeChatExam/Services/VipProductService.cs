using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Configuration;
using Microsoft.Extensions.Options;
using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Services;

/// <summary>
/// VIP 商品管理服务实现
/// </summary>
public class VipProductService(WeChatExamDbContext dbContext, IOptions<AppSettings>? options = null) : IVipProductService
{
    public async Task<List<VipProduct>> GetAllAsync()
    {
        return await dbContext.VipProducts
            .Include(v => v.TotalCategory)
            .Include(v => v.Institution)
            .Include(v => v.BundleCategories).ThenInclude(bc => bc.TotalCategory)
            .Include(v => v.BundleInstitutions).ThenInclude(bi => bi.Institution)
            .AsSplitQuery()
            .OrderByDescending(v => v.CreationTime)
            .ToListAsync();
    }

    public async Task<VipProduct?> GetByIdAsync(Guid id)
    {
        return await dbContext.VipProducts
            .Include(v => v.TotalCategory)
            .Include(v => v.Institution)
            .Include(v => v.BundleCategories).ThenInclude(bc => bc.TotalCategory)
            .Include(v => v.BundleInstitutions).ThenInclude(bi => bi.Institution)
            .AsSplitQuery()
            .FirstOrDefaultAsync(v => v.Id == id);
    }

    public async Task<VipProduct> CreateAsync(
        string name,
        VipProductType type,
        Guid? totalCategoryId,
        int priceInFen,
        int durationDays,
        Guid? institutionId = null,
        int? maxPurchasesPerUser = null,
        IReadOnlyCollection<Guid>? bundleCategoryIds = null,
        IReadOnlyCollection<Guid>? bundleInstitutionIds = null,
        int referralDiscountInFen = 0,
        int referralRewardInFen = 0)
    {
        var distinctBundleCategories = type == VipProductType.Bundle
            ? (bundleCategoryIds ?? []).Distinct().ToList()
            : [];
        var distinctBundleInstitutions = type == VipProductType.Bundle
            ? (bundleInstitutionIds ?? []).Distinct().ToList()
            : [];

        await ValidateTargetAsync(type, totalCategoryId, institutionId, distinctBundleCategories, distinctBundleInstitutions);
        ValidatePurchaseLimit(maxPurchasesPerUser);
        ValidateReferralAmounts(priceInFen, referralDiscountInFen, referralRewardInFen);

        var product = new VipProduct
        {
            Name = name,
            Type = type,
            TotalCategoryId = type == VipProductType.Category ? totalCategoryId : null,
            InstitutionId = type == VipProductType.Institution ? institutionId : null,
            PriceInFen = priceInFen,
            DurationDays = durationDays,
            MaxPurchasesPerUser = maxPurchasesPerUser,
            ReferralDiscountInFen = referralDiscountInFen,
            ReferralRewardInFen = referralRewardInFen,
            IsEnabled = true
        };

        foreach (var categoryId in distinctBundleCategories)
        {
            product.BundleCategories.Add(new VipProductCategory
            {
                VipProductId = product.Id,
                TotalCategoryId = categoryId
            });
        }

        foreach (var instId in distinctBundleInstitutions)
        {
            product.BundleInstitutions.Add(new VipProductInstitution
            {
                VipProductId = product.Id,
                InstitutionId = instId
            });
        }

        dbContext.VipProducts.Add(product);
        await dbContext.SaveChangesAsync();
        return product;
    }

    public async Task UpdateAsync(
        Guid id,
        string name,
        VipProductType type,
        Guid? totalCategoryId,
        int priceInFen,
        int durationDays,
        bool isEnabled,
        Guid? institutionId = null,
        int? maxPurchasesPerUser = null,
        IReadOnlyCollection<Guid>? bundleCategoryIds = null,
        IReadOnlyCollection<Guid>? bundleInstitutionIds = null,
        int? referralDiscountInFen = null,
        int? referralRewardInFen = null)
    {
        var distinctBundleCategories = type == VipProductType.Bundle
            ? (bundleCategoryIds ?? []).Distinct().ToList()
            : [];
        var distinctBundleInstitutions = type == VipProductType.Bundle
            ? (bundleInstitutionIds ?? []).Distinct().ToList()
            : [];

        await ValidateTargetAsync(type, totalCategoryId, institutionId, distinctBundleCategories, distinctBundleInstitutions);
        ValidatePurchaseLimit(maxPurchasesPerUser);

        await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            var synchronize = options?.Value.WeChat.VirtualPayment.GoodsSync.Enabled == true;
            await using var transaction = synchronize
                ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable) : null;
            if (synchronize)
                await dbContext.VipProducts.Where(p => p.Id == id).ExecuteUpdateAsync(s =>
                    s.SetProperty(p => p.PriceInFen, p => p.PriceInFen));
            var product = await dbContext.VipProducts
                .Include(p => p.BundleCategories)
                .Include(p => p.BundleInstitutions)
                .AsSplitQuery()
                .SingleOrDefaultAsync(p => p.Id == id);
            if (product != null && synchronize)
            {
                await dbContext.Entry(product).ReloadAsync();
                await dbContext.Entry(product).Collection(p => p.BundleCategories).LoadAsync();
                await dbContext.Entry(product).Collection(p => p.BundleInstitutions).LoadAsync();
            }
            if (product == null) return;

            var effectiveReferralDiscount = referralDiscountInFen ?? product.ReferralDiscountInFen;
            var effectiveReferralReward = referralRewardInFen ?? product.ReferralRewardInFen;
            ValidateReferralAmounts(priceInFen, effectiveReferralDiscount, effectiveReferralReward);

            var targetCourse = type == VipProductType.Category ? totalCategoryId : null;
            var targetInstitution = type == VipProductType.Institution ? institutionId : null;
            var currentBundleCategories = product.Type == VipProductType.Bundle
                ? product.BundleCategories.Select(c => c.TotalCategoryId).ToHashSet()
                : new HashSet<Guid>();
            var currentBundleInstitutions = product.Type == VipProductType.Bundle
                ? product.BundleInstitutions.Select(i => i.InstitutionId).ToHashSet()
                : new HashSet<Guid>();
            var targetBundleCategories = distinctBundleCategories.ToHashSet();
            var targetBundleInstitutions = distinctBundleInstitutions.ToHashSet();
            var bundleScopeChanged =
                !currentBundleCategories.SetEquals(targetBundleCategories) ||
                !currentBundleInstitutions.SetEquals(targetBundleInstitutions);

            // Memberships and pending orders refer to this product. Retargeting it would
            // silently change what a student has bought, including legacy all-school VIPs.
            if ((product.Type != type || product.TotalCategoryId != targetCourse || product.InstitutionId != targetInstitution || bundleScopeChanged)
                && await HasPurchasesAsync(id))
            {
                throw new InvalidOperationException("This product has orders or memberships. Create a new product to change its access scope.");
            }

            product.Name = name;
            product.Type = type;
            product.TotalCategoryId = targetCourse;
            product.InstitutionId = targetInstitution;
            product.PriceInFen = priceInFen;
            product.DurationDays = durationDays;
            product.MaxPurchasesPerUser = maxPurchasesPerUser;
            product.ReferralDiscountInFen = effectiveReferralDiscount;
            product.ReferralRewardInFen = effectiveReferralReward;
            product.IsEnabled = isEnabled;

            if (bundleScopeChanged)
            {
                var removedCategories = product.BundleCategories
                    .Where(c => !targetBundleCategories.Contains(c.TotalCategoryId)).ToList();
                foreach (var removed in removedCategories)
                    product.BundleCategories.Remove(removed);

                var existingCategoryIds = product.BundleCategories.Select(c => c.TotalCategoryId).ToHashSet();
                foreach (var addedId in targetBundleCategories.Where(cid => !existingCategoryIds.Contains(cid)))
                {
                    product.BundleCategories.Add(new VipProductCategory
                    {
                        VipProductId = product.Id,
                        TotalCategoryId = addedId
                    });
                }

                var removedInstitutions = product.BundleInstitutions
                    .Where(i => !targetBundleInstitutions.Contains(i.InstitutionId)).ToList();
                foreach (var removed in removedInstitutions)
                    product.BundleInstitutions.Remove(removed);

                var existingInstitutionIds = product.BundleInstitutions.Select(i => i.InstitutionId).ToHashSet();
                foreach (var addedId in targetBundleInstitutions.Where(iid => !existingInstitutionIds.Contains(iid)))
                {
                    product.BundleInstitutions.Add(new VipProductInstitution
                    {
                        VipProductId = product.Id,
                        InstitutionId = addedId
                    });
                }

                product.VirtualGoodsRevision = Guid.NewGuid();
            }

            await dbContext.SaveChangesAsync();
            if (transaction != null) await transaction.CommitAsync();
        });
    }

    public async Task<bool> HasPurchasesAsync(Guid id) =>
        await dbContext.PaymentOrders.AnyAsync(o => o.VipProductId == id) ||
        await dbContext.VipMemberships.AnyAsync(m => m.VipProductId == id);

    private static void ValidatePurchaseLimit(int? maxPurchasesPerUser)
    {
        if (maxPurchasesPerUser is <= 0)
            throw new ArgumentException("Max purchases per user must be at least 1.", nameof(maxPurchasesPerUser));
    }

    private static void ValidateReferralAmounts(int priceInFen, int referralDiscountInFen, int referralRewardInFen)
    {
        if (referralDiscountInFen < 0)
            throw new ArgumentException("Referral discount cannot be negative.", nameof(referralDiscountInFen));
        if (referralRewardInFen < 0)
            throw new ArgumentException("Referral reward cannot be negative.", nameof(referralRewardInFen));
        if (referralDiscountInFen > priceInFen)
            throw new ArgumentException("Referral discount cannot exceed the product price.", nameof(referralDiscountInFen));
    }

    private async Task ValidateTargetAsync(
        VipProductType type,
        Guid? totalCategoryId,
        Guid? institutionId,
        IReadOnlyCollection<Guid> bundleCategoryIds,
        IReadOnlyCollection<Guid> bundleInstitutionIds)
    {
        // Type 1 remains reserved for historical records, but cannot be issued again.
        if (type is not (VipProductType.Category or VipProductType.Institution or VipProductType.Bundle))
            throw new ArgumentException("Invalid VIP product type.");
        if (type == VipProductType.Category &&
            (!totalCategoryId.HasValue || !await dbContext.TotalCategories.AnyAsync(c => c.Id == totalCategoryId.Value)))
            throw new ArgumentException("A course VIP requires an existing total category.");
        if (type == VipProductType.Institution &&
            (!institutionId.HasValue || !await dbContext.Institutions.AnyAsync(i => i.Id == institutionId.Value)))
            throw new ArgumentException("An institution VIP requires an existing institution.");
        if (type == VipProductType.Bundle)
        {
            if (bundleCategoryIds.Count == 0 && bundleInstitutionIds.Count == 0)
                throw new ArgumentException("A bundle VIP requires at least one total category or institution.");
            if (bundleCategoryIds.Count > 0)
            {
                var existingCount = await dbContext.TotalCategories.CountAsync(c => bundleCategoryIds.Contains(c.Id));
                if (existingCount != bundleCategoryIds.Count)
                    throw new ArgumentException("A bundle VIP contains an unknown total category.");
            }
            if (bundleInstitutionIds.Count > 0)
            {
                var existingCount = await dbContext.Institutions.CountAsync(i => bundleInstitutionIds.Contains(i.Id));
                if (existingCount != bundleInstitutionIds.Count)
                    throw new ArgumentException("A bundle VIP contains an unknown institution.");
            }
        }
    }

    public async Task DeleteAsync(Guid id)
    {
        var product = await dbContext.VipProducts.FindAsync(id);
        if (product == null) return;

        if (await HasPurchasesAsync(id))
            throw new InvalidOperationException("This product has orders or memberships. Disable it instead of deleting it.");

        var changes = await dbContext.Changes.Where(c => c.VipProductId == id).ToListAsync();
        if (changes.Count > 0)
        {
            if (product.Type != VipProductType.RealExam || product.IsEnabled)
                throw new InvalidOperationException("This product has audit history. Disable it instead of deleting it.");

            foreach (var change in changes)
            {
                change.ArchivedVipProductId = product.Id;
                change.ArchivedVipProductName = product.Name;
                change.VipProductId = null;
            }
        }

        dbContext.VipProducts.Remove(product);
        await dbContext.SaveChangesAsync();
    }

    public async Task<List<VipProduct>> GetEnabledAsync(Guid? totalCategoryId = null, VipProductType? type = null, Guid? institutionId = null)
    {
        var query = dbContext.VipProducts
            .Include(v => v.TotalCategory)
            .Include(v => v.Institution)
            .Include(v => v.BundleCategories).ThenInclude(bc => bc.TotalCategory)
            .Include(v => v.BundleInstitutions).ThenInclude(bi => bi.Institution)
            .AsSplitQuery()
            .Where(v => v.IsEnabled &&
                        (v.Type == VipProductType.Category || v.Type == VipProductType.Institution || v.Type == VipProductType.Bundle));

        if (type.HasValue)
        {
            query = query.Where(v => v.Type == type.Value);
        }

        if (totalCategoryId.HasValue)
        {
            query = query.Where(v =>
                (v.Type == VipProductType.Category && v.TotalCategoryId == totalCategoryId.Value) ||
                (v.Type == VipProductType.Bundle && v.BundleCategories.Any(bc => bc.TotalCategoryId == totalCategoryId.Value)));
        }

        if (institutionId.HasValue)
        {
            query = query.Where(v =>
                (v.Type == VipProductType.Institution && v.InstitutionId == institutionId.Value) ||
                (v.Type == VipProductType.Bundle && v.BundleInstitutions.Any(bi => bi.InstitutionId == institutionId.Value)));
        }

        return await query
            .OrderBy(v => v.Name)
            .ToListAsync();
    }
}
