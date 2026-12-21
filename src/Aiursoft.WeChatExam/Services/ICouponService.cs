using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Services;

public interface ICouponService
{
    Task<Coupon?> GetByCodeAsync(string code);
    Task<Coupon?> GetByIdAsync(Guid id);
    Task<List<Coupon>> GetByChannelAsync(Guid channelId);
    Task<Coupon> CreateAsync(
        Guid channelId,
        string code,
        int amountInFen,
        bool isSingleUse,
        List<Guid>? targetVipProductIds = null,
        IReadOnlyDictionary<Guid, int?>? productDiscountsInFen = null);
    Task<(bool IsValid, string? ErrorMessage, Coupon? Coupon)> ValidateCouponAsync(string code, Guid vipProductId, string userId);
    Task RecordUsageAsync(Guid couponId, string userId, Guid paymentOrderId, int discountInFen);
    Task<CouponDeletionSummary> GetDeletionSummaryAsync(Guid id);
    Task DeleteAsync(Guid id);
    Task UpdateAmountAsync(Guid id, int amountInFen);
    Task UpdateDiscountsAsync(
        Guid id,
        int amountInFen,
        List<Guid>? targetVipProductIds,
        IReadOnlyDictionary<Guid, int?>? productDiscountsInFen = null);
    Task SetEnabledAsync(Guid id, bool isEnabled);
    Task<(bool Success, string? ErrorMessage)> ClaimCouponAsync(string userId, string code);
    Task<Coupon?> GetBestApplicableCouponAsync(string userId, Guid vipProductId);
    Task<List<Coupon>> GetMyAvailableCouponsAsync(string userId);
}
