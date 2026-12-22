using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Aiursoft.WeChatExam.Entities;

/// <summary>
/// 分销渠道实体，用于追踪机构/代理的推广效果
/// </summary>
public class DistributionChannel
{
    [Key]
    public Guid Id { get; init; }

    /// <summary>
    /// 机构/代理名称
    /// </summary>
    [Required]
    [MaxLength(200)]
    public required string AgencyName { get; set; }

    /// <summary>
    /// 渠道是否启用。禁用后不接受新用户绑定，但不影响历史统计
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 是否为用户自助报名的「好友推荐」渠道（与机构/小红书人工渠道区分）
    /// </summary>
    public bool IsSelfService { get; set; }

    /// <summary>
    /// 自助推广渠道归属用户 ID（每名用户最多一个自助渠道；机构渠道为 null）
    /// </summary>
    [MaxLength(450)]
    public string? OwnerUserId { get; set; }

    [ForeignKey(nameof(OwnerUserId))]
    public User? OwnerUser { get; set; }

    /// <summary>
    /// 推广人留存的收款联系方式（如微信号），供运营月底核销打款
    /// </summary>
    [MaxLength(128)]
    public string? PayoutContact { get; set; }

    /// <summary>
    /// 渠道创建时间
    /// </summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// 渠道拥有的优惠码
    /// </summary>
    [InverseProperty(nameof(Coupon.DistributionChannel))]
    public IEnumerable<Coupon> Coupons { get; init; } = new List<Coupon>();


    /// <summary>
    /// 通过该渠道绑定的用户关联记录
    /// </summary>
    [InverseProperty(nameof(UserDistributionChannel.DistributionChannel))]
    public IEnumerable<UserDistributionChannel> UserDistributionChannels { get; init; } = new List<UserDistributionChannel>();
}
