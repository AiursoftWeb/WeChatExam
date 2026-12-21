using System.Security.Claims;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Services.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Controllers.MiniProgramApi;

/// <summary>
/// 优惠权益相关 API（小程序端调用）
/// </summary>
[ApiController]
[Route("api/benefit")]
public class BenefitController(
    WeChatExamDbContext db,
    ICouponService couponService,
    ILogger<BenefitController> logger) : ControllerBase
{
    /// <summary>
    /// 通过优惠码/分销码领取权益
    /// </summary>
    /// <param name="code">优惠码内容</param>
    /// <returns>领取结果</returns>
    [HttpPost("claim")]
    [WeChatUserOnly]
    public async Task<IActionResult> Claim([FromQuery] string code)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return BadRequest(new { error = "优惠码不能为空" });
        }

        var (success, errorMessage) = await couponService.ClaimCouponAsync(userId, code);
        if (!success)
        {
            logger.LogWarning("User {UserId} failed to claim coupon {Code}: {ErrorMessage}",
                userId, code, errorMessage);
            return BadRequest(new { error = errorMessage });
        }

        logger.LogInformation("User {UserId} successfully claimed coupon {Code}", userId, code);
        return Ok(new { success = true, message = "权益领取成功" });
    }

    /// <summary>
    /// 只读试算商品使用优惠券后的价格（不领取优惠券、不绑定渠道、不创建订单）
    /// </summary>
    [HttpPost("preview")]
    [WeChatUserOnly]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Preview([FromBody] PreviewCouponRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        var product = await db.VipProducts.AsNoTracking()
            .Include(p => p.BundleCategories)
            .Include(p => p.BundleInstitutions)
            .AsSplitQuery()
            .SingleOrDefaultAsync(p => p.Id == request.VipProductId);
        if (product is not { IsEnabled: true, PriceInFen: >= 0, DurationDays: > 0 } || !product.HasValidTarget())
        {
            return BadRequest(new { error = "该会员商品暂不可用" });
        }

        Coupon? coupon;
        var autoApplied = false;
        if (!string.IsNullOrWhiteSpace(request.CouponCode))
        {
            var validation = await couponService.ValidateCouponAsync(request.CouponCode, request.VipProductId, userId);
            if (!validation.IsValid || validation.Coupon == null)
            {
                return BadRequest(new { error = validation.ErrorMessage ?? "优惠码无效" });
            }

            if (validation.Coupon.GetConfiguredDiscountInFen(product.Id) is not >= 0)
            {
                return BadRequest(new { error = "优惠券金额无效" });
            }

            if (validation.Coupon.IsSingleUse && await db.PaymentOrders.AsNoTracking().AnyAsync(o =>
                    o.CouponId == validation.Coupon.Id &&
                    (o.Status == PaymentOrderStatus.Pending || o.Status == PaymentOrderStatus.Failed)))
            {
                return BadRequest(new { error = "该优惠券正被另一笔待确认订单占用" });
            }

            coupon = validation.Coupon;
        }
        else
        {
            var available = await couponService.GetMyAvailableCouponsAsync(userId);
            var candidates = available
                .Where(c => c.AppliesToProduct(request.VipProductId))
                .Select(c => new
                {
                    Coupon = c,
                    Configured = c.GetConfiguredDiscountInFen(request.VipProductId) ?? -1
                })
                .Where(x => x.Configured >= 0)
                .OrderByDescending(x => Math.Min(product.PriceInFen, x.Configured))
                .ThenByDescending(x => x.Configured)
                .Select(x => x.Coupon)
                .ToList();

            var singleUseIds = candidates.Where(c => c.IsSingleUse).Select(c => c.Id).ToList();
            var reservedSingleUseIds = singleUseIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.PaymentOrders.AsNoTracking()
                    .Where(o => o.CouponId.HasValue && singleUseIds.Contains(o.CouponId.Value) &&
                                (o.Status == PaymentOrderStatus.Pending || o.Status == PaymentOrderStatus.Failed))
                    .Select(o => o.CouponId!.Value)
                    .ToListAsync()).ToHashSet();

            coupon = candidates.FirstOrDefault(c => !c.IsSingleUse || !reservedSingleUseIds.Contains(c.Id));
            autoApplied = coupon != null;
        }

        var originalAmountInFen = product.PriceInFen;
        var discountInFen = coupon == null ? 0 : coupon.ResolveDiscountInFen(originalAmountInFen, product.Id);
        var amountInFen = originalAmountInFen - discountInFen;

        var isAppleClient = string.Equals(request.ClientPlatform, "ios", StringComparison.Ordinal);
        if (isAppleClient && amountInFen > 0 && amountInFen < 100)
        {
            return BadRequest(new { error = "Apple 支付的实付金额至少为 1 元，请更换其他优惠码。" });
        }

        return Ok(new PreviewCouponResponse
        {
            OriginalAmountInFen = originalAmountInFen,
            DiscountInFen = discountInFen,
            AmountInFen = amountInFen,
            AppliedCouponCode = coupon?.Code.Trim(),
            AutoApplied = autoApplied
        });
    }

    /// <summary>
    /// 获取当前用户已领取的所有可用权益
    /// </summary>
    /// <returns>可用优惠券列表</returns>
    [HttpGet("my")]
    [WeChatUserOnly]
    public async Task<IActionResult> MyBenefits()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        var claimedCoupons = await couponService.GetMyAvailableCouponsAsync(userId);

        var dtos = claimedCoupons.Select(c => new
        {
            c.Code,
            c.AmountInFen,
            c.IsSingleUse,
            TargetProducts = c.TargetVipProducts.Select(tp => tp.VipProductId).ToList(),
            ProductDiscounts = c.TargetVipProducts
                .Where(tp => tp.DiscountInFen.HasValue)
                .GroupBy(tp => tp.VipProductId)
                .ToDictionary(g => g.Key, g => g.First().DiscountInFen!.Value)
        });

        return Ok(dtos);
    }

    /// <summary>
    /// 将小程序太阳码中的短 token（k=...）解析回原始优惠码，供中文/长优惠码使用。
    /// 仅返回当前启用的渠道与优惠码，不暴露任何隐私或禁用码。
    /// </summary>
    [HttpGet("resolve-referral")]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> ResolveReferral([FromQuery] string? k)
    {
        if (!ReferralSceneCodec.TryDecodeGuidToken(k, out var couponId))
        {
            return NotFound();
        }

        var coupon = await db.Coupons.AsNoTracking()
            .Include(c => c.DistributionChannel)
            .FirstOrDefaultAsync(c => c.Id == couponId);

        if (coupon is not { IsEnabled: true, DistributionChannel.IsEnabled: true })
        {
            return NotFound();
        }

        return Ok(new { code = coupon.Code.Trim() });
    }
}
