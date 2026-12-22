using System.ComponentModel.DataAnnotations;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Models.MiniProgramApi;

/// <summary>
/// 创建支付订单请求
/// </summary>
public class CreatePaymentOrderRequest
{
    [Required]
    public Guid VipProductId { get; set; }

    /// <summary>
    /// 优惠码（可选）
    /// </summary>
    public string? CouponCode { get; set; }
}

/// <summary>
/// 创建支付订单响应
/// </summary>
public class CreatePaymentOrderResponse
{
    // These amounts describe the saved order, including retries after catalog changes.
    public int OriginalAmountInFen { get; set; }
    public int DiscountInFen { get; set; }
    public int AmountInFen { get; set; }
    public string? AppliedCouponCode { get; set; }

    public bool Success { get; set; }
    public string? OutTradeNo { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// 小程序调起支付参数
    /// </summary>
    public PaymentJsApiParams? PayParams { get; set; }
}

/// <summary>
/// 小程序调起支付参数
/// </summary>
public class PaymentJsApiParams
{
    public string AppId { get; set; } = string.Empty;
    public string TimeStamp { get; set; } = string.Empty;
    public string NonceStr { get; set; } = string.Empty;
    public string Package { get; set; } = string.Empty;
    public string SignType { get; set; } = "RSA";
    public string PaySign { get; set; } = string.Empty;
}

/// <summary>
/// 订单状态响应
/// </summary>
public class PaymentOrderStatusResponse
{
    public string OutTradeNo { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int AmountInFen { get; set; }
    public string? WechatTransactionId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PaidAt { get; set; }
}

/// <summary>
/// VIP 状态响应
/// </summary>
public class VipStatusResponse
{
    public List<VipMembershipDto> Memberships { get; set; } = [];
}

public class VipMembershipDto
{
    public Guid VipProductId { get; set; }
    public VipProductType Type { get; set; }
    public Guid? TotalCategoryId { get; set; }
    public string TotalCategoryName { get; set; } = string.Empty;
    public Guid? InstitutionId { get; set; }
    public string InstitutionName { get; set; } = string.Empty;
    public List<Guid> CoveredTotalCategoryIds { get; set; } = [];
    public List<string> CoveredTotalCategoryNames { get; set; } = [];
    public List<Guid> CoveredInstitutionIds { get; set; } = [];
    public List<string> CoveredInstitutionNames { get; set; } = [];
    public string ProductName { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public DateTime? EndTime { get; set; }
}

/// <summary>
/// 学生个人支付订单摘要（只读，供小程序「我的订单」展示与复制单号售后核查）
/// </summary>
public sealed class MyPaymentOrderDto
{
    public string OutTradeNo { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Channel { get; set; } = string.Empty;
    public int OriginalAmountInFen { get; set; }
    public int DiscountInFen { get; set; }
    public int AmountInFen { get; set; }
    public string? AppliedCouponCode { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PaidAt { get; set; }
}
