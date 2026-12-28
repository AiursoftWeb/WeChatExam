using System.ComponentModel.DataAnnotations;

namespace Aiursoft.WeChatExam.Models.MiniProgramApi;

public class UpdatePayoutContactRequest
{
    [StringLength(128)]
    public string? PayoutContact { get; set; }
}

public sealed class ReferralEligibleProductDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public int PriceInFen { get; init; }
    public int DurationDays { get; init; }
    public int ReferralDiscountInFen { get; init; }
    public int ReferralRewardInFen { get; init; }
    public IReadOnlyList<string> CoveredTargetNames { get; init; } = [];
}

public sealed class ReferralSummaryDto
{
    public int TotalInvitedCount { get; init; }
    public int PaidOrderCount { get; init; }
    public int RefundedOrderCount { get; init; }
    public long CurrentMonthSettleableRewardInFen { get; init; }
    public long InCoolingOffRewardInFen { get; init; }
    public long TotalMaturedRewardInFen { get; init; }
}

public sealed class ReferralOrderItemDto
{
    public string MaskedStudentName { get; init; } = string.Empty;
    public string ProductName { get; init; } = string.Empty;
    public int PaidAmountInFen { get; init; }
    public int DiscountInFen { get; init; }
    public int ReferralRewardInFen { get; init; }
    public DateTime? PaidAtUtc { get; init; }
    public DateTime? MaturesAtUtc { get; init; }
    public string SettlementStatus { get; init; } = string.Empty;
    public string? SettlementMonth { get; init; }
}

public sealed class ReferralDailyStatDto
{
    public string Date { get; init; } = string.Empty;
    public int PaidOrderCount { get; init; }
    public long RewardInFen { get; init; }
}

public sealed class ReferralOverviewResponse
{
    public bool Enrolled { get; init; }
    public bool IsEnabled { get; init; }
    public string? Code { get; init; }
    public string? SharePath { get; init; }
    public string? PayoutContact { get; init; }
    public int CoolingOffDays { get; init; }
    public string OperatorName { get; init; } = string.Empty;
    public string TechnicalProvider { get; init; } = string.Empty;
    public IReadOnlyList<ReferralEligibleProductDto> EligibleProducts { get; init; } = [];
    public ReferralSummaryDto Summary { get; init; } = new();
    public IReadOnlyList<ReferralDailyStatDto> Last30DaysStats { get; init; } = [];
    public IReadOnlyList<ReferralOrderItemDto> RecentOrders { get; init; } = [];
}
