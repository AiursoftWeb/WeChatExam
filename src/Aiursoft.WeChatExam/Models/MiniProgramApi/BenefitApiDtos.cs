using System.ComponentModel.DataAnnotations;

namespace Aiursoft.WeChatExam.Models.MiniProgramApi;

public class PreviewCouponRequest
{
    [Required]
    public Guid VipProductId { get; set; }

    [StringLength(256)]
    public string? CouponCode { get; set; }

    [RegularExpression("^(ios|other)$")]
    public string? ClientPlatform { get; set; }
}

public class PreviewCouponResponse
{
    public bool Success => true;
    public int OriginalAmountInFen { get; init; }
    public int DiscountInFen { get; init; }
    public int AmountInFen { get; init; }
    public string? AppliedCouponCode { get; init; }
    public bool AutoApplied { get; init; }
}
