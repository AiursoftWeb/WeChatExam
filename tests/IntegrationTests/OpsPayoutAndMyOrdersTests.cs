using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aiursoft.DbTools;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Tests.TestServices;
using Microsoft.EntityFrameworkCore;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class OpsPayoutAndMyOrdersTests : TestBase
{
    [TestMethod]
    public async Task MyOrdersEndpointIsolatesBuyerAndReturnsCrossChannelOrdersNewestFirst()
    {
        var directory = Directory.CreateTempSubdirectory("MyOrdersApi-").FullName;
        IHost? customServer = null;
        var weChatStub = new StubWeChatService();
        TestStartupWithMockWeChat.MockWeChatService = weChatStub;
        // Explicitly omit IWeChatPayService to verify /api/payment/my-orders works on pure Virtual Payment deployments.
        TestStartupWithMockWeChat.MockWeChatPayService = null;
        try
        {
            using var reservation = new TestPortReservation();
            Http.BaseAddress = new Uri($"http://localhost:{reservation.Port}");
            Http.DefaultRequestHeaders.Authorization = null;
            customServer = await AppAsync<TestStartupWithMockWeChat>([
                "--applicationName", "Aiursoft.WeChatExam",
                $"--Storage:Path={directory}/storage"
            ], port: reservation.Port);
            reservation.ConfigureServer(customServer);
            await customServer.UpdateDbAsync<WeChatExamDbContext>();
            await customServer.SeedAsync();
            await customServer.StartAsync();

            // Anonymous must be rejected with 401.
            using (var anonRes = await Http.GetAsync("/api/payment/my-orders"))
            {
                Assert.AreEqual(HttpStatusCode.Unauthorized, anonRes.StatusCode);
            }

            // Login buyer A & buyer B via mock WeChat login.
            var tokenA = await LoginWeChatAsync(Http, weChatStub, "openid-orders-a");
            var tokenB = await LoginWeChatAsync(Http, weChatStub, "openid-orders-b");

            using (var scope = customServer.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var userA = await db.Users.SingleAsync(u => u.MiniProgramOpenId == "openid-orders-a");
                var userB = await db.Users.SingleAsync(u => u.MiniProgramOpenId == "openid-orders-b");
                var cat = new TotalCategory { Title = "中国音乐史" };
                var prod = new VipProduct
                {
                    Name = "三科一卡通",
                    Type = VipProductType.Category,
                    TotalCategory = cat,
                    PriceInFen = 19800,
                    DurationDays = 365
                };
                var channel = new DistributionChannel { AgencyName = "小红书渠道", IsEnabled = true };
                var coupon = new Coupon { Code = "XHS80", DistributionChannel = channel, AmountInFen = 8000 };
                db.AddRange(cat, prod, channel, coupon);
                db.PaymentOrders.AddRange(
                    new PaymentOrder
                    {
                        UserId = userA.Id,
                        VipProduct = prod,
                        Coupon = coupon,
                        OutTradeNo = "ORD-A-OLD-JSAPI",
                        Description = "旧单描述",
                        AmountInFen = 11800,
                        DiscountInFen = 8000,
                        Channel = PaymentChannel.WeChatJsApi,
                        Status = PaymentOrderStatus.Paid,
                        CreatedAt = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
                        PaidAt = new DateTime(2026, 11, 1, 10, 1, 0, DateTimeKind.Utc)
                    },
                    new PaymentOrder
                    {
                        UserId = userA.Id,
                        VipProduct = prod,
                        OutTradeNo = "ORD-A-NEW-VIRTUAL",
                        Description = "虚拟支付订单",
                        AmountInFen = 19800,
                        DiscountInFen = 0,
                        Channel = PaymentChannel.WeChatVirtual,
                        Status = PaymentOrderStatus.Refunded,
                        CreatedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
                        PaidAt = new DateTime(2026, 12, 10, 8, 2, 0, DateTimeKind.Utc)
                    },
                    new PaymentOrder
                    {
                        UserId = userB.Id,
                        VipProduct = prod,
                        OutTradeNo = "ORD-B-SECRET",
                        Description = "他人订单",
                        AmountInFen = 19800,
                        DiscountInFen = 0,
                        Channel = PaymentChannel.WeChatVirtual,
                        Status = PaymentOrderStatus.Paid,
                        CreatedAt = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc),
                        PaidAt = new DateTime(2026, 12, 12, 8, 2, 0, DateTimeKind.Utc)
                    });
                await db.SaveChangesAsync();
            }

            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            using var resA = await Http.GetAsync("/api/payment/my-orders");
            Assert.AreEqual(HttpStatusCode.OK, resA.StatusCode);
            Assert.IsTrue(resA.Headers.CacheControl?.NoStore == true);
            var listA = await resA.Content.ReadFromJsonAsync<List<MyPaymentOrderDto>>();
            Assert.IsNotNull(listA);
            Assert.HasCount(2, listA);
            Assert.AreEqual("ORD-A-NEW-VIRTUAL", listA[0].OutTradeNo);
            Assert.AreEqual("Refunded", listA[0].Status);
            Assert.AreEqual("WeChatVirtual", listA[0].Channel);
            Assert.AreEqual(19800, listA[0].OriginalAmountInFen);
            Assert.AreEqual("ORD-A-OLD-JSAPI", listA[1].OutTradeNo);
            Assert.AreEqual("Paid", listA[1].Status);
            Assert.AreEqual("三科一卡通", listA[1].ProductName);
            Assert.AreEqual(19800, listA[1].OriginalAmountInFen);
            Assert.AreEqual(8000, listA[1].DiscountInFen);
            Assert.AreEqual(11800, listA[1].AmountInFen);
            Assert.AreEqual("XHS80", listA[1].AppliedCouponCode);

            // Buyer B only sees buyer B's order.
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
            using var resB = await Http.GetAsync("/api/payment/my-orders");
            Assert.AreEqual(HttpStatusCode.OK, resB.StatusCode);
            var listB = await resB.Content.ReadFromJsonAsync<List<MyPaymentOrderDto>>();
            Assert.IsNotNull(listB);
            Assert.HasCount(1, listB);
            Assert.AreEqual("ORD-B-SECRET", listB[0].OutTradeNo);
        }
        finally
        {
            Http.DefaultRequestHeaders.Authorization = null;
            TestStartupWithMockWeChat.MockWeChatService = null;
            TestStartupWithMockWeChat.MockWeChatPayService = null;
            if (customServer != null)
            {
                await customServer.StopAsync();
                customServer.Dispose();
            }
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public async Task AccountingOpsPayoutCalculatorDeduplicatesMonthlyBuyersExcludesRefundsAndFreeAndExportsCsv()
    {
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var u1 = new User { DisplayName = "学员1", UserName = Guid.NewGuid().ToString("N") };
            var u2 = new User { DisplayName = "学员2", UserName = Guid.NewGuid().ToString("N") };
            var u3 = new User { DisplayName = "退款学员", UserName = Guid.NewGuid().ToString("N") };
            var u4 = new User { DisplayName = "零元兑换学员", UserName = Guid.NewGuid().ToString("N") };
            db.AddRange(u1, u2, u3, u4);

            // Use a dedicated month (2025-07 Beijing time) isolated from any other test data.
            db.PaymentOrders.AddRange(
                new PaymentOrder
                {
                    UserId = u1.Id, OutTradeNo = "OPS-1", Description = "A", AmountInFen = 11800, DiscountInFen = 8000,
                    Status = PaymentOrderStatus.Paid, PaidAt = new DateTime(2025, 7, 5, 4, 0, 0, DateTimeKind.Utc)
                },
                new PaymentOrder
                {
                    UserId = u1.Id, OutTradeNo = "OPS-2", Description = "B", AmountInFen = 2990, DiscountInFen = 1000,
                    Status = PaymentOrderStatus.Paid, PaidAt = new DateTime(2025, 7, 18, 4, 0, 0, DateTimeKind.Utc)
                },
                new PaymentOrder
                {
                    UserId = u2.Id, OutTradeNo = "OPS-3", Description = "C", AmountInFen = 14800, DiscountInFen = 5000,
                    Status = PaymentOrderStatus.Paid, PaidAt = new DateTime(2025, 7, 20, 4, 0, 0, DateTimeKind.Utc)
                },
                new PaymentOrder
                {
                    UserId = u3.Id, OutTradeNo = "OPS-4", Description = "Refunded", AmountInFen = 19800, DiscountInFen = 0,
                    Status = PaymentOrderStatus.Refunded, PaidAt = new DateTime(2025, 7, 22, 4, 0, 0, DateTimeKind.Utc)
                },
                new PaymentOrder
                {
                    UserId = u4.Id, OutTradeNo = "OPS-5", Description = "Free", AmountInFen = 0, DiscountInFen = 19800,
                    Status = PaymentOrderStatus.Paid, PaidAt = new DateTime(2025, 7, 23, 4, 0, 0, DateTimeKind.Utc)
                });
            await db.SaveChangesAsync();
        }

        // Unauthenticated cannot access CSV export.
        using (var anonCsv = await Http.GetAsync("/Accounting/ExportOpsPayoutCsv"))
        {
            Assert.AreNotEqual(HttpStatusCode.OK, anonCsv.StatusCode);
        }

        await LoginAsAdmin();
        var html = WebUtility.HtmlDecode(await Http.GetStringAsync("/Accounting?bonusPerBuyer=4.50"));
        Assert.Contains("id=\"ops-payout-table\"", html);
        Assert.Contains("2025-07", html);
        Assert.Contains("data-ops-buyers=\"2\"", html);
        Assert.Contains("¥295.90", html);
        Assert.Contains("¥9.00", html);

        using var csvRes = await Http.GetAsync("/Accounting/ExportOpsPayoutCsv?bonusPerBuyer=4.50");
        Assert.AreEqual(HttpStatusCode.OK, csvRes.StatusCode);
        Assert.AreEqual("text/csv", csvRes.Content.Headers.ContentType?.MediaType);
        var bytes = await csvRes.Content.ReadAsByteArrayAsync();
        Assert.IsTrue(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "Expected UTF-8 BOM");
        var csvText = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("\"2025-07\",2,3,295.90,1,1,4.50,9.00", csvText);
    }

    private static async Task<string> LoginWeChatAsync(HttpClient client, StubWeChatService stub, string openId)
    {
        stub.Sessions[openId] = new WeChatSessionResult
        {
            IsSuccess = true,
            OpenId = openId,
            SessionKey = $"session-{openId}"
        };
        using var res = await client.PostAsJsonAsync("/api/Auth/login", new Code2SessionDto { Code = openId });
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<TokenDto>())!.Token;
    }
}

[TestClass]
public class VipProductsReadinessBannerTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        "--AppSettings:WeChatEnabled=false",
        "--AppSettings:WeChat:AppId=wx1234567890abcdef",
        "--AppSettings:WeChat:VirtualPayment:OfferId=1450000001",
        "--AppSettings:WeChat:VirtualPayment:Environment=1",
        "--AppSettings:WeChat:VirtualPayment:GoodsSync:Enabled=true",
        "--AppSettings:WeChat:VirtualPayment:GoodsSync:PictureUrl=https://example.com/icon.png"
    ];

    [TestMethod]
    public async Task VipProductsIndexShowsVirtualPaymentReadinessSummaryWhenGoodsSyncEnabled()
    {
        Guid scopedCatId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var cat = new TotalCategory { Title = "西方音乐史-就绪看板测试" };
            db.TotalCategories.Add(cat);
            await db.SaveChangesAsync();
            scopedCatId = cat.Id;

            var readyProduct = new VipProduct
            {
                Name = "西音史年卡",
                Type = VipProductType.Category,
                TotalCategoryId = cat.Id,
                PriceInFen = 6990,
                DurationDays = 365,
                IsEnabled = true,
                ReferralDiscountInFen = 1500,
                ReferralRewardInFen = 1500
            };
            var pendingProduct = new VipProduct
            {
                Name = "西音史月卡",
                Type = VipProductType.Category,
                TotalCategoryId = cat.Id,
                PriceInFen = 990,
                DurationDays = 30,
                IsEnabled = true
            };
            db.VipProducts.AddRange(readyProduct, pendingProduct);
            await db.SaveChangesAsync();

            var fp = VirtualPaymentGoodsCatalog.Fingerprint(readyProduct, "https://example.com/icon.png");
            db.VirtualPaymentGoods.Add(new VirtualPaymentGoods
            {
                SourceProductId = readyProduct.Id,
                AppId = "wx1234567890abcdef",
                Environment = 1,
                OfferId = "1450000001",
                GoodsId = "goods-ready-1",
                Name = readyProduct.Name,
                Remark = readyProduct.Name,
                PictureUrl = "https://example.com/icon.png",
                Fingerprint = fp,
                Attempt = 1,
                PriceInFen = readyProduct.PriceInFen,
                State = VirtualGoodsState.Published,
                PublishedAt = DateTime.UtcNow.AddMinutes(-20)
            });
            await db.SaveChangesAsync();
        }

        await LoginAsAdmin();
        var indexHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/VipProducts?totalCategoryId={scopedCatId}"));
        Assert.Contains("data-vp-readiness", indexHtml);
        Assert.Contains("Ready 1 / 2", indexHtml);
        Assert.Contains("Syncing / 10-min buffer 1", indexHtml);
        Assert.Contains("Referral eligible 1", indexHtml);
    }
}
