using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class VipBundleTests : TestBase
{
    [TestMethod]
    public async Task AdminCanCreateEditAndLockBundleProductAndApiExposesCoverage()
    {
        await LoginAsAdmin();

        Guid cnHistoryId;
        Guid westHistoryId;
        Guid mockSchoolId;
        Guid suzhouSchoolId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var cnHistory = new TotalCategory { Title = "中音史套卡测" };
            var westHistory = new TotalCategory { Title = "西音史套卡测" };
            var mockSchool = new Institution { Title = "综合卷套卡测" };
            var suzhouSchool = new Institution { Title = "苏大真题套卡测" };
            db.AddRange(cnHistory, westHistory, mockSchool, suzhouSchool);
            await db.SaveChangesAsync();
            cnHistoryId = cnHistory.Id;
            westHistoryId = westHistory.Id;
            mockSchoolId = mockSchool.Id;
            suzhouSchoolId = suzhouSchool.Id;
        }

        // Verify Create form renders Bundle option, search box, selected count, and referral inputs
        var createHtml = await Http.GetStringAsync("/VipProducts/Create");
        Assert.Contains("id=\"bundleSection\"", createHtml);
        Assert.Contains("id=\"bundleTargetSearch\"", createHtml);
        Assert.Contains("id=\"bundleSelectedCount\"", createHtml);
        Assert.Contains("id=\"referralDiscountYuanInput\"", createHtml);
        Assert.Contains("id=\"referralRewardYuanInput\"", createHtml);

        // Create Bundle via service (with 2 courses + 1 institution + referral 50/50)
        Guid bundleId;
        Guid initialRevision;
        using (var scope = Server!.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IVipProductService>();

            // Empty bundle must be rejected
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.CreateAsync(
                "空套卡",
                VipProductType.Bundle,
                null,
                19800,
                365));

            // Referral discount > price must be rejected
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.CreateAsync(
                "超额立减套卡",
                VipProductType.Bundle,
                null,
                19800,
                365,
                bundleCategoryIds: [cnHistoryId],
                referralDiscountInFen: 20000));

            var bundle = await service.CreateAsync(
                "三科一卡通",
                VipProductType.Bundle,
                null,
                19800,
                365,
                bundleCategoryIds: [cnHistoryId, westHistoryId],
                bundleInstitutionIds: [mockSchoolId],
                referralDiscountInFen: 5000,
                referralRewardInFen: 5000);
            bundleId = bundle.Id;
            initialRevision = bundle.VirtualGoodsRevision;

            // Updating only referral discount/reward must NOT bump VirtualGoodsRevision
            await service.UpdateAsync(
                bundleId,
                "三科一卡通",
                VipProductType.Bundle,
                null,
                19800,
                365,
                true,
                bundleCategoryIds: [cnHistoryId, westHistoryId],
                bundleInstitutionIds: [mockSchoolId],
                referralDiscountInFen: 4500,
                referralRewardInFen: 4500);
            var reloaded = await service.GetByIdAsync(bundleId);
            Assert.IsNotNull(reloaded);
            Assert.AreEqual(initialRevision, reloaded.VirtualGoodsRevision);
            Assert.AreEqual(4500, reloaded.ReferralDiscountInFen);
            Assert.AreEqual(4500, reloaded.ReferralRewardInFen);

            // Restore 5000/5000 and verify MiniProgram API output
            await service.UpdateAsync(
                bundleId,
                "三科一卡通",
                VipProductType.Bundle,
                null,
                19800,
                365,
                true,
                bundleCategoryIds: [cnHistoryId, westHistoryId],
                bundleInstitutionIds: [mockSchoolId],
                referralDiscountInFen: 5000,
                referralRewardInFen: 5000);
        }

        // Verify GET /api/payment/vip-products returns backward-compatible fields + new bundle coverage
        var catalogJson = await Http.GetStringAsync($"/api/payment/vip-products?totalCategoryId={cnHistoryId}");
        using (var doc = JsonDocument.Parse(catalogJson))
        {
            var items = doc.RootElement.EnumerateArray().ToList();
            var bundleItem = items.SingleOrDefault(i => i.GetProperty("id").GetGuid() == bundleId);
            Assert.AreEqual(JsonValueKind.Object, bundleItem.ValueKind);
            Assert.AreEqual("Bundle", bundleItem.GetProperty("type").GetString());
            Assert.AreEqual(5000, bundleItem.GetProperty("referralDiscountInFen").GetInt32());
            Assert.AreEqual(5000, bundleItem.GetProperty("referralRewardInFen").GetInt32());
            var catIds = bundleItem.GetProperty("coveredTotalCategoryIds").EnumerateArray().Select(e => e.GetGuid()).ToHashSet();
            var instIds = bundleItem.GetProperty("coveredInstitutionIds").EnumerateArray().Select(e => e.GetGuid()).ToHashSet();
            Assert.IsTrue(catIds.SetEquals([cnHistoryId, westHistoryId]));
            Assert.IsTrue(instIds.SetEquals([mockSchoolId]));
        }

        // Filtering by covered institution returns the Bundle; filtering by uncovered institution excludes it
        var mockSchoolJson = await Http.GetStringAsync($"/api/payment/vip-products?institutionId={mockSchoolId}");
        Assert.Contains(bundleId.ToString(), mockSchoolJson);
        var suzhouJson = await Http.GetStringAsync($"/api/payment/vip-products?institutionId={suzhouSchoolId}");
        Assert.DoesNotContain(bundleId.ToString(), suzhouJson);

        // Verify Edit page renders bundle coverage, Index lists it, and VipMembers/CreateCoupon show type & scope badges
        var editHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/VipProducts/Edit/{bundleId}"));
        Assert.Contains("三科一卡通", editHtml);
        Assert.Contains("value=\"50.00\"", editHtml);
        var indexHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/VipProducts?totalCategoryId={cnHistoryId}"));
        Assert.Contains("三科一卡通", indexHtml);

        var vipMemberCreateHtml = WebUtility.HtmlDecode(await Http.GetStringAsync("/VipMembers/Create"));
        Assert.Contains("[Bundle VIP] 三科一卡通 (365 days)", vipMemberCreateHtml);

        Guid channelId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var channel = new DistributionChannel { AgencyName = "套卡建码测渠道" };
            db.DistributionChannels.Add(channel);
            await db.SaveChangesAsync();
            channelId = channel.Id;
        }
        var createCouponHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/DistributionChannels/CreateCoupon?channelId={channelId}"));
        Assert.Contains("三科一卡通", createCouponHtml);
        Assert.Contains("中音史套卡测 + 西音史套卡测 + 综合卷套卡测", createCouponHtml);

        // Lock target once a membership references the bundle
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var user = await db.Users.FirstAsync();
            var membership = new VipMembership
            {
                UserId = user.Id,
                VipProductId = bundleId,
                StartTime = DateTime.UtcNow.AddDays(-1),
                EndTime = DateTime.UtcNow.AddDays(364)
            };
            db.VipMemberships.Add(membership);
            await db.SaveChangesAsync();

            try
            {
                var service = scope.ServiceProvider.GetRequiredService<IVipProductService>();
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.UpdateAsync(
                    bundleId,
                    "三科一卡通",
                    VipProductType.Bundle,
                    null,
                    19800,
                    365,
                    true,
                    bundleCategoryIds: [cnHistoryId],
                    bundleInstitutionIds: [mockSchoolId]));

                // Updating price/referral while keeping the same bundle scope still succeeds
                await service.UpdateAsync(
                    bundleId,
                    "三科一卡通改名",
                    VipProductType.Bundle,
                    null,
                    19800,
                    365,
                    true,
                    bundleCategoryIds: [cnHistoryId, westHistoryId],
                    bundleInstitutionIds: [mockSchoolId],
                    referralDiscountInFen: 5000,
                    referralRewardInFen: 5000);
            }
            finally
            {
                // Keep shared InMemory test DB clean for sibling tests
                db.VipMemberships.Remove(membership);
                var prod = await db.VipProducts.FindAsync(bundleId);
                if (prod != null) db.VipProducts.Remove(prod);
                var ch = await db.DistributionChannels.FindAsync(channelId);
                if (ch != null) db.DistributionChannels.Remove(ch);
                await db.SaveChangesAsync();
            }
        }
    }

    [TestMethod]
    public void LegacyVirtualGoodsFingerprintsRemainBitForBitUnchangedAndBundleIsSupported()
    {
        var pictureUrl = "https://example.com/vip.png";
        var courseId = Guid.NewGuid();
        var instId = Guid.NewGuid();
        var courseProduct = new VipProduct
        {
            Id = Guid.NewGuid(),
            VirtualGoodsRevision = Guid.NewGuid(),
            Name = "中国音乐史年卡",
            PriceInFen = 6990,
            DurationDays = 365,
            Type = VipProductType.Category,
            TotalCategoryId = courseId,
            ReferralDiscountInFen = 1500,
            ReferralRewardInFen = 1500
        };
        var expectedLegacyHash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                courseProduct.Id,
                courseProduct.VirtualGoodsRevision,
                courseProduct.Name,
                courseProduct.PriceInFen,
                courseProduct.DurationDays,
                courseProduct.Type,
                courseProduct.TotalCategoryId,
                courseProduct.InstitutionId,
                pictureUrl
            }))));
        Assert.AreEqual(expectedLegacyHash, VirtualPaymentGoodsCatalog.Fingerprint(courseProduct, pictureUrl));

        var emptyBundle = new VipProduct
        {
            Name = "空套卡",
            PriceInFen = 19800,
            DurationDays = 365,
            Type = VipProductType.Bundle
        };
        Assert.IsFalse(VirtualPaymentGoodsCatalog.IsSupported(emptyBundle));

        var validBundle = new VipProduct
        {
            Name = "三科一卡通",
            PriceInFen = 19800,
            DurationDays = 365,
            Type = VipProductType.Bundle
        };
        validBundle.BundleCategories.Add(new VipProductCategory { VipProductId = validBundle.Id, TotalCategoryId = courseId });
        validBundle.BundleInstitutions.Add(new VipProductInstitution { VipProductId = validBundle.Id, InstitutionId = instId });
        Assert.IsTrue(VirtualPaymentGoodsCatalog.IsSupported(validBundle));

        var fp1 = VirtualPaymentGoodsCatalog.Fingerprint(validBundle, pictureUrl);
        validBundle.BundleCategories.Add(new VipProductCategory { VipProductId = validBundle.Id, TotalCategoryId = Guid.NewGuid() });
        var fp2 = VirtualPaymentGoodsCatalog.Fingerprint(validBundle, pictureUrl);
        Assert.AreNotEqual(fp1, fp2);
    }

    [TestMethod]
    public void BundleMembershipExpandsPaperAccessWithoutUnlockingUncoveredInstitutions()
    {
        var cnId = Guid.NewGuid();
        var westId = Guid.NewGuid();
        var otherCourseId = Guid.NewGuid();
        var mockSchoolId = Guid.NewGuid();
        var suzhouSchoolId = Guid.NewGuid();

        var bundle = new VipProduct
        {
            Name = "三科一卡通",
            Type = VipProductType.Bundle,
            PriceInFen = 19800,
            DurationDays = 365
        };
        bundle.BundleCategories.Add(new VipProductCategory { VipProductId = bundle.Id, TotalCategoryId = cnId });
        bundle.BundleCategories.Add(new VipProductCategory { VipProductId = bundle.Id, TotalCategoryId = westId });
        bundle.BundleInstitutions.Add(new VipProductInstitution { VipProductId = bundle.Id, InstitutionId = mockSchoolId });

        var membership = new VipMembership
        {
            UserId = "u1",
            VipProductId = bundle.Id,
            VipProduct = bundle,
            StartTime = DateTime.UtcNow.AddDays(-1),
            EndTime = DateTime.UtcNow.AddDays(364)
        };

        var access = PaperAccessService.FromMemberships([membership]);
        Assert.IsTrue(PaperAccessService.CanAccess(new MockPaper { Title = "中音史模拟", TotalCategoryId = cnId }, access));
        Assert.IsTrue(PaperAccessService.CanAccess(new MockPaper { Title = "西音史模拟", TotalCategoryId = westId }, access));
        Assert.IsFalse(PaperAccessService.CanAccess(new MockPaper { Title = "其他课模拟", TotalCategoryId = otherCourseId }, access));
        Assert.IsTrue(PaperAccessService.CanAccess(new RealPaper { Title = "综合模拟卷", InstitutionId = mockSchoolId }, access));
        Assert.IsFalse(PaperAccessService.CanAccess(new RealPaper { Title = "苏州大学真题", InstitutionId = suzhouSchoolId }, access));
    }

    [TestMethod]
    public async Task BundleFulfillmentStackingAndSingleRowVirtualRefundWorkCorrectly()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<SqliteContext>().UseSqlite(connection).Options;
        await using var db = new SqliteContext(dbOptions);
        await db.Database.MigrateAsync();

        var user = new User { Id = "bundle-buyer-1", UserName = "bundle_buyer_1", DisplayName = "套卡测试学员", MiniProgramOpenId = "openid_bundle_1" };
        var cn = new TotalCategory { Title = "中国音乐史" };
        var west = new TotalCategory { Title = "西方音乐史" };
        var mockSchool = new Institution { Title = "综合模拟卷" };
        db.AddRange(user, cn, west, mockSchool);
        await db.SaveChangesAsync();

        var productService = new VipProductService(db);
        var cnMonthly = await productService.CreateAsync("中音史月卡", VipProductType.Category, cn.Id, 990, 30);
        var bundle = await productService.CreateAsync(
            "三科一卡通",
            VipProductType.Bundle,
            null,
            19800,
            365,
            bundleCategoryIds: [cn.Id, west.Id],
            bundleInstitutionIds: [mockSchool.Id],
            referralDiscountInFen: 5000,
            referralRewardInFen: 5000);

        var couponService = new CouponService(db);
        var changeService = new ChangeService(db);
        var fulfillment = new PaymentFulfillmentService(db, couponService, changeService, NullLogger<PaymentFulfillmentService>.Instance);
        var refundService = new VirtualPaymentRefundService(db);

        // 1. User first holds a 15-day remaining single-subject pass on 中音史
        var singleExpiry = DateTime.UtcNow.AddDays(15);
        db.VipMemberships.Add(new VipMembership
        {
            UserId = user.Id,
            VipProductId = cnMonthly.Id,
            StartTime = DateTime.UtcNow.AddDays(-15),
            EndTime = singleExpiry
        });
        await db.SaveChangesAsync();

        // 2. User buys 一卡通 (365d): must start from ~now + 365d (not inflated by 中音史's 15d)
        var bundleOrder = new PaymentOrder
        {
            OutTradeNo = "WCVBUNDLE00000001",
            UserId = user.Id,
            VipProductId = bundle.Id,
            Channel = PaymentChannel.WeChatVirtual,
            AmountInFen = 19800,
            Description = bundle.BuildOrderDescription()
        };
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.PaymentOrders.Add(bundleOrder);
            await db.SaveChangesAsync();
            await fulfillment.CompleteAsync(bundleOrder, "tx_bundle_1");
            db.PaymentLogs.Add(new PaymentLog
            {
                PaymentOrderId = bundleOrder.Id,
                EventType = "VirtualPaymentConfirmed",
                RawData = JsonSerializer.Serialize(new { bundleOrder.OutTradeNo, PlatformOrderId = "plat_bundle_1" })
            });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var bundleMembership = await db.VipMemberships.AsNoTracking()
            .SingleAsync(v => v.UserId == user.Id && v.VipProductId == bundle.Id);
        Assert.IsTrue((bundleMembership.EndTime - DateTime.UtcNow).TotalDays is > 364 and < 366);

        // 3. User buys 中音史月卡 (30d) while holding active 一卡通: must stack on top of 一卡通's EndTime!
        var stackedSingleOrder = new PaymentOrder
        {
            OutTradeNo = "WCVSINGLE00000002",
            UserId = user.Id,
            VipProductId = cnMonthly.Id,
            Channel = PaymentChannel.WeChatVirtual,
            AmountInFen = 990,
            Description = cnMonthly.BuildOrderDescription()
        };
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.PaymentOrders.Add(stackedSingleOrder);
            await db.SaveChangesAsync();
            await fulfillment.CompleteAsync(stackedSingleOrder, "tx_single_2");
            db.PaymentLogs.Add(new PaymentLog
            {
                PaymentOrderId = stackedSingleOrder.Id,
                EventType = "VirtualPaymentConfirmed",
                RawData = JsonSerializer.Serialize(new { stackedSingleOrder.OutTradeNo, PlatformOrderId = "plat_single_2" })
            });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var stackedSingleMembership = await db.VipMemberships.AsNoTracking()
            .SingleAsync(v => v.UserId == user.Id && v.VipProductId == cnMonthly.Id);
        Assert.IsTrue((stackedSingleMembership.EndTime - bundleMembership.EndTime).TotalDays is > 29.9 and < 30.1);

        // 4. Attempting to refund 一卡通 while the later stacked 中音史 extends beyond it -> ReviewRequired!
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var trackedBundleOrder = await db.PaymentOrders.SingleAsync(o => o.Id == bundleOrder.Id);
            var outcome = await refundService.CompleteAsync(trackedBundleOrder,
                new VirtualPaymentRefundConfirmation(bundleOrder.Id, "plat_bundle_1", "ref_bundle_1", 19800));
            await tx.CommitAsync();
            Assert.AreEqual(VirtualPaymentRefundOutcome.ReviewRequired, outcome);
        }

        // 5. Standalone refund on a second user with only 一卡通 -> Completed & single-row rollback!
        var user2 = new User { Id = "bundle-buyer-2", UserName = "bundle_buyer_2", DisplayName = "独立退款测试", MiniProgramOpenId = "openid_bundle_2" };
        db.Users.Add(user2);
        await db.SaveChangesAsync();
        var standaloneOrder = new PaymentOrder
        {
            OutTradeNo = "WCVBUNDLE00000003",
            UserId = user2.Id,
            VipProductId = bundle.Id,
            Channel = PaymentChannel.WeChatVirtual,
            AmountInFen = 19800,
            Description = bundle.BuildOrderDescription()
        };
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.PaymentOrders.Add(standaloneOrder);
            await db.SaveChangesAsync();
            await fulfillment.CompleteAsync(standaloneOrder, "tx_bundle_3");
            db.PaymentLogs.Add(new PaymentLog
            {
                PaymentOrderId = standaloneOrder.Id,
                EventType = "VirtualPaymentConfirmed",
                RawData = JsonSerializer.Serialize(new { standaloneOrder.OutTradeNo, PlatformOrderId = "plat_bundle_3" })
            });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var trackedOrder = await db.PaymentOrders.SingleAsync(o => o.Id == standaloneOrder.Id);
            var outcome = await refundService.CompleteAsync(trackedOrder,
                new VirtualPaymentRefundConfirmation(standaloneOrder.Id, "plat_bundle_3", "ref_bundle_3", 19800));
            await tx.CommitAsync();
            Assert.AreEqual(VirtualPaymentRefundOutcome.Completed, outcome);
        }

        var rolledBack = await db.VipMemberships.AsNoTracking()
            .SingleAsync(v => v.UserId == user2.Id && v.VipProductId == bundle.Id);
        Assert.IsFalse(rolledBack.IsActive);
        Assert.AreEqual(rolledBack.StartTime, rolledBack.EndTime);
    }
}
