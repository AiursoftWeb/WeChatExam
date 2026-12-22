using System.Security.Claims;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Services.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Aiursoft.WeChatExam.Controllers.MiniProgramApi;

/// <summary>
/// 全民自助好友学习推荐礼遇 API（仅一级直接推荐，小程序端调用）
/// </summary>
[ApiController]
[Route("api/referral")]
[WeChatUserOnly]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ReferralController(
    SelfServiceReferralService referralService,
    IMiniProgramQrCodeService qrCodeService,
    IOptions<AppSettings> appSettings,
    ILogger<ReferralController> logger) : ControllerBase
{
    /// <summary>
    /// 获取当前用户的推荐报名状态、专属码、合规商品礼遇表、冷静期规则与战绩明细
    /// </summary>
    [HttpGet("me")]
    public async Task<IActionResult> GetMe()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        var overview = await referralService.GetOverviewAsync(userId);
        return Ok(overview);
    }

    /// <summary>
    /// 零表单一键报名参与好友推荐活动，自动生成不可猜测专属推广码（幂等）
    /// </summary>
    [HttpPost("enroll")]
    public async Task<IActionResult> Enroll()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        var overview = await referralService.EnrollAsync(userId);
        logger.LogInformation("User {UserId} enrolled in self-service referral program with code {Code}",
            userId, overview.Code);
        return Ok(overview);
    }

    /// <summary>
    /// 填写或更新收款微信号（供运营方月底核销发放推荐礼遇）
    /// </summary>
    [HttpPost("payout-contact")]
    public async Task<IActionResult> UpdatePayoutContact([FromBody] UpdatePayoutContactRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (success, errorMessage, savedContact) = await referralService.UpdatePayoutContactAsync(userId, request.PayoutContact);
        if (!success)
        {
            return BadRequest(new { error = errorMessage });
        }

        return Ok(new { success = true, payoutContact = savedContact });
    }

    /// <summary>
    /// 下载当前用户的专属小程序推广太阳码（PNG/JPEG）
    /// </summary>
    [HttpGet("qrcode")]
    public async Task<IActionResult> GetQrCode(
        [FromQuery] string page = "pages/index/index",
        [FromQuery] string env = "release",
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (available, errorMessage, coupon) = await referralService.GetActiveQrCouponAsync(userId);
        if (!available || coupon == null)
        {
            return BadRequest(new { error = errorMessage ?? "当前推广码未启用" });
        }

        if (!appSettings.Value.WeChatEnabled)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "当前服务器未启用微信小程序太阳码生成服务" });
        }

        var normalizedPage = MiniProgramQrCodeService.AllowedPages.Contains(page) ? page : "pages/index/index";
        var normalizedEnv = MiniProgramQrCodeService.AllowedEnvironments.Contains(env) ? env : "release";
        var scene = ReferralSceneCodec.BuildScene(coupon);

        try
        {
            var result = await qrCodeService.GenerateUnlimitedQrCodeAsync(
                scene, normalizedPage, normalizedEnv, width: 430, cancellationToken);
            Response.Headers.CacheControl = "private, max-age=300";
            return File(result.ImageBytes, result.ContentType);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Failed to generate self-service referral QR code for user {UserId}", userId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "暂时无法生成专属太阳码，请稍后重试" });
        }
    }
}
