using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aiursoft.DbTools;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Sqlite;
using Aiursoft.WeChatExam.Tests.TestServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class SelfServiceReferralTests : TestBase
{
    [TestMethod]
    public async Task SqliteMigrationAllowsLegacyInsertsEnforcesOwnerUniquenessAndZeroSplitQueryWarnings()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"stage3-migration-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<SqliteContext>()
                .UseSqlite($"Data Source={dbPath}")
                .ConfigureWarnings(w => w.Throw(RelationalEventId.MultipleCollectionIncludeWarning))
                .Options;

            await using var db = new SqliteContext(options);
            await db.Database.MigrateAsync();

            var user1 = new User { UserName = "stage3-u1", Email = "u1@example.com", DisplayName = "张音乐" };
            var user2 = new User { UserName = "stage3-u2", Email = "u2@example.com", DisplayName = "李乐理" };
            var cat = new TotalCategory { Title = "中国音乐史" };
            var inst = new Institution { Title = "综合模拟" };
            db.AddRange(user1, user2, cat, inst);
            await db.SaveChangesAsync();

            // 1. Rolling-deploy compatibility: older containers INSERT into DistributionChannels, Coupons, PaymentOrders without Stage 3 columns.
            var legacyChannel1 = Guid.NewGuid();
            var legacyChannel2 = Guid.NewGuid();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO DistributionChannels (Id, AgencyName, IsEnabled, CreatedAt) VALUES ({0}, {1}, 1, {2})",
                legacyChannel1, "老机构A", DateTime.UtcNow);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO DistributionChannels (Id, AgencyName, IsEnabled, CreatedAt) VALUES ({0}, {1}, 1, {2})",
                legacyChannel2, "老机构B", DateTime.UtcNow);

            var loadedLegacy = await db.DistributionChannels.AsNoTracking().SingleAsync(c => c.Id == legacyChannel1);
            Assert.IsFalse(loadedLegacy.IsSelfService);
            Assert.IsNull(loadedLegacy.OwnerUserId);
            Assert.IsNull(loadedLegacy.PayoutContact);

            var legacyCouponId = Guid.NewGuid();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO Coupons (Id, DistributionChannelId, Code, AmountInFen, IsSingleUse, IsEnabled, CreatedAt) VALUES ({0}, {1}, {2}, 1000, 0, 1, {3})",
                legacyCouponId, legacyChannel1, "LEGACY-S3", DateTime.UtcNow);
            Assert.IsFalse((await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == legacyCouponId)).UseProductReferralRules);

            var legacyOrderId = Guid.NewGuid();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO PaymentOrders (Id, OutTradeNo, UserId, Description, AmountInFen, DiscountInFen, Status, CreatedAt, ExpiredAt, Channel) VALUES ({0}, {1}, {2}, {3}, 14800, 5000, 1, {4}, {4}, 0)",
                legacyOrderId, $"ORD-{Guid.NewGuid():N}", user1.Id, "旧订单", DateTime.UtcNow);
            Assert.AreEqual(0, (await db.PaymentOrders.AsNoTracking().SingleAsync(o => o.Id == legacyOrderId)).ReferralRewardInFen);

            // 2. Negative ReferralRewardInFen must be rejected by CK_PaymentOrders_ReferralRewardInFen.
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
                "INSERT INTO PaymentOrders (Id, OutTradeNo, UserId, Description, AmountInFen, DiscountInFen, ReferralRewardInFen, Status, CreatedAt, ExpiredAt, Channel) VALUES ({0}, {1}, {2}, {3}, 14800, 5000, -1, 1, {4}, {4}, 0)",
                Guid.NewGuid(), $"ORD-NEG-{Guid.NewGuid():N}", user1.Id, "负返佣订单", DateTime.UtcNow));

            // 3. Unique non-null OwnerUserId rejects duplicate self-service channels for the same user, while NULL OwnerUserId allowed multiple times above.
            db.DistributionChannels.Add(new DistributionChannel
            {
                AgencyName = "自助推广 · 张音乐",
                IsSelfService = true,
                OwnerUserId = user1.Id
            });
            await db.SaveChangesAsync();

            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
                "INSERT INTO DistributionChannels (Id, AgencyName, IsEnabled, CreatedAt, IsSelfService, OwnerUserId) VALUES ({0}, {1}, 1, {2}, 1, {3})",
                Guid.NewGuid(), "重复自助渠道", DateTime.UtcNow, user1.Id));

            // 4. Multi-collection queries in SelfServiceReferralService & DistributionChannelService execute with zero MultipleCollectionIncludeWarning.
            var vipService = new VipProductService(db);
            await vipService.CreateAsync(
                "三科一卡通",
                VipProductType.Bundle,
                null,
                19800,
                365,
                bundleCategoryIds: [cat.Id],
                bundleInstitutionIds: [inst.Id],
                referralDiscountInFen: 5000,
                referralRewardInFen: 5000);

            var globalSettings = new StubGlobalSettingsService();
            var referralService = new SelfServiceReferralService(db, globalSettings);
            var channelService = new DistributionChannelService(db);

            var overview = await referralService.EnrollAsync(user2.Id);
            Assert.IsTrue(overview.Enrolled);
            Assert.AreEqual(1, overview.EligibleProducts.Count);
            Assert.AreEqual(30, overview.Last30DaysStats.Count);
            Assert.IsTrue(overview.Last30DaysStats.All(d => d.PaidOrderCount == 0 && d.RewardInFen == 0));
            var report = await referralService.BuildMonthlySettlementAsync(2026, 12);
            Assert.IsGreaterThanOrEqualTo(2, report.Promoters.Count);
            Assert.IsGreaterThanOrEqualTo(4, (await channelService.GetAllAsync()).Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [TestMethod]
    public async Task MiniProgramSelfServiceEnrollSelfUseGuardMutualSwapAndSingleTierDirectFlow()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"stage3-mp-flow-{Guid.NewGuid():N}.db");
        var httpA = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var httpB = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var httpC = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var login = new StubWeChatService();
        var checkoutHandler = new MultiUserCheckoutSessionHandler();
        var qrStub = new StubQrCodeService();
        IHost? server = null;

        var bundleId = Guid.NewGuid();
        var annualId = Guid.NewGuid();
        var halfYearId = Guid.NewGuid();
        var monthId = Guid.NewGuid();
        var schoolId = Guid.NewGuid();

        try
        {
            TestStartupWithMockWeChat.SqliteConnectionString = $"Data Source={dbPath}";
            TestStartupWithMockWeChat.VirtualPaymentHttpClientFactory = new StaticHttpClientFactory(checkoutHandler);
            TestStartupWithMockWeChat.MockWeChatService = login;
            TestStartupWithMockWeChat.MockWeChatPayService = new StubWeChatPayService();
            TestStartupWithMockWeChat.MockDistributionChannelService = null; // Exercise real DistributionChannelService!
            TestStartupWithMockWeChat.MockQrCodeService = qrStub;

            using var reservation = new TestPortReservation();
            var baseUri = new Uri($"http://localhost:{reservation.Port}");
            httpA.BaseAddress = baseUri;
            httpB.BaseAddress = baseUri;
            httpC.BaseAddress = baseUri;

            server = await AppAsync<TestStartupWithMockWeChat>([
                "--AppSettings:WeChatEnabled=true",
                "--AppSettings:WeChat:AppId=test-app",
                "--AppSettings:WeChat:AppSecret=synthetic-app-secret-with-at-least-32-characters",
                "--AppSettings:WeChat:VirtualPayment:Enabled=true",
                "--AppSettings:WeChat:VirtualPayment:Environment=1",
                "--AppSettings:WeChat:VirtualPayment:OfferId=offer",
                "--AppSettings:WeChat:VirtualPayment:SandboxAppKey=sandbox-key",
                $"--AppSettings:WeChat:VirtualPayment:Products:{bundleId}:ProductId=vp-bundle",
                $"--AppSettings:WeChat:VirtualPayment:Products:{bundleId}:PriceInFen=19800",
                $"--AppSettings:WeChat:VirtualPayment:Products:{annualId}:ProductId=vp-annual",
                $"--AppSettings:WeChat:VirtualPayment:Products:{annualId}:PriceInFen=6990",
                $"--AppSettings:WeChat:VirtualPayment:Products:{halfYearId}:ProductId=vp-half",
                $"--AppSettings:WeChat:VirtualPayment:Products:{halfYearId}:PriceInFen=3990"
            ], port: reservation.Port);
            reservation.ConfigureServer(server);
            await server.UpdateDbAsync<WeChatExamDbContext>();
            await server.SeedAsync();

            using (var scope = server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var cn = new TotalCategory { Title = "中国音乐史" };
                var west = new TotalCategory { Title = "西方音乐史" };
                var mock = new Institution { Title = "综合模拟" };
                var suzhou = new Institution { Title = "苏州大学" };
                db.AddRange(cn, west, mock, suzhou);

                var bundle = new VipProduct
                {
                    Id = bundleId,
                    Name = "三科一卡通",
                    Type = VipProductType.Bundle,
                    PriceInFen = 19800,
                    DurationDays = 365,
                    IsEnabled = true,
                    ReferralDiscountInFen = 5000,
                    ReferralRewardInFen = 5000
                };
                bundle.BundleCategories.Add(new VipProductCategory { VipProductId = bundleId, TotalCategory = cn });
                bundle.BundleCategories.Add(new VipProductCategory { VipProductId = bundleId, TotalCategory = west });
                bundle.BundleInstitutions.Add(new VipProductInstitution { VipProductId = bundleId, Institution = mock });

                var annual = new VipProduct
                {
                    Id = annualId,
                    Name = "中国音乐史年卡",
                    Type = VipProductType.Category,
                    TotalCategory = cn,
                    PriceInFen = 6990,
                    DurationDays = 365,
                    IsEnabled = true,
                    ReferralDiscountInFen = 1500,
                    ReferralRewardInFen = 1500
                };
                var halfYear = new VipProduct
                {
                    Id = halfYearId,
                    Name = "中国音乐史半年卡",
                    Type = VipProductType.Category,
                    TotalCategory = cn,
                    PriceInFen = 3990,
                    DurationDays = 180,
                    IsEnabled = true,
                    ReferralDiscountInFen = 1000,
                    ReferralRewardInFen = 1000
                };
                var month = new VipProduct
                {
                    Id = monthId,
                    Name = "中国音乐史月卡",
                    Type = VipProductType.Category,
                    TotalCategory = cn,
                    PriceInFen = 990,
                    DurationDays = 30,
                    IsEnabled = true,
                    ReferralDiscountInFen = 0,
                    ReferralRewardInFen = 0
                };
                var school = new VipProduct
                {
                    Id = schoolId,
                    Name = "苏州大学真题",
                    Type = VipProductType.Institution,
                    Institution = suzhou,
                    PriceInFen = 3990,
                    DurationDays = 365,
                    IsEnabled = true,
                    ReferralDiscountInFen = 0,
                    ReferralRewardInFen = 0
                };
                db.AddRange(bundle, annual, halfYear, month, school);
                await db.SaveChangesAsync();
            }

            await server.StartAsync();

            // Sign in 3 distinct Mini Program users: A, B, C
            await SignInMiniProgramUserAsync(httpA, login, "openid-user-a");
            await SignInMiniProgramUserAsync(httpB, login, "openid-user-b");
            await SignInMiniProgramUserAsync(httpC, login, "openid-user-c");

            // 1. Before enroll: GET /api/referral/me exposes eligibleProducts (3 items, excludes ¥9.9 month & ¥39.9 school)
            using (var meBefore = await httpA.GetAsync("/api/referral/me"))
            {
                Assert.AreEqual(HttpStatusCode.OK, meBefore.StatusCode);
                var data = (await meBefore.Content.ReadFromJsonAsync<ReferralOverviewResponse>())!;
                Assert.IsFalse(data.Enrolled);
                Assert.AreEqual(7, data.CoolingOffDays);
                Assert.AreEqual(3, data.EligibleProducts.Count);
                Assert.IsTrue(data.EligibleProducts.Any(p => p.Id == bundleId && p.ReferralDiscountInFen == 5000 && p.ReferralRewardInFen == 5000));
                Assert.IsFalse(data.EligibleProducts.Any(p => p.Id == monthId || p.Id == schoolId));
            }

            // Before enroll: payout-contact and qrcode return 400
            Assert.AreEqual(HttpStatusCode.BadRequest,
                (await httpA.PostAsJsonAsync("/api/referral/payout-contact", new UpdatePayoutContactRequest { PayoutContact = "wx_a" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest,
                (await httpA.GetAsync("/api/referral/qrcode")).StatusCode);

            // 2. Enroll A twice -> idempotent, YFXT + 6 unambiguous chars
            string codeA;
            using (var enrollA1 = await httpA.PostAsync("/api/referral/enroll", null))
            {
                Assert.AreEqual(HttpStatusCode.OK, enrollA1.StatusCode);
                var data = (await enrollA1.Content.ReadFromJsonAsync<ReferralOverviewResponse>())!;
                Assert.IsTrue(data.Enrolled);
                Assert.IsTrue(data.IsEnabled);
                Assert.IsNotNull(data.Code);
                Assert.StartsWith("YFXT", data.Code);
                Assert.AreEqual(10, data.Code.Length);
                Assert.DoesNotContain("0", data.Code);
                Assert.DoesNotContain("O", data.Code);
                Assert.DoesNotContain("1", data.Code);
                Assert.DoesNotContain("I", data.Code);
                Assert.DoesNotContain("L", data.Code);
                codeA = data.Code;
            }
            using (var enrollA2 = await httpA.PostAsync("/api/referral/enroll", null))
            {
                Assert.AreEqual(HttpStatusCode.OK, enrollA2.StatusCode);
                var data = (await enrollA2.Content.ReadFromJsonAsync<ReferralOverviewResponse>())!;
                Assert.AreEqual(codeA, data.Code);
            }

            // Update A's payout contact & fetch QR code PNG
            using (var contactRes = await httpA.PostAsJsonAsync("/api/referral/payout-contact", new UpdatePayoutContactRequest { PayoutContact = "  wx_music_a  " }))
            {
                Assert.AreEqual(HttpStatusCode.OK, contactRes.StatusCode);
                using var doc = JsonDocument.Parse(await contactRes.Content.ReadAsStringAsync());
                Assert.AreEqual("wx_music_a", doc.RootElement.GetProperty("payoutContact").GetString());
            }
            using (var qrRes = await httpA.GetAsync("/api/referral/qrcode"))
            {
                Assert.AreEqual(HttpStatusCode.OK, qrRes.StatusCode);
                Assert.AreEqual("image/png", qrRes.Content.Headers.ContentType?.MediaType);
                Assert.AreEqual($"c={codeA}", qrStub.LastScene);
                Assert.AreEqual("pages/index/index", qrStub.LastPage);
            }

            // 3. Self-referral MUST be blocked on preview, claim, and channel bind
            using (var selfPreview = await httpA.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = bundleId, couponCode = codeA }))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, selfPreview.StatusCode);
                Assert.Contains("不能使用自己的专属推广码", await selfPreview.Content.ReadAsStringAsync());
            }
            using (var selfClaim = await httpA.PostAsync($"/api/benefit/claim?code={codeA}", null))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, selfClaim.StatusCode);
                Assert.Contains("不能使用自己的专属推广码", await selfClaim.Content.ReadAsStringAsync());
            }
            using (var scope = server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var channelSvc = scope.ServiceProvider.GetRequiredService<IDistributionChannelService>();
                var userA = await db.Users.SingleAsync(u => u.MiniProgramOpenId == "openid-user-a");
                Assert.IsFalse(await channelSvc.BindUserByCouponCodeAsync(userA.Id, codeA));
            }
            Assert.AreEqual("陈*", SelfServiceReferralService.MaskDisplayName("陈"));
            Assert.AreEqual("陈*", SelfServiceReferralService.MaskDisplayName("陈明"));
            Assert.AreEqual("陈*乐", SelfServiceReferralService.MaskDisplayName("陈明乐"));
            Assert.AreEqual("微信学员", SelfServiceReferralService.MaskDisplayName(null));

            // 4. Enroll User B -> mutual 2-person swap is EXPLICITLY ALLOWED!
            string codeB;
            using (var enrollB = await httpB.PostAsync("/api/referral/enroll", null))
            {
                Assert.AreEqual(HttpStatusCode.OK, enrollB.StatusCode);
                codeB = (await enrollB.Content.ReadFromJsonAsync<ReferralOverviewResponse>())!.Code!;
                Assert.AreNotEqual(codeA, codeB);
            }

            // Verify B previews all 5 products with A's code
            foreach (var (pid, expectedDiscount, expectedPayable) in new[]
            {
                (bundleId, 5000, 14800),
                (annualId, 1500, 5490),
                (halfYearId, 1000, 2990)
            })
            {
                using var prev = await httpB.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = pid, couponCode = codeA });
                Assert.AreEqual(HttpStatusCode.OK, prev.StatusCode);
                using var doc = JsonDocument.Parse(await prev.Content.ReadAsStringAsync());
                Assert.AreEqual(expectedDiscount, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(expectedPayable, doc.RootElement.GetProperty("amountInFen").GetInt32());
            }
            // Excluded products (¥9.9 month card and ¥39.9 school real exam) rejected!
            Assert.AreEqual(HttpStatusCode.BadRequest,
                (await httpB.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = monthId, couponCode = codeA })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest,
                (await httpB.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = schoolId, couponCode = codeA })).StatusCode);

            // B claims A's code and creates VirtualPayment order on Bundle -> snaps ReferralRewardInFen = 5000
            Assert.AreEqual(HttpStatusCode.OK, (await httpB.PostAsync($"/api/benefit/claim?code={codeA}", null)).StatusCode);
            string orderBUsesAOutTradeNo;
            using (var coB = await httpB.PostAsJsonAsync("/api/virtual-payment/create-order", new
            {
                vipProductId = bundleId,
                loginCode = "openid-user-b"
            }))
            {
                Assert.AreEqual(HttpStatusCode.OK, coB.StatusCode, await coB.Content.ReadAsStringAsync());
                using var doc = JsonDocument.Parse(await coB.Content.ReadAsStringAsync());
                Assert.AreEqual(5000, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(14800, doc.RootElement.GetProperty("amountInFen").GetInt32());
                Assert.AreEqual(codeA, doc.RootElement.GetProperty("appliedCouponCode").GetString());
                orderBUsesAOutTradeNo = doc.RootElement.GetProperty("outTradeNo").GetString()!;
            }

            // Mutual swap: A claims B's code and creates VirtualPayment order on Bundle -> snaps ReferralRewardInFen = 5000
            Assert.AreEqual(HttpStatusCode.OK, (await httpA.PostAsync($"/api/benefit/claim?code={codeB}", null)).StatusCode);
            string orderAUsesBOutTradeNo;
            using (var coA = await httpA.PostAsJsonAsync("/api/virtual-payment/create-order", new
            {
                vipProductId = bundleId,
                loginCode = "openid-user-a"
            }))
            {
                Assert.AreEqual(HttpStatusCode.OK, coA.StatusCode, await coA.Content.ReadAsStringAsync());
                using var doc = JsonDocument.Parse(await coA.Content.ReadAsStringAsync());
                Assert.AreEqual(5000, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(14800, doc.RootElement.GetProperty("amountInFen").GetInt32());
                Assert.AreEqual(codeB, doc.RootElement.GetProperty("appliedCouponCode").GetString());
                orderAUsesBOutTradeNo = doc.RootElement.GetProperty("outTradeNo").GetString()!;
            }

            // 5. Single-tier direct only: C uses B's code -> rewards ONLY B, NEVER A!
            string orderCUsesBOutTradeNo;
            using (var coC = await httpC.PostAsJsonAsync("/api/virtual-payment/create-order", new
            {
                vipProductId = bundleId,
                couponCode = codeB,
                loginCode = "openid-user-c"
            }))
            {
                Assert.AreEqual(HttpStatusCode.OK, coC.StatusCode, await coC.Content.ReadAsStringAsync());
                using var doc = JsonDocument.Parse(await coC.Content.ReadAsStringAsync());
                Assert.AreEqual(5000, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(14800, doc.RootElement.GetProperty("amountInFen").GetInt32());
                orderCUsesBOutTradeNo = doc.RootElement.GetProperty("outTradeNo").GetString()!;
            }

            // Mark all 3 orders Paid in DB and verify snapshotted ReferralRewardInFen & single-tier overviews!
            using (var scope = server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var orders = await db.PaymentOrders
                    .Where(o => o.OutTradeNo == orderBUsesAOutTradeNo ||
                                o.OutTradeNo == orderAUsesBOutTradeNo ||
                                o.OutTradeNo == orderCUsesBOutTradeNo)
                    .ToListAsync();
                Assert.AreEqual(3, orders.Count);
                foreach (var o in orders)
                {
                    Assert.AreEqual(5000, o.ReferralRewardInFen);
                    o.Status = PaymentOrderStatus.Paid;
                    o.PaidAt = DateTime.UtcNow.AddDays(-1);
                }
                await db.SaveChangesAsync();
            }

            // User A sees ONLY B's direct order (1 order, ¥50 in cooling-off); NEVER C's order!
            using (var overviewARes = await httpA.GetAsync("/api/referral/me"))
            {
                var data = (await overviewARes.Content.ReadFromJsonAsync<ReferralOverviewResponse>())!;
                Assert.AreEqual(1, data.Summary.PaidOrderCount);
                Assert.AreEqual(5000, data.Summary.InCoolingOffRewardInFen);
                Assert.AreEqual(1, data.RecentOrders.Count);
                Assert.AreEqual("cooling_off", data.RecentOrders[0].SettlementStatus);
            }

            // User B sees BOTH A's mutual-swap order AND C's direct order (2 orders, ¥100 in cooling-off)!
            using (var overviewBRes = await httpB.GetAsync("/api/referral/me"))
            {
                var data = (await overviewBRes.Content.ReadFromJsonAsync<ReferralOverviewResponse>())!;
                Assert.AreEqual(2, data.Summary.PaidOrderCount);
                Assert.AreEqual(10000, data.Summary.InCoolingOffRewardInFen);
                Assert.AreEqual(2, data.RecentOrders.Count);
            }
        }
        finally
        {
            if (server != null) { await server.StopAsync(); server.Dispose(); }
            httpA.Dispose();
            httpB.Dispose();
            httpC.Dispose();
            checkoutHandler.Dispose();
            TestStartupWithMockWeChat.SqliteConnectionString = null;
            TestStartupWithMockWeChat.VirtualPaymentHttpClientFactory = null;
            TestStartupWithMockWeChat.MockWeChatService = null;
            TestStartupWithMockWeChat.MockWeChatPayService = null;
            TestStartupWithMockWeChat.MockDistributionChannelService = null;
            TestStartupWithMockWeChat.MockQrCodeService = null;
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [TestMethod]
    public async Task MonthlySettlementCoolingOffDeferralRefundExclusionTaxNoticeAndAdminUiCsv()
    {
        await LoginAsAdmin();

        var createdUserIds = new List<string>();
        Guid chenChannelId = Guid.Empty;
        Guid linChannelId = Guid.Empty;
        Guid chenCouponId;
        Guid bundleId = Guid.Empty;
        Guid annualId = Guid.Empty;
        Guid catId = Guid.Empty;
        Guid instId = Guid.Empty;
        var createdOrderIds = new List<Guid>();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var vipService = scope.ServiceProvider.GetRequiredService<IVipProductService>();
                var referralService = scope.ServiceProvider.GetRequiredService<SelfServiceReferralService>();
                var settings = scope.ServiceProvider.GetRequiredService<IGlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.ReferralSettlementCoolingOffDays, "7");

                var cat = new TotalCategory { Title = "中音史结算测" };
                var inst = new Institution { Title = "综合卷结算测" };
                var chen = new User { UserName = $"chen-{Guid.NewGuid():N}", Email = $"chen-{Guid.NewGuid():N}@example.com", DisplayName = "陈同学推广员" };
                var lin = new User { UserName = $"lin-{Guid.NewGuid():N}", Email = $"lin-{Guid.NewGuid():N}@example.com", DisplayName = "林同学新推广员" };
                var buyer = new User { UserName = $"buyer-{Guid.NewGuid():N}", Email = $"buyer-{Guid.NewGuid():N}@example.com", DisplayName = "购买学员小王" };
                db.AddRange(cat, inst, chen, lin, buyer);
                await db.SaveChangesAsync();

                catId = cat.Id;
                instId = inst.Id;
                createdUserIds.AddRange([chen.Id, lin.Id, buyer.Id]);

                var bundle = await vipService.CreateAsync(
                    "三科一卡通结算测",
                    VipProductType.Bundle,
                    null,
                    19800,
                    365,
                    bundleCategoryIds: [cat.Id],
                    bundleInstitutionIds: [inst.Id],
                    referralDiscountInFen: 5000,
                    referralRewardInFen: 5000);
                var annual = await vipService.CreateAsync(
                    "单科年卡结算测",
                    VipProductType.Category,
                    cat.Id,
                    6990,
                    365,
                    referralDiscountInFen: 1500,
                    referralRewardInFen: 1500);
                bundleId = bundle.Id;
                annualId = annual.Id;

                var chenEnroll = await referralService.EnrollAsync(chen.Id);
                await referralService.UpdatePayoutContactAsync(chen.Id, "wx_chen_music");
                var linEnroll = await referralService.EnrollAsync(lin.Id);
                // Intentionally leave Lin's PayoutContact blank to verify Missing WeChat ID UI badge!

                var chenChannel = await db.DistributionChannels.Include(c => c.Coupons).SingleAsync(c => c.OwnerUserId == chen.Id);
                var linChannel = await db.DistributionChannels.Include(c => c.Coupons).SingleAsync(c => c.OwnerUserId == lin.Id);
                chenChannelId = chenChannel.Id;
                linChannelId = linChannel.Id;
                chenCouponId = chenChannel.Coupons.Single().Id;
                var linCouponId = linChannel.Coupons.Single().Id;

                // Helper to seed orders at exact Beijing timestamps (UTC+8)
                DateTime BeijingToUtc(int y, int m, int d, int h = 12) =>
                    TimeZoneInfo.ConvertTimeToUtc(new DateTime(y, m, d, h, 0, 0, DateTimeKind.Unspecified), SelfServiceReferralService.ShanghaiTimeZone);

                // Chen:
                // 1) Late Nov order (2026-11-28 + 7d = 2026-12-05 -> matures in Dec 2026 -> Settleable in Dec!)
                // 2) 16 early-Dec orders (2026-12-01 .. 2026-12-14 -> already matured by Dec 22 -> 17 settleable = ¥850 > ¥800 Tax Notice!)
                // 3) Mid-late Dec order (2026-12-18 + 7d = 2026-12-25 -> CoolingOffCurrentMonth on Dec 22, Settleable on Dec 31!)
                // 4) Late Dec order (2026-12-28 + 7d = 2027-01-04 -> DeferredToNextMonth in Dec, Settleable in Jan 2027!)
                // 5) Refunded Dec order (2026-12-10 -> RefundedExcluded, reward 0!)
                var orderTimestamps = new List<DateTime> { BeijingToUtc(2026, 11, 28) };
                for (var i = 0; i < 16; i++)
                {
                    orderTimestamps.Add(BeijingToUtc(2026, 12, 1 + (i % 14), 9 + (i / 14) * 4));
                }
                orderTimestamps.Add(BeijingToUtc(2026, 12, 18));

                foreach (var ts in orderTimestamps)
                {
                    var o = new PaymentOrder
                    {
                        OutTradeNo = $"ST3-CHEN-{Guid.NewGuid():N}"[..28],
                        UserId = buyer.Id,
                        VipProductId = bundle.Id,
                        CouponId = chenCouponId,
                        Description = bundle.Name,
                        AmountInFen = 14800,
                        DiscountInFen = 5000,
                        ReferralRewardInFen = 5000,
                        Status = PaymentOrderStatus.Paid,
                        CreatedAt = ts,
                        PaidAt = ts
                    };
                    db.PaymentOrders.Add(o);
                    createdOrderIds.Add(o.Id);
                }

                var deferredOrder = new PaymentOrder
                {
                    OutTradeNo = $"ST3-DEF-{Guid.NewGuid():N}"[..28],
                    UserId = buyer.Id,
                    VipProductId = bundle.Id,
                    CouponId = chenCouponId,
                    Description = bundle.Name,
                    AmountInFen = 14800,
                    DiscountInFen = 5000,
                    ReferralRewardInFen = 5000,
                    Status = PaymentOrderStatus.Paid,
                    CreatedAt = BeijingToUtc(2026, 12, 28),
                    PaidAt = BeijingToUtc(2026, 12, 28)
                };
                var refundedOrder = new PaymentOrder
                {
                    OutTradeNo = $"ST3-REF-{Guid.NewGuid():N}"[..28],
                    UserId = buyer.Id,
                    VipProductId = bundle.Id,
                    CouponId = chenCouponId,
                    Description = bundle.Name,
                    AmountInFen = 14800,
                    DiscountInFen = 5000,
                    ReferralRewardInFen = 5000,
                    Status = PaymentOrderStatus.Refunded,
                    CreatedAt = BeijingToUtc(2026, 12, 10),
                    PaidAt = BeijingToUtc(2026, 12, 10)
                };
                // Lin: 1 matured Dec order (¥15 -> settles with zero minimum threshold)
                var linOrder = new PaymentOrder
                {
                    OutTradeNo = $"ST3-LIN-{Guid.NewGuid():N}"[..28],
                    UserId = buyer.Id,
                    VipProductId = annual.Id,
                    CouponId = linCouponId,
                    Description = annual.Name,
                    AmountInFen = 5490,
                    DiscountInFen = 1500,
                    ReferralRewardInFen = 1500,
                    Status = PaymentOrderStatus.Paid,
                    CreatedAt = BeijingToUtc(2026, 12, 12),
                    PaidAt = BeijingToUtc(2026, 12, 12)
                };
                db.PaymentOrders.AddRange(deferredOrder, refundedOrder, linOrder);
                createdOrderIds.AddRange([deferredOrder.Id, refundedOrder.Id, linOrder.Id]);
                await db.SaveChangesAsync();

                // Verify December 2026 settlement report (as of 2026-12-31 23:00 Beijing)
                var decReport = await referralService.BuildMonthlySettlementAsync(
                    2026, 12, nowUtc: BeijingToUtc(2026, 12, 31, 23));
                var chenRow = decReport.Promoters.Single(p => p.ChannelId == chenChannelId);
                var linRow = decReport.Promoters.Single(p => p.ChannelId == linChannelId);

                Assert.AreEqual(18, chenRow.SettleableOrderCount);
                Assert.AreEqual(90000, chenRow.SettleableRewardInFen); // ¥900 > ¥800!
                Assert.IsTrue(chenRow.RequiresTaxNotice);
                Assert.AreEqual(1, chenRow.DeferredToNextMonthCount);
                Assert.AreEqual(5000, chenRow.DeferredToNextMonthRewardInFen);
                Assert.AreEqual(1, chenRow.RefundedOrderCount);

                Assert.AreEqual(1, linRow.SettleableOrderCount);
                Assert.AreEqual(1500, linRow.SettleableRewardInFen);
                Assert.IsFalse(linRow.RequiresTaxNotice);
                Assert.IsNull(linRow.PayoutContact);

                // Verify January 2027 report captures the deferred Dec-28 order cleanly with ZERO double-counting!
                var janReport = await referralService.BuildMonthlySettlementAsync(
                    2027, 1, nowUtc: BeijingToUtc(2027, 1, 15));
                var chenJan = janReport.Promoters.Single(p => p.ChannelId == chenChannelId);
                Assert.AreEqual(1, chenJan.SettleableOrderCount);
                Assert.AreEqual(5000, chenJan.SettleableRewardInFen);
                Assert.IsFalse(chenJan.RequiresTaxNotice);

                // Verify GlobalSettings dynamic cooling-off days (switch to 15 days -> Dec 18 + 15d = Jan 2 defers to Jan 2027!)
                await settings.UpdateSettingAsync(SettingsMap.ReferralSettlementCoolingOffDays, "15");
                var dec15Report = await referralService.BuildMonthlySettlementAsync(
                    2026, 12, nowUtc: BeijingToUtc(2026, 12, 31, 23));
                var chen15 = dec15Report.Promoters.Single(p => p.ChannelId == chenChannelId);
                Assert.AreEqual(15, dec15Report.CoolingOffDays);
                // Nov 28 + 15d = Dec 13; 16 orders on Dec 1..14 + 15d <= Dec 29 -> 17 settleable; Dec 18 + Dec 28 (2 orders) deferred!
                Assert.AreEqual(17, chen15.SettleableOrderCount);
                Assert.AreEqual(2, chen15.DeferredToNextMonthCount);

                // Restore 7 days for MVC assertions
                await settings.UpdateSettingAsync(SettingsMap.ReferralSettlementCoolingOffDays, "7");
                Assert.IsNotNull(chenEnroll.Code);
                Assert.IsNotNull(linEnroll.Code);
            }

            // Admin MVC: Agency tab hides self-service promoters; Self-Service tab shows them!
            var agencyHtml = WebUtility.HtmlDecode(await Http.GetStringAsync("/DistributionChannels/Index"));
            Assert.DoesNotContain("wx_chen_music", agencyHtml);

            var selfServiceHtml = WebUtility.HtmlDecode(await Http.GetStringAsync("/DistributionChannels/Index?tab=selfservice"));
            Assert.Contains("陈同学推广员", selfServiceHtml);
            Assert.Contains("wx_chen_music", selfServiceHtml);
            Assert.Contains("林同学新推广员", selfServiceHtml);
            Assert.Contains("Not Provided", selfServiceHtml);

            // Admin Details for self-service channel hides EditCouponAmount and guards GET EditCouponAmount
            var detailsHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/DistributionChannels/Details/{chenChannelId}"));
            Assert.Contains("wx_chen_music", detailsHtml);
            Assert.Contains("By Product Referral Rules", detailsHtml);
            Assert.DoesNotContain("EditCouponAmount", detailsHtml);

            using (var guardRes = await Http.GetAsync($"/DistributionChannels/EditCouponAmount/{chenCouponId}?channelId={chenChannelId}"))
            {
                AssertRedirect(guardRes, $"/DistributionChannels/Details/{chenChannelId}");
            }

            // Admin CouponPromo for self-service code shows Standard Price & compliant copy (NO "原价"!)
            var promoHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/DistributionChannels/CouponPromo/{chenCouponId}?channelId={chenChannelId}"));
            Assert.Contains("Standard Price", promoHtml);
            Assert.Contains("三科一卡通结算测", promoHtml);
            Assert.Contains("好友学习推荐立减礼遇", promoHtml);
            Assert.DoesNotContain("Original Price", promoHtml);

            // Admin Monthly Settlement Dashboard (today's date is 2026-12-22 -> 17 matured = ¥850 > ¥800 Tax Notice!)
            var settleHtml = WebUtility.HtmlDecode(await Http.GetStringAsync("/DistributionChannels/ReferralSettlement?month=2026-12"));
            Assert.Contains("陈同学推广员", settleHtml);
            Assert.Contains("wx_chen_music", settleHtml);
            Assert.Contains("Tax Compliance Reminder", settleHtml);
            Assert.Contains("林同学新推广员", settleHtml);
            Assert.Contains("Missing WeChat ID", settleHtml);
            Assert.Contains("Standard Price", settleHtml);

            // Export Summary CSV
            using (var sumCsvRes = await Http.GetAsync("/DistributionChannels/ExportReferralSettlementSummary?month=2026-12"))
            {
                Assert.AreEqual(HttpStatusCode.OK, sumCsvRes.StatusCode);
                var bytes = await sumCsvRes.Content.ReadAsByteArrayAsync();
                Assert.AreEqual(0xEF, bytes[0]);
                Assert.AreEqual(0xBB, bytes[1]);
                Assert.AreEqual(0xBF, bytes[2]);
                var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                Assert.Contains("单月超800元个税提醒", text);
                Assert.Contains("是（单月超800元，请按劳务报酬代扣个税）", text);
                Assert.Contains("wx_chen_music", text);
                Assert.Contains("陈同学推广员", text);
                Assert.Contains("林同学新推广员", text);
            }

            // Export Orders CSV
            using (var ordCsvRes = await Http.GetAsync("/DistributionChannels/ExportReferralSettlementOrders?month=2026-12"))
            {
                Assert.AreEqual(HttpStatusCode.OK, ordCsvRes.StatusCode);
                var bytes = await ordCsvRes.Content.ReadAsByteArrayAsync();
                var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                Assert.Contains("标准价(元)", text);
                Assert.DoesNotContain("原价(元)", text);
                Assert.Contains("冷静期中（顺延下月）", text);
                Assert.Contains("已退款（不计返佣）", text);
            }
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var orders = await db.PaymentOrders.Where(o => createdOrderIds.Contains(o.Id)).ToListAsync();
            db.PaymentOrders.RemoveRange(orders);
            var chIds = new[] { chenChannelId, linChannelId }.Where(id => id != Guid.Empty).ToArray();
            var coupons = await db.Coupons.Where(c => chIds.Contains(c.DistributionChannelId)).ToListAsync();
            db.Coupons.RemoveRange(coupons);
            var channels = await db.DistributionChannels.Where(c => chIds.Contains(c.Id)).ToListAsync();
            db.DistributionChannels.RemoveRange(channels);
            var prodIds = new[] { bundleId, annualId }.Where(id => id != Guid.Empty).ToArray();
            var prods = await db.VipProducts.Where(p => prodIds.Contains(p.Id)).ToListAsync();
            db.VipProducts.RemoveRange(prods);
            var cat = await db.TotalCategories.FindAsync(catId);
            if (cat != null) db.TotalCategories.Remove(cat);
            var inst = await db.Institutions.FindAsync(instId);
            if (inst != null) db.Institutions.Remove(inst);
            var users = await db.Users.Where(u => createdUserIds.Contains(u.Id)).ToListAsync();
            db.Users.RemoveRange(users);
            await db.SaveChangesAsync();
        }
    }

    private static async Task SignInMiniProgramUserAsync(HttpClient client, StubWeChatService login, string openId)
    {
        login.Sessions[openId] = new WeChatSessionResult
        {
            IsSuccess = true,
            OpenId = openId,
            SessionKey = $"session-{openId}"
        };
        using var res = await client.PostAsJsonAsync("/api/Auth/login", new Code2SessionDto { Code = openId });
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
        var token = (await res.Content.ReadFromJsonAsync<TokenDto>())!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private sealed class MultiUserCheckoutSessionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri?.Query ?? string.Empty;
            var openId = "openid-user-a";
            if (query.Contains("openid-user-b", StringComparison.Ordinal)) openId = "openid-user-b";
            else if (query.Contains("openid-user-c", StringComparison.Ordinal)) openId = "openid-user-c";

            var payload = JsonSerializer.Serialize(new { openid = openId, session_key = $"fresh-session-{openId}" });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StaticHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubGlobalSettingsService : IGlobalSettingsService
    {
        public Task<string> GetSettingValueAsync(string key) => Task.FromResult(key switch
        {
            SettingsMap.ReferralSettlementCoolingOffDays => "7",
            SettingsMap.PublicOperatorName => "乐府学堂",
            _ => string.Empty
        });

        public Task<bool> GetBoolSettingAsync(string key) => Task.FromResult(false);
        public Task<int> GetIntSettingAsync(string key) => Task.FromResult(7);
        public Task<bool> IsAiSearchEnabledAsync() => Task.FromResult(false);
        public Task<string> GetEmbeddingEndpointAsync() => Task.FromResult(string.Empty);
        public Task<string> GetEmbeddingTokenAsync() => Task.FromResult(string.Empty);
        public bool IsOverriddenByConfig(string key) => false;
        public Task UpdateSettingAsync(string key, string value) => Task.CompletedTask;
        public Task SeedSettingsAsync() => Task.CompletedTask;
    }

    private sealed class StubQrCodeService : IMiniProgramQrCodeService
    {
        public string? LastScene { get; private set; }
        public string? LastPage { get; private set; }

        public Task<MiniProgramQrCodeResult> GenerateUnlimitedQrCodeAsync(
            string scene,
            string page = "pages/index/index",
            string envVersion = "release",
            int width = 430,
            CancellationToken cancellationToken = default)
        {
            LastScene = scene;
            LastPage = page;
            // Minimal valid PNG header signature bytes
            byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            return Task.FromResult(new MiniProgramQrCodeResult(png, "image/png"));
        }
    }
}
