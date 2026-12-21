using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Entities;

/// <summary>
/// 优惠码/促销码实体
/// </summary>
[Index(nameof(Code), IsUnique = true)]
public class Coupon
{
    [Key]
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>
    /// 优惠码内容（如：SAVE30, PROMO2024）
    /// </summary>
    [Required]
    [MaxLength(32)]
    public required string Code { get; init; }

    /// <summary>
    /// 关联的分销渠道 ID
    /// </summary>
    public Guid DistributionChannelId { get; set; }

    [ForeignKey(nameof(DistributionChannelId))]
    public DistributionChannel? DistributionChannel { get; set; }

    /// <summary>
    /// 优惠金额（单位：分）
    /// </summary>
    public int AmountInFen { get; set; }

    /// <summary>
    /// 是否为一次性优惠券（一类优惠券：一次性，培训机构使用；二类优惠券：可重复使用，主播/宣传使用）
    /// </summary>
    public bool IsSingleUse { get; set; }

    /// <summary>
    /// 是否启用
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 创建时间
    /// </summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// 对于一次性优惠券，记录使用者 ID
    /// </summary>
    public string? UsedByUserId { get; set; }

    /// <summary>
    /// 对于一次性优惠券，记录使用时间
    /// </summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>
    /// 关联的可优惠 VIP 商品（若为空则适用于所有商品）
    /// </summary>
    [InverseProperty(nameof(CouponVipProduct.Coupon))]
    public ICollection<CouponVipProduct> TargetVipProducts { get; init; } = new List<CouponVipProduct>();

    /// <summary>
    /// 优惠码使用记录
    /// </summary>
    [InverseProperty(nameof(CouponUsage.Coupon))]
    public IEnumerable<CouponUsage> Usages { get; init; } = new List<CouponUsage>();

    /// <summary>
    /// 是否配置了按商品分档的专属立减金额。
    /// </summary>
    public bool HasPerProductDiscounts => TargetVipProducts.Any(tp => tp.DiscountInFen.HasValue);

    /// <summary>
    /// 判断该优惠券是否适用于指定 VIP 商品。
    /// </summary>
    public bool AppliesToProduct(Guid vipProductId) =>
        TargetVipProducts.Count == 0 || TargetVipProducts.Any(tp => tp.VipProductId == vipProductId);

    /// <summary>
    /// 获取该优惠券对指定商品配置的立减金额（单位：分），未按商品售价截断。
    /// 不适用该商品时返回 null；优先使用 <see cref="CouponVipProduct.DiscountInFen"/>，否则回退 <see cref="AmountInFen"/>。
    /// </summary>
    public int? GetConfiguredDiscountInFen(Guid vipProductId)
    {
        if (TargetVipProducts.Count == 0)
        {
            return AmountInFen;
        }

        var target = TargetVipProducts.FirstOrDefault(tp => tp.VipProductId == vipProductId);
        if (target == null)
        {
            return null;
        }

        return target.DiscountInFen ?? AmountInFen;
    }

    /// <summary>
    /// 计算该优惠券对指定商品的实际立减金额（单位：分），结果严格落在 [0, productPriceInFen]。
    /// </summary>
    public int ResolveDiscountInFen(int productPriceInFen, Guid vipProductId)
    {
        var configured = GetConfiguredDiscountInFen(vipProductId);
        if (!configured.HasValue || configured.Value <= 0 || productPriceInFen <= 0)
        {
            return 0;
        }

        return Math.Min(productPriceInFen, configured.Value);
    }

    /// <summary>
    /// 获取该优惠券在已配置范围内的最小与最大立减金额（单位：分），供管理端摘要展示。
    /// </summary>
    public (int MinInFen, int MaxInFen) GetDiscountRangeInFen()
    {
        if (TargetVipProducts.Count == 0)
        {
            return (AmountInFen, AmountInFen);
        }

        var min = int.MaxValue;
        var max = int.MinValue;
        foreach (var target in TargetVipProducts)
        {
            var effective = target.DiscountInFen ?? AmountInFen;
            if (effective < min) min = effective;
            if (effective > max) max = effective;
        }

        return (min, max);
    }
}
