using System.ComponentModel.DataAnnotations;
using Aiursoft.UiStack.Layout;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Models.DistributionChannelsViewModels;

public class EditCouponAmountViewModel : UiStackLayoutViewModel
{
    public EditCouponAmountViewModel() => PageTitle = "Edit Coupon Amount";

    public Guid Id { get; set; }
    public Guid ChannelId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty;

    [Required]
    [Display(Name = "Discount Amount (Fen)")]
    [Range(0, int.MaxValue, ErrorMessage = "Enter a whole number of fen between 0 and 2147483647.")]
    public int? AmountInFen { get; set; }

    /// <summary>
    /// 表单提交标记：true 时同步更新适用商品及按商品分档立减；false 时仅更新默认金额（兼容仅提交 AmountInFen 的调用）。
    /// </summary>
    public bool UpdateProductDiscounts { get; set; }

    [Display(Name = "Target Products (Optional)")]
    public List<Guid>? TargetVipProductIds { get; set; }

    public Dictionary<Guid, int?> ProductDiscountsInFen { get; set; } = new();

    public List<VipProduct> AvailableVipProducts { get; set; } = new();
}
