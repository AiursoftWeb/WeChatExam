using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Aiursoft.DbTools;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Tests.TestServices;
using Microsoft.EntityFrameworkCore;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class BenefitPreviewTests
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });
    private IHost? _server;
    private string _database = null!;
    private readonly Guid _productId = Guid.NewGuid();
    private readonly Guid _otherProductId = Guid.NewGuid();
    private readonly Guid _disabledProductId = Guid.NewGuid();
    private readonly StubWeChatService _login = new();

    [TestInitialize]
    public async Task Initialize()
    {
        _database = Path.Combine(Path.GetTempPath(), $"benefit-preview-{Guid.NewGuid():N}.db");
        TestStartupWithMockWeChat.SqliteConnectionString = $"Data Source={_database}";
        TestStartupWithMockWeChat.MockWeChatService = _login;
        TestStartupWithMockWeChat.MockWeChatPayService = new StubWeChatPayService();
        TestStartupWithMockWeChat.MockDistributionChannelService = new StubDistributionChannelService();
        using var reservation = new TestPortReservation();
        _http.BaseAddress = new Uri($"http://localhost:{reservation.Port}");
        _server = await AppAsync<TestStartupWithMockWeChat>([
            "--AppSettings:WeChatEnabled=true",
            "--AppSettings:WeChat:AppId=test-app",
            "--AppSettings:WeChat:AppSecret=synthetic-app-secret-with-at-least-32-characters"
        ], port: reservation.Port);
        reservation.ConfigureServer(_server);
        await _server.UpdateDbAsync<WeChatExamDbContext>();
        await _server.SeedAsync();
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var category = new TotalCategory { Title = "Chinese Music History" };
            var otherCategory = new TotalCategory { Title = "Western Music History" };
            var channel = new DistributionChannel { Id = Guid.NewGuid(), AgencyName = "Preview Channel" };
            var product = new VipProduct { Id = _productId, Name = "Course A", TotalCategory = category, PriceInFen = 19800, DurationDays = 20, IsEnabled = true };
            var otherProduct = new VipProduct { Id = _otherProductId, Name = "Course B", TotalCategory = otherCategory, PriceInFen = 19800, DurationDays = 20, IsEnabled = true };
            var disabledProduct = new VipProduct { Id = _disabledProductId, Name = "Disabled", TotalCategory = category, PriceInFen = 19800, DurationDays = 20, IsEnabled = false };

            var publicCoupon = new Coupon { Code = "SAVE18810", DistributionChannel = channel, AmountInFen = 18810, IsSingleUse = false, IsEnabled = true };
            var freeCoupon = new Coupon { Code = "FREE100", DistributionChannel = channel, AmountInFen = 19800, IsSingleUse = false, IsEnabled = true };
            var tinyPayableCoupon = new Coupon { Code = "LEAVE50FEN", DistributionChannel = channel, AmountInFen = 19750, IsSingleUse = false, IsEnabled = true };
            var disabledCoupon = new Coupon { Code = "DISABLED10", DistributionChannel = channel, AmountInFen = 1000, IsSingleUse = false, IsEnabled = false };
            var otherOnlyCoupon = new Coupon { Code = "ONLYB", DistributionChannel = channel, AmountInFen = 5000, IsSingleUse = false, IsEnabled = true };
            var singleUseCoupon = new Coupon { Code = "SINGLE50", DistributionChannel = channel, AmountInFen = 5000, IsSingleUse = true, IsEnabled = true };
            var smallerClaimedCoupon = new Coupon { Code = "CLAIMED20", DistributionChannel = channel, AmountInFen = 2000, IsSingleUse = false, IsEnabled = true };

            db.AddRange(
                product, otherProduct, disabledProduct,
                publicCoupon, freeCoupon, tinyPayableCoupon, disabledCoupon,
                otherOnlyCoupon, singleUseCoupon, smallerClaimedCoupon,
                new CouponVipProduct { Coupon = otherOnlyCoupon, VipProduct = otherProduct });
            await db.SaveChangesAsync();
        }
        await _server.StartAsync();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        if (_server != null)
        {
            await _server.StopAsync();
            _server.Dispose();
        }
        _http.Dispose();
        TestStartupWithMockWeChat.SqliteConnectionString = null;
        TestStartupWithMockWeChat.MockWeChatService = null;
        TestStartupWithMockWeChat.MockWeChatPayService = null;
        TestStartupWithMockWeChat.MockDistributionChannelService = null;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_database)) File.Delete(_database);
    }

    private async Task<string> SignInAsync(string openId = "preview-openid")
    {
        _login.Sessions[openId] = new WeChatSessionResult
        {
            IsSuccess = true,
            OpenId = openId,
            SessionKey = "preview-session"
        };
        using var response = await _http.PostAsJsonAsync("/api/Auth/login", new Code2SessionDto { Code = openId });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var token = (await response.Content.ReadFromJsonAsync<TokenDto>())!.Token;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        return (await db.Users.SingleAsync(u => u.MiniProgramOpenId == openId)).Id;
    }

    [TestMethod]
    public async Task AnonymousPreviewReturnsUnauthorized()
    {
        using var response = await _http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = _productId });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ExplicitCouponPreviewComputesDiscountWithoutDatabaseSideEffects()
    {
        await SignInAsync();
        using var response = await _http.PostAsJsonAsync("/api/benefit/preview", new
        {
            vipProductId = _productId,
            couponCode = "  save18810  "
        });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl!.NoStore);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.IsTrue(root.GetProperty("success").GetBoolean());
        Assert.AreEqual(19800, root.GetProperty("originalAmountInFen").GetInt32());
        Assert.AreEqual(18810, root.GetProperty("discountInFen").GetInt32());
        Assert.AreEqual(990, root.GetProperty("amountInFen").GetInt32());
        Assert.AreEqual("SAVE18810", root.GetProperty("appliedCouponCode").GetString());
        Assert.IsFalse(root.GetProperty("autoApplied").GetBoolean());

        // Strictly read-only: no claim, no channel binding, no order, no coupon usage.
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        Assert.AreEqual(0, await db.UserClaimedCoupons.CountAsync());
        Assert.AreEqual(0, await db.UserDistributionChannels.CountAsync());
        Assert.AreEqual(0, await db.PaymentOrders.CountAsync());
        Assert.AreEqual(0, await db.CouponUsages.CountAsync());
    }

    [TestMethod]
    public async Task ExplicitCouponPreviewRejectsInvalidDisabledWrongProductAndReservedCoupons()
    {
        var userId = await SignInAsync();

        foreach (var (code, expectedSubstring) in new[]
        {
            ("NONEXISTENT", "无效"),
            ("DISABLED10", "禁用"),
            ("ONLYB", "不适用")
        })
        {
            using var res = await _http.PostAsJsonAsync("/api/benefit/preview", new
            {
                vipProductId = _productId,
                couponCode = code
            });
            Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Contains(expectedSubstring, body);
        }

        // Reserve the single-use coupon in a pending order.
        using (var scope = _server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var single = await db.Coupons.SingleAsync(c => c.Code == "SINGLE50");
            db.PaymentOrders.Add(new PaymentOrder
            {
                OutTradeNo = "WCV-RESERVE-1",
                UserId = userId,
                VipProductId = _productId,
                CouponId = single.Id,
                AmountInFen = 14800,
                DiscountInFen = 5000,
                Description = "Reserved",
                Status = PaymentOrderStatus.Pending,
                Channel = PaymentChannel.WeChatVirtual,
                ExpiredAt = DateTime.UtcNow.AddMinutes(30)
            });
            await db.SaveChangesAsync();
        }

        using var reservedRes = await _http.PostAsJsonAsync("/api/benefit/preview", new
        {
            vipProductId = _productId,
            couponCode = "SINGLE50"
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, reservedRes.StatusCode);
        Assert.Contains("占用", await reservedRes.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task EmptyCouponCodeAutoAppliesBestUnreservedClaimedCoupon()
    {
        var userId = await SignInAsync();

        // No claimed coupons yet -> full price, no coupon applied.
        using (var noneRes = await _http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = _productId }))
        {
            Assert.AreEqual(HttpStatusCode.OK, noneRes.StatusCode);
            using var json = JsonDocument.Parse(await noneRes.Content.ReadAsStringAsync());
            Assert.AreEqual(19800, json.RootElement.GetProperty("amountInFen").GetInt32());
            Assert.AreEqual(0, json.RootElement.GetProperty("discountInFen").GetInt32());
            Assert.IsFalse(json.RootElement.GetProperty("autoApplied").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, json.RootElement.GetProperty("appliedCouponCode").ValueKind);
        }

        // Claim both SINGLE50 (5000 fen) and CLAIMED20 (2000 fen); reserve SINGLE50 with a Pending order.
        using (var scope = _server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var single = await db.Coupons.SingleAsync(c => c.Code == "SINGLE50");
            var smaller = await db.Coupons.SingleAsync(c => c.Code == "CLAIMED20");
            db.UserClaimedCoupons.AddRange(
                new UserClaimedCoupon { UserId = userId, CouponId = single.Id, IsUsed = false },
                new UserClaimedCoupon { UserId = userId, CouponId = smaller.Id, IsUsed = false });
            db.PaymentOrders.Add(new PaymentOrder
            {
                OutTradeNo = "WCV-RESERVE-2",
                UserId = userId,
                VipProductId = _otherProductId,
                CouponId = single.Id,
                AmountInFen = 14800,
                DiscountInFen = 5000,
                Description = "Reserved",
                Status = PaymentOrderStatus.Pending,
                Channel = PaymentChannel.WeChatVirtual,
                ExpiredAt = DateTime.UtcNow.AddMinutes(30)
            });
            await db.SaveChangesAsync();
        }

        // Auto-preview skips reserved SINGLE50 and selects CLAIMED20.
        using var autoRes = await _http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = _productId });
        Assert.AreEqual(HttpStatusCode.OK, autoRes.StatusCode);
        using var autoJson = JsonDocument.Parse(await autoRes.Content.ReadAsStringAsync());
        Assert.AreEqual(2000, autoJson.RootElement.GetProperty("discountInFen").GetInt32());
        Assert.AreEqual(17800, autoJson.RootElement.GetProperty("amountInFen").GetInt32());
        Assert.AreEqual("CLAIMED20", autoJson.RootElement.GetProperty("appliedCouponCode").GetString());
        Assert.IsTrue(autoJson.RootElement.GetProperty("autoApplied").GetBoolean());
    }

    [TestMethod]
    public async Task PreviewEnforcesAppleMinimumOneYuanRuleOnIosOnly()
    {
        await SignInAsync();

        // 0.50 yuan payable on iOS -> rejected with clear Chinese message.
        using var iosTiny = await _http.PostAsJsonAsync("/api/benefit/preview", new
        {
            vipProductId = _productId,
            couponCode = "LEAVE50FEN",
            clientPlatform = "ios"
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, iosTiny.StatusCode);
        Assert.Contains("1 元", await iosTiny.Content.ReadAsStringAsync());

        // 0.50 yuan payable on Android/other -> allowed.
        using var otherTiny = await _http.PostAsJsonAsync("/api/benefit/preview", new
        {
            vipProductId = _productId,
            couponCode = "LEAVE50FEN",
            clientPlatform = "other"
        });
        Assert.AreEqual(HttpStatusCode.OK, otherTiny.StatusCode);
        using var otherJson = JsonDocument.Parse(await otherTiny.Content.ReadAsStringAsync());
        Assert.AreEqual(50, otherJson.RootElement.GetProperty("amountInFen").GetInt32());

        // 0.00 yuan fully discounted order on iOS -> allowed (local fulfillment).
        using var iosFree = await _http.PostAsJsonAsync("/api/benefit/preview", new
        {
            vipProductId = _productId,
            couponCode = "FREE100",
            clientPlatform = "ios"
        });
        Assert.AreEqual(HttpStatusCode.OK, iosFree.StatusCode);
        using var freeJson = JsonDocument.Parse(await iosFree.Content.ReadAsStringAsync());
        Assert.AreEqual(0, freeJson.RootElement.GetProperty("amountInFen").GetInt32());
    }

    [TestMethod]
    public async Task PreviewRejectsDisabledOrMissingProduct()
    {
        await SignInAsync();
        foreach (var id in new[] { _disabledProductId, Guid.NewGuid() })
        {
            using var res = await _http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = id });
            Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }
}
