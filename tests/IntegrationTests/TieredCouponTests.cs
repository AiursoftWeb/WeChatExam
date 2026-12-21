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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class TieredCouponTests : TestBase
{
    [TestMethod]
    public async Task SplitQueryEliminatesMultipleCollectionIncludeWarningOnSqlite()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"split-query-check-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<SqliteContext>()
                .UseSqlite($"Data Source={dbPath}")
                .ConfigureWarnings(w => w.Throw(RelationalEventId.MultipleCollectionIncludeWarning))
                .Options;

            await using var db = new SqliteContext(options);
            await db.Database.MigrateAsync();

            var cn = new TotalCategory { Title = "中国音乐史" };
            var west = new TotalCategory { Title = "西方音乐史" };
            var mock = new Institution { Title = "综合模拟" };
            var user = new User { UserName = "split-tester", Email = "split@example.com", DisplayName = "Split Tester" };
            var channel = new DistributionChannel { AgencyName = "小红书测试渠道" };
            db.AddRange(cn, west, mock, user, channel);
            await db.SaveChangesAsync();

            var vipService = new VipProductService(db);
            var bundle = await vipService.CreateAsync(
                "三科一卡通",
                VipProductType.Bundle,
                null,
                19800,
                365,
                bundleCategoryIds: [cn.Id, west.Id],
                bundleInstitutionIds: [mock.Id],
                referralDiscountInFen: 5000,
                referralRewardInFen: 5000);

            db.VipMemberships.Add(new VipMembership
            {
                UserId = user.Id,
                VipProductId = bundle.Id,
                StartTime = DateTime.UtcNow.AddDays(-1),
                EndTime = DateTime.UtcNow.AddDays(364)
            });
            await db.SaveChangesAsync();

            var couponService = new CouponService(db);
            var coupon = await couponService.CreateAsync(
                channel.Id,
                "XHS-SPLIT",
                0,
                false,
                [bundle.Id],
                new Dictionary<Guid, int?> { [bundle.Id] = 8000 });

            var membershipService = new VipMembershipService(db);
            var channelService = new DistributionChannelService(db);

            // Every multi-collection query must execute with zero MultipleCollectionIncludeWarning!
            Assert.AreEqual(1, (await vipService.GetAllAsync()).Count);
            Assert.IsNotNull(await vipService.GetByIdAsync(bundle.Id));
            Assert.AreEqual(1, (await vipService.GetEnabledAsync()).Count);
            await vipService.UpdateAsync(bundle.Id, "三科一卡通", VipProductType.Bundle, null, 19800, 365, true,
                bundleCategoryIds: [cn.Id, west.Id], bundleInstitutionIds: [mock.Id],
                referralDiscountInFen: 5000, referralRewardInFen: 5000);
            Assert.AreEqual(1, (await membershipService.GetVipStatusListAsync(user.Id)).Count);
            Assert.IsNotNull(await channelService.GetByIdAsync(channel.Id));
            Assert.IsNotNull(await couponService.GetByIdAsync(coupon.Id));
            Assert.AreEqual(1, (await couponService.GetByChannelAsync(channel.Id)).Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [TestMethod]
    public async Task SqliteMigrationAllowsNullLegacyDiscountAndRejectsNegativeOverride()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"coupon-migration-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<SqliteContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            await using var db = new SqliteContext(options);
            await db.Database.MigrateAsync();

            var cat = new TotalCategory { Title = "迁移测试课程" };
            var product = new VipProduct { Name = "年卡", Type = VipProductType.Category, TotalCategory = cat, PriceInFen = 6990, DurationDays = 365 };
            var channel = new DistributionChannel { AgencyName = "迁移测试渠道" };
            var coupon = new Coupon { Code = "LEGACY-ROLL", DistributionChannel = channel, AmountInFen = 1500 };
            db.AddRange(cat, product, channel, coupon);
            await db.SaveChangesAsync();

            // Simulate an older app container inserting into CouponVipProducts without DiscountInFen.
            var legacyLinkId = Guid.NewGuid();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO CouponVipProducts (Id, CouponId, VipProductId) VALUES ({0}, {1}, {2})",
                legacyLinkId, coupon.Id, product.Id);

            var loaded = await db.Coupons.Include(c => c.TargetVipProducts).SingleAsync(c => c.Id == coupon.Id);
            Assert.AreEqual(1, loaded.TargetVipProducts.Count);
            Assert.IsNull(loaded.TargetVipProducts.Single().DiscountInFen);
            Assert.AreEqual(1500, loaded.ResolveDiscountInFen(product.PriceInFen, product.Id));

            // Negative DiscountInFen must be rejected by CK_CouponVipProducts_DiscountInFen.
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
                "INSERT INTO CouponVipProducts (Id, CouponId, VipProductId, DiscountInFen) VALUES ({0}, {1}, {2}, -1)",
                Guid.NewGuid(), coupon.Id, product.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [TestMethod]
    public async Task AdminCanCreateEditDisplayAndPromoTieredXiaohongshuCoupon()
    {
        await LoginAsAdmin();

        Guid channelId = Guid.Empty;
        Guid bundleId = Guid.Empty;
        Guid annualId = Guid.Empty;
        Guid halfYearId = Guid.Empty;
        Guid monthId = Guid.Empty;
        Guid schoolId = Guid.Empty;
        var createdCatIds = new List<Guid>();
        var createdInstIds = new List<Guid>();
        var couponCode = $"XHS{Guid.NewGuid():N}"[..12].ToUpperInvariant();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var vipService = scope.ServiceProvider.GetRequiredService<IVipProductService>();
                var cn = new TotalCategory { Title = "中音史分档测" };
                var west = new TotalCategory { Title = "西音史分档测" };
                var mock = new Institution { Title = "综合卷分档测" };
                var suzhou = new Institution { Title = "苏大真题分档测" };
                var channel = new DistributionChannel { AgencyName = "小红书运营渠道测" };
                db.AddRange(cn, west, mock, suzhou, channel);
                await db.SaveChangesAsync();

                createdCatIds.AddRange([cn.Id, west.Id]);
                createdInstIds.AddRange([mock.Id, suzhou.Id]);
                channelId = channel.Id;

                bundleId = (await vipService.CreateAsync("三科一卡通测", VipProductType.Bundle, null, 19800, 365,
                    bundleCategoryIds: [cn.Id, west.Id], bundleInstitutionIds: [mock.Id])).Id;
                annualId = (await vipService.CreateAsync("中音史年卡测", VipProductType.Category, cn.Id, 6990, 365)).Id;
                halfYearId = (await vipService.CreateAsync("中音史半年卡测", VipProductType.Category, cn.Id, 3990, 180)).Id;
                monthId = (await vipService.CreateAsync("中音史月卡测", VipProductType.Category, cn.Id, 990, 30)).Id;
                schoolId = (await vipService.CreateAsync("苏大真题年卡测", VipProductType.Institution, null, 3990, 365, institutionId: suzhou.Id)).Id;
            }

            var createUrl = $"/DistributionChannels/CreateCoupon?channelId={channelId}";
            var createFormHtml = WebUtility.HtmlDecode(await Http.GetStringAsync(createUrl));
            Assert.Contains("coupon-editor.js", createFormHtml);
            Assert.Contains($"ProductDiscountsInFen[{bundleId}]", createFormHtml);

            // Create single Xiaohongshu code with tiered discounts (-80, -25, -15, -10) and month card excluded.
            using (var createRes = await PostFormWithMultiValues(createUrl, [
                new("ChannelId", channelId.ToString()),
                new("Code", couponCode),
                new("AmountInFen", "0"),
                new("IsSingleUse", "false"),
                new("TargetVipProductIds", bundleId.ToString()),
                new("TargetVipProductIds", annualId.ToString()),
                new("TargetVipProductIds", halfYearId.ToString()),
                new("TargetVipProductIds", schoolId.ToString()),
                new($"ProductDiscountsInFen[{bundleId}]", "8000"),
                new($"ProductDiscountsInFen[{annualId}]", "2500"),
                new($"ProductDiscountsInFen[{halfYearId}]", "1500"),
                new($"ProductDiscountsInFen[{schoolId}]", "1000")
            ], createUrl))
            {
                AssertRedirect(createRes, $"/DistributionChannels/Details/{channelId}");
            }

            Guid couponId;
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var coupon = await db.Coupons.Include(c => c.TargetVipProducts).SingleAsync(c => c.Code == couponCode);
                couponId = coupon.Id;
                Assert.AreEqual(0, coupon.AmountInFen);
                Assert.AreEqual(4, coupon.TargetVipProducts.Count);
                Assert.AreEqual(8000, coupon.ResolveDiscountInFen(19800, bundleId));
                Assert.AreEqual(2500, coupon.ResolveDiscountInFen(6990, annualId));
                Assert.AreEqual(1500, coupon.ResolveDiscountInFen(3990, halfYearId));
                Assert.AreEqual(1000, coupon.ResolveDiscountInFen(3990, schoolId));
                Assert.IsFalse(coupon.AppliesToProduct(monthId));
            }

            // Channel Details shows tiered range (¥10 ~ ¥80) and product count.
            var detailsHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/DistributionChannels/Details/{channelId}"));
            Assert.Contains("¥10 ~ ¥80", detailsHtml);
            Assert.Contains("Tiered", detailsHtml);
            Assert.Contains("4 product(s)", detailsHtml);

            // Promo page shows max discount copy ("最高立减 ¥80") + tiered breakdown table (118.00, 44.90, 24.90, 29.90).
            var promoHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/DistributionChannels/CouponPromo/{couponId}?channelId={channelId}"));
            Assert.Contains("最高立减 ¥80", promoHtml);
            Assert.Contains("118.00", promoHtml);
            Assert.Contains("44.90", promoHtml);
            Assert.Contains("24.90", promoHtml);
            Assert.Contains("29.90", promoHtml);

            // EditCouponAmount GET prefills existing tiered discounts.
            var editUrl = $"/DistributionChannels/EditCouponAmount/{couponId}?channelId={channelId}";
            var editHtml = WebUtility.HtmlDecode(await Http.GetStringAsync(editUrl));
            Assert.Contains("UpdateProductDiscounts", editHtml);
            Assert.Contains("value=\"8000\"", editHtml);
            Assert.Contains("value=\"2500\"", editHtml);

            // Reject invalid per-product discount exceeding product price without modifying DB.
            using (var invalidRes = await PostFormWithMultiValues(editUrl, [
                new("UpdateProductDiscounts", "true"),
                new("AmountInFen", "0"),
                new("TargetVipProductIds", bundleId.ToString()),
                new($"ProductDiscountsInFen[{bundleId}]", "25000")
            ], editUrl))
            {
                Assert.AreEqual(HttpStatusCode.OK, invalidRes.StatusCode);
                var html = WebUtility.HtmlDecode(await invalidRes.Content.ReadAsStringAsync());
                Assert.Contains("validation-summary-errors", html);
            }

            // Edit tiered coupon: lower bundle to -7000, set default 500, leave school override empty so it inherits default 500!
            using (var saveRes = await PostFormWithMultiValues(editUrl, [
                new("UpdateProductDiscounts", "true"),
                new("AmountInFen", "500"),
                new("TargetVipProductIds", bundleId.ToString()),
                new("TargetVipProductIds", schoolId.ToString()),
                new($"ProductDiscountsInFen[{bundleId}]", "7000"),
                new($"ProductDiscountsInFen[{schoolId}]", "")
            ], editUrl))
            {
                AssertRedirect(saveRes, $"/DistributionChannels/Details/{channelId}");
            }

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                var updated = await db.Coupons.Include(c => c.TargetVipProducts).SingleAsync(c => c.Id == couponId);
                Assert.AreEqual(500, updated.AmountInFen);
                Assert.AreEqual(2, updated.TargetVipProducts.Count);
                Assert.AreEqual(7000, updated.ResolveDiscountInFen(19800, bundleId));
                Assert.AreEqual(500, updated.ResolveDiscountInFen(3990, schoolId));
                Assert.IsNull(updated.TargetVipProducts.Single(tp => tp.VipProductId == schoolId).DiscountInFen);
                Assert.IsFalse(updated.AppliesToProduct(annualId));
            }
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var coupons = await db.Coupons.Include(c => c.TargetVipProducts).Where(c => c.DistributionChannelId == channelId).ToListAsync();
            db.Coupons.RemoveRange(coupons);
            var ch = await db.DistributionChannels.FindAsync(channelId);
            if (ch != null) db.DistributionChannels.Remove(ch);
            var pIds = new[] { bundleId, annualId, halfYearId, monthId, schoolId }.Where(id => id != Guid.Empty).ToArray();
            var prods = await db.VipProducts.Where(p => pIds.Contains(p.Id)).ToListAsync();
            db.VipProducts.RemoveRange(prods);
            var cats = await db.TotalCategories.Where(c => createdCatIds.Contains(c.Id)).ToListAsync();
            db.TotalCategories.RemoveRange(cats);
            var insts = await db.Institutions.Where(i => createdInstIds.Contains(i.Id)).ToListAsync();
            db.Institutions.RemoveRange(insts);
            await db.SaveChangesAsync();
        }
    }

    [TestMethod]
    public async Task MiniProgramPreviewMyBenefitsAutoSelectAndVirtualCheckoutRespectPerProductDiscounts()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tiered-checkout-{Guid.NewGuid():N}.db");
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var login = new StubWeChatService();
        var handler = new CheckoutSessionHandler();
        IHost? server = null;

        var bundleId = Guid.NewGuid();
        var annualId = Guid.NewGuid();
        var halfYearId = Guid.NewGuid();
        var monthId = Guid.NewGuid();
        var schoolId = Guid.NewGuid();

        try
        {
            TestStartupWithMockWeChat.SqliteConnectionString = $"Data Source={dbPath}";
            TestStartupWithMockWeChat.VirtualPaymentHttpClientFactory = new StaticHttpClientFactory(handler);
            TestStartupWithMockWeChat.MockWeChatService = login;
            TestStartupWithMockWeChat.MockWeChatPayService = new StubWeChatPayService();
            TestStartupWithMockWeChat.MockDistributionChannelService = new StubDistributionChannelService();

            using var reservation = new TestPortReservation();
            http.BaseAddress = new Uri($"http://localhost:{reservation.Port}");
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
                $"--AppSettings:WeChat:VirtualPayment:Products:{schoolId}:ProductId=vp-school",
                $"--AppSettings:WeChat:VirtualPayment:Products:{schoolId}:PriceInFen=3990"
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
                var channel = new DistributionChannel { AgencyName = "小红书官号" };
                db.AddRange(cn, west, mock, suzhou, channel);

                var bundle = new VipProduct { Id = bundleId, Name = "三科一卡通", Type = VipProductType.Bundle, PriceInFen = 19800, DurationDays = 365, IsEnabled = true };
                bundle.BundleCategories.Add(new VipProductCategory { VipProductId = bundleId, TotalCategory = cn });
                bundle.BundleCategories.Add(new VipProductCategory { VipProductId = bundleId, TotalCategory = west });
                bundle.BundleInstitutions.Add(new VipProductInstitution { VipProductId = bundleId, Institution = mock });

                var annual = new VipProduct { Id = annualId, Name = "中国音乐史年卡", Type = VipProductType.Category, TotalCategory = cn, PriceInFen = 6990, DurationDays = 365, IsEnabled = true };
                var halfYear = new VipProduct { Id = halfYearId, Name = "中国音乐史半年卡", Type = VipProductType.Category, TotalCategory = cn, PriceInFen = 3990, DurationDays = 180, IsEnabled = true };
                var month = new VipProduct { Id = monthId, Name = "中国音乐史月卡", Type = VipProductType.Category, TotalCategory = cn, PriceInFen = 990, DurationDays = 30, IsEnabled = true };
                var school = new VipProduct { Id = schoolId, Name = "苏州大学真题", Type = VipProductType.Institution, Institution = suzhou, PriceInFen = 3990, DurationDays = 365, IsEnabled = true };
                db.AddRange(bundle, annual, halfYear, month, school);
                await db.SaveChangesAsync();

                var coupons = scope.ServiceProvider.GetRequiredService<ICouponService>();
                await coupons.CreateAsync(
                    channel.Id,
                    "XHS2026",
                    0,
                    false,
                    [bundleId, annualId, halfYearId, schoolId],
                    new Dictionary<Guid, int?>
                    {
                        [bundleId] = 8000,
                        [annualId] = 2500,
                        [halfYearId] = 1500,
                        [schoolId] = 1000
                    });
                await coupons.CreateAsync(channel.Id, "FLAT20", 2000, false, [bundleId, annualId, halfYearId, schoolId]);
            }

            await server.StartAsync();

            // Sign in as buyer
            login.Sessions["buyer-open-id"] = new WeChatSessionResult
            {
                IsSuccess = true,
                OpenId = "buyer-open-id",
                SessionKey = "session-key-1"
            };
            using (var loginRes = await http.PostAsJsonAsync("/api/Auth/login", new Code2SessionDto { Code = "buyer-open-id" }))
            {
                Assert.AreEqual(HttpStatusCode.OK, loginRes.StatusCode);
                var token = (await loginRes.Content.ReadFromJsonAsync<TokenDto>())!.Token;
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            // 1. Explicit preview across all 4 applicable Xiaohongshu products
            foreach (var (pid, expectedDiscount, expectedPayable) in new[]
            {
                (bundleId, 8000, 11800),
                (annualId, 2500, 4490),
                (halfYearId, 1500, 2490),
                (schoolId, 1000, 2990)
            })
            {
                using var res = await http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = pid, couponCode = "XHS2026" });
                Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.AreEqual(expectedDiscount, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(expectedPayable, doc.RootElement.GetProperty("amountInFen").GetInt32());
                Assert.AreEqual("XHS2026", doc.RootElement.GetProperty("appliedCouponCode").GetString());
            }

            // 2. Excluded ¥9.9 month card must be rejected by XHS2026
            using (var monthRes = await http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = monthId, couponCode = "XHS2026" }))
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, monthRes.StatusCode);
                Assert.Contains("不适用", await monthRes.Content.ReadAsStringAsync());
            }

            // 3. Claim BOTH XHS2026 (AmountInFen=0, Bundle -8000, School -1000) and FLAT20 (AmountInFen=2000)
            Assert.AreEqual(HttpStatusCode.OK, (await http.PostAsync("/api/benefit/claim?code=XHS2026", null)).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await http.PostAsync("/api/benefit/claim?code=FLAT20", null)).StatusCode);

            // 4. GET /api/benefit/my exposes productDiscounts map
            using (var myRes = await http.GetAsync("/api/benefit/my"))
            {
                Assert.AreEqual(HttpStatusCode.OK, myRes.StatusCode);
                using var myDoc = JsonDocument.Parse(await myRes.Content.ReadAsStringAsync());
                var xhs = myDoc.RootElement.EnumerateArray().Single(e => e.GetProperty("code").GetString() == "XHS2026");
                Assert.AreEqual(8000, xhs.GetProperty("productDiscounts").GetProperty(bundleId.ToString()).GetInt32());
                Assert.AreEqual(1000, xhs.GetProperty("productDiscounts").GetProperty(schoolId.ToString()).GetInt32());
            }

            // 5. Auto-apply best coupon chooses by resolved per-product discount (NOT raw AmountInFen!)
            using (var autoBundle = await http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = bundleId }))
            {
                Assert.AreEqual(HttpStatusCode.OK, autoBundle.StatusCode);
                using var doc = JsonDocument.Parse(await autoBundle.Content.ReadAsStringAsync());
                Assert.AreEqual("XHS2026", doc.RootElement.GetProperty("appliedCouponCode").GetString());
                Assert.AreEqual(8000, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(11800, doc.RootElement.GetProperty("amountInFen").GetInt32());
                Assert.IsTrue(doc.RootElement.GetProperty("autoApplied").GetBoolean());
            }

            using (var autoSchool = await http.PostAsJsonAsync("/api/benefit/preview", new { vipProductId = schoolId }))
            {
                Assert.AreEqual(HttpStatusCode.OK, autoSchool.StatusCode);
                using var doc = JsonDocument.Parse(await autoSchool.Content.ReadAsStringAsync());
                Assert.AreEqual("FLAT20", doc.RootElement.GetProperty("appliedCouponCode").GetString());
                Assert.AreEqual(2000, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(1990, doc.RootElement.GetProperty("amountInFen").GetInt32());
                Assert.IsTrue(doc.RootElement.GetProperty("autoApplied").GetBoolean());
            }

            // 6. Real relational VirtualPaymentCheckoutService applies tiered discount (¥198 - ¥80 = ¥118)
            using (var checkoutRes = await http.PostAsJsonAsync("/api/virtual-payment/create-order", new
            {
                vipProductId = bundleId,
                loginCode = "fresh-code-bundle"
            }))
            {
                Assert.AreEqual(HttpStatusCode.OK, checkoutRes.StatusCode, await checkoutRes.Content.ReadAsStringAsync());
                using var doc = JsonDocument.Parse(await checkoutRes.Content.ReadAsStringAsync());
                Assert.AreEqual(8000, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(11800, doc.RootElement.GetProperty("amountInFen").GetInt32());
                Assert.AreEqual("XHS2026", doc.RootElement.GetProperty("appliedCouponCode").GetString());
            }

            // 7. Update school override on XHS2026 from 1000 -> 2500 and verify checkout picks up fresh override!
            using (var scope = server.Services.CreateScope())
            {
                var coupons = scope.ServiceProvider.GetRequiredService<ICouponService>();
                var xhs = await coupons.GetByCodeAsync("XHS2026");
                await coupons.UpdateDiscountsAsync(
                    xhs!.Id,
                    0,
                    [bundleId, annualId, halfYearId, schoolId],
                    new Dictionary<Guid, int?>
                    {
                        [bundleId] = 8000,
                        [annualId] = 2500,
                        [halfYearId] = 1500,
                        [schoolId] = 2500
                    });
            }

            using (var checkoutSchool = await http.PostAsJsonAsync("/api/virtual-payment/create-order", new
            {
                vipProductId = schoolId,
                loginCode = "fresh-code-school"
            }))
            {
                Assert.AreEqual(HttpStatusCode.OK, checkoutSchool.StatusCode, await checkoutSchool.Content.ReadAsStringAsync());
                using var doc = JsonDocument.Parse(await checkoutSchool.Content.ReadAsStringAsync());
                Assert.AreEqual(2500, doc.RootElement.GetProperty("discountInFen").GetInt32());
                Assert.AreEqual(1490, doc.RootElement.GetProperty("amountInFen").GetInt32());
                Assert.AreEqual("XHS2026", doc.RootElement.GetProperty("appliedCouponCode").GetString());
            }
        }
        finally
        {
            if (server != null) { await server.StopAsync(); server.Dispose(); }
            http.Dispose();
            handler.Dispose();
            TestStartupWithMockWeChat.SqliteConnectionString = null;
            TestStartupWithMockWeChat.VirtualPaymentHttpClientFactory = null;
            TestStartupWithMockWeChat.MockWeChatService = null;
            TestStartupWithMockWeChat.MockWeChatPayService = null;
            TestStartupWithMockWeChat.MockDistributionChannelService = null;
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    private async Task<HttpResponseMessage> PostFormWithMultiValues(
        string url,
        List<KeyValuePair<string, string>> fields,
        string tokenUrl)
    {
        var token = await GetAntiCsrfToken(tokenUrl);
        fields.Add(new KeyValuePair<string, string>("__RequestVerificationToken", token));
        return await Http.PostAsync(url, new FormUrlEncodedContent(fields));
    }

    private sealed class CheckoutSessionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = JsonSerializer.Serialize(new { openid = "buyer-open-id", session_key = "fresh-session-key" });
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
}
