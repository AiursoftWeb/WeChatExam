using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Identity;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class DistributionPromoAndCsvTests : TestBase
{
    private readonly Guid _channelId = Guid.NewGuid();
    private readonly Guid _asciiCouponId = Guid.NewGuid();
    private readonly Guid _chineseCouponId = Guid.NewGuid();

    private async Task SeedData()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var channel = new DistributionChannel { Id = _channelId, AgencyName = "苏大-张学姐", IsEnabled = true };
        var asciiCoupon = new Coupon
        {
            Id = _asciiCouponId,
            Code = "ZHANG99",
            DistributionChannel = channel,
            AmountInFen = 1000,
            IsSingleUse = false,
            IsEnabled = true
        };
        var chineseCoupon = new Coupon
        {
            Id = _chineseCouponId,
            Code = "苏州大学",
            DistributionChannel = channel,
            AmountInFen = 16810,
            IsSingleUse = false,
            IsEnabled = true
        };
        var student = new User { DisplayName = "考研同学A", UserName = Guid.NewGuid().ToString("N") };
        var otherStudent = new User { DisplayName = "无关学生B", UserName = Guid.NewGuid().ToString("N") };
        db.AddRange(channel, asciiCoupon, chineseCoupon, student, otherStudent);
        db.UserDistributionChannels.Add(new UserDistributionChannel
        {
            UserId = student.Id,
            DistributionChannelId = _channelId
        });

        var dec8 = new DateTime(2026, 12, 8, 15, 2, 56, DateTimeKind.Utc); // 2026-12-08 23:02:56 CST
        var dec9 = new DateTime(2026, 12, 9, 2, 0, 0, DateTimeKind.Utc);   // 2026-12-09 10:00:00 CST

        db.PaymentOrders.AddRange(
            new PaymentOrder
            {
                UserId = student.Id, CouponId = _chineseCouponId, OutTradeNo = "ORD-COUPON-1",
                Description = "苏州大学真题考试回忆版", AmountInFen = 2990, DiscountInFen = 16810,
                Status = PaymentOrderStatus.Paid, PaidAt = dec8
            },
            new PaymentOrder
            {
                UserId = student.Id, CouponId = null, OutTradeNo = "ORD-REPEAT-2",
                Description = "中国音乐史复购", AmountInFen = 19800, DiscountInFen = 0,
                Status = PaymentOrderStatus.Paid, PaidAt = dec9
            },
            new PaymentOrder
            {
                UserId = student.Id, CouponId = _chineseCouponId, OutTradeNo = "ORD-PENDING-3",
                Description = "未支付订单", AmountInFen = 2990, DiscountInFen = 16810,
                Status = PaymentOrderStatus.Pending, PaidAt = null
            },
            new PaymentOrder
            {
                UserId = otherStudent.Id, CouponId = null, OutTradeNo = "ORD-OTHER-4",
                Description = "自然流量订单", AmountInFen = 19800, DiscountInFen = 0,
                Status = PaymentOrderStatus.Paid, PaidAt = dec8
            });

        await db.SaveChangesAsync();
    }

    [TestMethod]
    public async Task ExportCouponAndChannelPurchasesProduceFilteredUtf8BomCsv()
    {
        await SeedData();
        await LoginAsAdmin();

        // 1. Export coupon purchases (all dates)
        var couponResp = await Http.GetAsync($"/DistributionChannels/ExportCouponPurchases/{_chineseCouponId}");
        Assert.AreEqual(HttpStatusCode.OK, couponResp.StatusCode);
        Assert.Contains("text/csv", couponResp.Content.Headers.ContentType?.ToString() ?? string.Empty);
        var couponBytes = await couponResp.Content.ReadAsByteArrayAsync();
        Assert.AreEqual(0xEF, couponBytes[0]);
        var couponCsv = Encoding.UTF8.GetString(couponBytes, 3, couponBytes.Length - 3);
        Assert.Contains("ORD-COUPON-1", couponCsv);
        Assert.Contains("2026-12-08 23:02:56", couponCsv);
        Assert.Contains("198.00,168.10,29.90", couponCsv);
        Assert.DoesNotContain("ORD-REPEAT-2", couponCsv);
        Assert.DoesNotContain("ORD-PENDING-3", couponCsv);

        // 2. Export channel purchases includes both coupon order AND bound-student repeat purchase
        var channelResp = await Http.GetAsync($"/DistributionChannels/ExportChannelPurchases/{_channelId}");
        Assert.AreEqual(HttpStatusCode.OK, channelResp.StatusCode);
        var channelBytes = await channelResp.Content.ReadAsByteArrayAsync();
        var channelCsv = Encoding.UTF8.GetString(channelBytes, 3, channelBytes.Length - 3);
        Assert.Contains("ORD-COUPON-1", channelCsv);
        Assert.Contains("优惠码成交", channelCsv);
        Assert.Contains("ORD-REPEAT-2", channelCsv);
        Assert.Contains("绑定学员复购", channelCsv);
        Assert.DoesNotContain("ORD-PENDING-3", channelCsv);
        Assert.DoesNotContain("ORD-OTHER-4", channelCsv);

        // 3. Date filter narrows channel CSV to Dec 9 CST only
        var dec9Resp = await Http.GetAsync($"/DistributionChannels/ExportChannelPurchases/{_channelId}?from=2026-12-09&to=2026-12-09");
        Assert.AreEqual(HttpStatusCode.OK, dec9Resp.StatusCode);
        var dec9Csv = Encoding.UTF8.GetString(await dec9Resp.Content.ReadAsByteArrayAsync());
        Assert.Contains("ORD-REPEAT-2", dec9Csv);
        Assert.DoesNotContain("ORD-COUPON-1", dec9Csv);

        // 4. Invalid date range returns 400
        var badResp = await Http.GetAsync($"/DistributionChannels/ExportCouponPurchases/{_chineseCouponId}?from=2026-12-10&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.BadRequest, badResp.StatusCode);
    }

    [TestMethod]
    public async Task ExportRequiresPaymentOrderReadPermission()
    {
        await SeedData();
        var (email, password) = await RegisterAndLoginAsync();
        using (var scope = Server!.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var user = await userManager.FindByEmailAsync(email);
            await userManager.AddClaimAsync(user!, new Claim(AppPermissions.Type, AppPermissionNames.CanReadDistributionChannels));
        }

        await PostForm("/Account/Login", new Dictionary<string, string> { ["EmailOrUserName"] = email, ["Password"] = password });
        var resp = await Http.GetAsync($"/DistributionChannels/ExportChannelPurchases/{_channelId}");
        Assert.IsTrue(resp.StatusCode == HttpStatusCode.Forbidden || resp.Headers.Location?.ToString().Contains("/Error/Unauthorized") == true);
    }

    [TestMethod]
    public async Task CouponPromoPageShowsDirectSceneForAsciiAndCompactTokenForChinese()
    {
        await SeedData();
        await LoginAsAdmin();

        var asciiHtml = WebUtility.HtmlDecode(await Http.GetStringAsync(
            $"/DistributionChannels/CouponPromo/{_asciiCouponId}?channelId={_channelId}"));
        Assert.Contains("ZHANG99", asciiHtml);
        Assert.Contains("c=ZHANG99", asciiHtml);
        Assert.Contains("pages/index/index?code=ZHANG99", asciiHtml);

        var chineseHtml = WebUtility.HtmlDecode(await Http.GetStringAsync(
            $"/DistributionChannels/CouponPromo/{_chineseCouponId}?channelId={_channelId}"));
        Assert.Contains("苏州大学", chineseHtml);
        var expectedToken = $"k={ReferralSceneCodec.EncodeGuidToken(_chineseCouponId)}";
        Assert.Contains(expectedToken, chineseHtml);

        // Mismatched channelId must return 404.
        var badChannel = await Http.GetAsync($"/DistributionChannels/CouponQrCode/{_asciiCouponId}?channelId={Guid.NewGuid()}");
        Assert.AreEqual(HttpStatusCode.NotFound, badChannel.StatusCode);
    }

    [TestMethod]
    public async Task ResolveReferralEndpointAndChannelBindingSupportCompactToken()
    {
        await SeedData();
        var token = ReferralSceneCodec.EncodeGuidToken(_chineseCouponId);

        var resp = await Http.GetAsync($"/api/benefit/resolve-referral?k={Uri.EscapeDataString(token)}");
        Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.AreEqual("苏州大学", json.RootElement.GetProperty("code").GetString());

        // Bind a fresh user using the compact token directly.
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var svc = scope.ServiceProvider.GetRequiredService<IDistributionChannelService>();
            var freshUser = new User { DisplayName = "扫码新学员", UserName = Guid.NewGuid().ToString("N") };
            db.Users.Add(freshUser);
            await db.SaveChangesAsync();

            var bound = await svc.BindUserByCouponCodeAsync(freshUser.Id, $"k={token}");
            Assert.IsTrue(bound);

            // Disable coupon -> resolve-referral must return 404.
            var coupon = await db.Coupons.FindAsync(_chineseCouponId);
            coupon!.IsEnabled = false;
            await db.SaveChangesAsync();
        }

        var disabledResp = await Http.GetAsync($"/api/benefit/resolve-referral?k={Uri.EscapeDataString(token)}");
        Assert.AreEqual(HttpStatusCode.NotFound, disabledResp.StatusCode);

        var invalidResp = await Http.GetAsync("/api/benefit/resolve-referral?k=bad-token");
        Assert.AreEqual(HttpStatusCode.NotFound, invalidResp.StatusCode);
    }
}
