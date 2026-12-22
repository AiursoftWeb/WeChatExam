using System.Security.Claims;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Services.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Controllers.MiniProgramApi;

/// <summary>Membership, catalog and order-history reads do not require a payment gateway.</summary>
[ApiController]
[Route("api/payment")]
public class VipController(
    IVipMembershipService membershipService,
    IVipProductService vipProductService,
    WeChatExamDbContext dbContext) : ControllerBase
{
    /// <summary>
    /// 获取用户的 VIP 状态列表
    /// </summary>
    /// <returns>包含各个 VIP 状态的响应</returns>
    [HttpGet("vip-status")]
    [ProducesResponseType(typeof(VipStatusResponse), StatusCodes.Status200OK)]
    [WeChatUserOnly]
    public async Task<IActionResult> GetVipStatus()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var vips = await membershipService.GetVipStatusListAsync(userId ?? string.Empty);

        var dtos = vips.Select(v => new VipMembershipDto
        {
            VipProductId = v.VipProductId,
            Type = v.VipProduct?.Type ?? VipProductType.Category,
            TotalCategoryId = v.VipProduct?.TotalCategoryId,
            TotalCategoryName = v.VipProduct?.TotalCategory?.Title ?? string.Empty,
            InstitutionId = v.VipProduct?.InstitutionId,
            InstitutionName = v.VipProduct?.Institution?.Title ?? string.Empty,
            CoveredTotalCategoryIds = v.VipProduct?.GetCoveredCategoryIds().Order().ToList() ?? [],
            CoveredTotalCategoryNames = v.VipProduct?.GetCoveredCategoryNames().ToList() ?? [],
            CoveredInstitutionIds = v.VipProduct?.GetCoveredInstitutionIds().Order().ToList() ?? [],
            CoveredInstitutionNames = v.VipProduct?.GetCoveredInstitutionNames().ToList() ?? [],
            ProductName = v.VipProduct?.Name ?? "VIP",
            IsActive = v.IsActive,
            EndTime = v.EndTime
        }).ToList();

        return Ok(new VipStatusResponse
        {
            Memberships = dtos
        });
    }

    /// <summary>
    /// 获取可购买的 VIP 商品列表
    /// </summary>
    /// <returns>启用的 VIP 商品列表</returns>
    [HttpGet("vip-products")]
    public async Task<IActionResult> GetVipProducts(
        [FromQuery] Guid? totalCategoryId = null,
        [FromQuery] VipProductType? type = null,
        [FromQuery] Guid? institutionId = null)
    {
        // Course targets are total categories, never knowledge or question categories.
        // Reject obsolete filters rather than silently returning an unfiltered catalog.
        if (Request.Query.ContainsKey("categoryId"))
            return BadRequest(new { Message = "Specify totalCategoryId." });

        var products = await vipProductService.GetEnabledAsync(totalCategoryId, type, institutionId);

        var dtos = products.Select(p => new
        {
            p.Id,
            p.Name,
            Type = p.Type.ToString(),
            p.TotalCategoryId,
            TotalCategoryName = p.TotalCategory?.Title,
            p.InstitutionId,
            InstitutionName = p.Institution?.Title,
            CoveredTotalCategoryIds = p.GetCoveredCategoryIds().Order().ToList(),
            CoveredTotalCategoryNames = p.GetCoveredCategoryNames(),
            CoveredInstitutionIds = p.GetCoveredInstitutionIds().Order().ToList(),
            CoveredInstitutionNames = p.GetCoveredInstitutionNames(),
            CoveredTargetNames = p.GetCoveredTargetNames(),
            p.PriceInFen,
            p.DurationDays,
            p.MaxPurchasesPerUser,
            p.ReferralDiscountInFen,
            p.ReferralRewardInFen
        }).ToList();

        return Ok(dtos);
    }

    /// <summary>
    /// 查询当前登录学生的个人历史订单（跨 JSAPI 与虚拟支付渠道，只读，不依赖旧版微信支付网关）
    /// </summary>
    [HttpGet("my-orders")]
    [WeChatUserOnly]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(List<MyPaymentOrderDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMyOrders()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        var orders = await dbContext.PaymentOrders.AsNoTracking()
            .Where(o => o.UserId == userId)
            .OrderByDescending(o => o.PaidAt ?? o.CreatedAt)
            .ThenByDescending(o => o.CreatedAt)
            .Take(50)
            .Select(o => new MyPaymentOrderDto
            {
                OutTradeNo = o.OutTradeNo,
                ProductName = o.VipProduct != null ? o.VipProduct.Name : o.Description,
                Status = o.Status.ToString(),
                Channel = o.Channel.ToString(),
                OriginalAmountInFen = o.AmountInFen + o.DiscountInFen,
                DiscountInFen = o.DiscountInFen,
                AmountInFen = o.AmountInFen,
                AppliedCouponCode = o.Coupon != null ? o.Coupon.Code : null,
                CreatedAt = o.CreatedAt,
                PaidAt = o.PaidAt
            })
            .ToListAsync(HttpContext.RequestAborted);

        return Ok(orders);
    }
}
