using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Entities;

/// <summary>
/// A course or institution membership. Type 1 remains reserved for historical records.
/// </summary>
[Index(nameof(TotalCategoryId))]
[Index(nameof(Type))]
[Index(nameof(InstitutionId))]
public class VipProduct
{
    // Durable sync intent. Updated atomically with every commercial edit.
    public Guid VirtualGoodsRevision { get; set; }

    [Key]
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>
    /// 商品名称，如"流行音乐VIP"或"真题VIP"
    /// </summary>
    [Required]
    [MaxLength(200)]
    public required string Name { get; set; }

    /// <summary>
    /// Course or institution VIP product type.
    /// </summary>
    public VipProductType Type { get; set; } = VipProductType.Category;

    /// <summary>
    /// Course entitlement target. Existing course IDs are preserved during migration.
    /// Institution membership remains independent of courses.
    /// </summary>
    public Guid? TotalCategoryId { get; set; }

    [ForeignKey(nameof(TotalCategoryId))]
    public TotalCategory? TotalCategory { get; set; }

    /// <summary>
    /// An institution membership covers this school's real papers, independently of courses.
    /// Historical type 1 products have no institution target and grant no current access.
    /// </summary>
    public Guid? InstitutionId { get; set; }

    [ForeignKey(nameof(InstitutionId))]
    public Institution? Institution { get; set; }

    /// <summary>
    /// 价格（单位：分）
    /// </summary>
    public int PriceInFen { get; set; }

    /// <summary>
    /// VIP 持续天数
    /// </summary>
    public int DurationDays { get; set; }

    /// <summary>
    /// 每位用户最多可购买此商品的次数；为 null 表示不限购
    /// </summary>
    public int? MaxPurchasesPerUser { get; set; }

    /// <summary>
    /// 好友使用自助推广码购买本商品时的立减金额（单位：分）；0 表示不参与自助推广立减
    /// </summary>
    public int ReferralDiscountInFen { get; set; }

    /// <summary>
    /// 推广人月底每笔有效实付订单可得返佣金额（单位：分）；0 表示无返佣
    /// </summary>
    public int ReferralRewardInFen { get; set; }

    /// <summary>
    /// 是否启用（管理员可禁用某个 VIP 商品）
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 创建时间
    /// </summary>
    public DateTime CreationTime { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// 组合套卡（Bundle）覆盖的总分类列表
    /// </summary>
    [InverseProperty(nameof(VipProductCategory.VipProduct))]
    public ICollection<VipProductCategory> BundleCategories { get; init; } = new List<VipProductCategory>();

    /// <summary>
    /// 组合套卡（Bundle）覆盖的院校列表
    /// </summary>
    [InverseProperty(nameof(VipProductInstitution.VipProduct))]
    public ICollection<VipProductInstitution> BundleInstitutions { get; init; } = new List<VipProductInstitution>();

    public bool HasValidTarget() => Type switch
    {
        VipProductType.Category => TotalCategoryId.HasValue && InstitutionId == null,
        VipProductType.Institution => InstitutionId.HasValue && TotalCategoryId == null,
        VipProductType.Bundle => TotalCategoryId == null && InstitutionId == null &&
                                 (BundleCategories.Count > 0 || BundleInstitutions.Count > 0),
        _ => false
    };

    public IReadOnlySet<Guid> GetCoveredCategoryIds() => Type switch
    {
        VipProductType.Category when TotalCategoryId.HasValue => new HashSet<Guid> { TotalCategoryId.Value },
        VipProductType.Bundle => BundleCategories.Select(c => c.TotalCategoryId).ToHashSet(),
        _ => new HashSet<Guid>()
    };

    public IReadOnlySet<Guid> GetCoveredInstitutionIds() => Type switch
    {
        VipProductType.Institution when InstitutionId.HasValue => new HashSet<Guid> { InstitutionId.Value },
        VipProductType.Bundle => BundleInstitutions.Select(i => i.InstitutionId).ToHashSet(),
        _ => new HashSet<Guid>()
    };

    public IReadOnlyList<string> GetCoveredCategoryNames() => Type switch
    {
        VipProductType.Category when !string.IsNullOrWhiteSpace(TotalCategory?.Title) => [TotalCategory.Title],
        VipProductType.Bundle => BundleCategories
            .Where(c => !string.IsNullOrWhiteSpace(c.TotalCategory?.Title))
            .Select(c => c.TotalCategory!.Title)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList(),
        _ => []
    };

    public IReadOnlyList<string> GetCoveredInstitutionNames() => Type switch
    {
        VipProductType.Institution when !string.IsNullOrWhiteSpace(Institution?.Title) => [Institution.Title],
        VipProductType.Bundle => BundleInstitutions
            .Where(i => !string.IsNullOrWhiteSpace(i.Institution?.Title))
            .Select(i => i.Institution!.Title)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList(),
        _ => []
    };

    public IReadOnlyList<string> GetCoveredTargetNames() =>
        GetCoveredCategoryNames().Concat(GetCoveredInstitutionNames()).ToList();

    public bool CoversCategory(Guid categoryId) =>
        Type == VipProductType.Category && TotalCategoryId == categoryId ||
        Type == VipProductType.Bundle && BundleCategories.Any(c => c.TotalCategoryId == categoryId);

    public bool CoversInstitution(Guid institutionId) =>
        Type == VipProductType.Institution && InstitutionId == institutionId ||
        Type == VipProductType.Bundle && BundleInstitutions.Any(i => i.InstitutionId == institutionId);

    public bool OverlapsWith(VipProduct other) =>
        GetCoveredCategoryIds().Overlaps(other.GetCoveredCategoryIds()) ||
        GetCoveredInstitutionIds().Overlaps(other.GetCoveredInstitutionIds());

    public bool CoversAllTargetsOf(VipProduct other)
    {
        if (!other.HasValidTarget()) return false;
        var otherCategories = other.GetCoveredCategoryIds();
        var otherInstitutions = other.GetCoveredInstitutionIds();
        return (otherCategories.Count == 0 || otherCategories.IsSubsetOf(GetCoveredCategoryIds())) &&
               (otherInstitutions.Count == 0 || otherInstitutions.IsSubsetOf(GetCoveredInstitutionIds()));
    }

    public string BuildOrderDescription()
    {
        var targetSummary = Type switch
        {
            VipProductType.Category => TotalCategory?.Title,
            VipProductType.Institution => Institution?.Title,
            VipProductType.Bundle => string.Join(" + ", GetCoveredTargetNames()),
            _ => null
        };
        var description = string.IsNullOrWhiteSpace(targetSummary) ? $"{Name} - VIP" : $"{Name} - {targetSummary}";
        return description.Length <= 256 ? description : description[..256];
    }
}
