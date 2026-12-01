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
    /// 是否启用（管理员可禁用某个 VIP 商品）
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 创建时间
    /// </summary>
    public DateTime CreationTime { get; init; } = DateTime.UtcNow;
}
