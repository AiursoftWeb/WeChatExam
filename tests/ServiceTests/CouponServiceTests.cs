using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.InMemory;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Tests.ServiceTests;

[TestClass]
public class CouponServiceTests
{
    private WeChatExamDbContext _dbContext = null!;
    private CouponService _service = null!;
    private Guid _channelId;
    private Guid _productId;

    [TestInitialize]
    public void TestInitialize()
    {
        var options = new DbContextOptionsBuilder<InMemoryContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _dbContext = new InMemoryContext(options);
        _service = new CouponService(_dbContext);

        // Setup base data
        var channel = new DistributionChannel { AgencyName = "Test Agency" };
        _dbContext.DistributionChannels.Add(channel);
        _channelId = channel.Id;

        var product = new VipProduct { Name = "Test VIP", PriceInFen = 10000, DurationDays = 30 };
        _dbContext.VipProducts.Add(product);
        _productId = product.Id;

        _dbContext.SaveChanges();
    }

    [TestMethod]
    [DataRow(" ", "\t")]
    [DataRow("\u00a0", "\u3000")]
    public async Task LegacyCouponBoundaryWhitespaceDoesNotChangeIdentity(string prefix, string suffix)
    {
        var legacy = new Coupon { Code = prefix + "LEGACY" + suffix, DistributionChannelId = _channelId, AmountInFen = 1000 };
        _dbContext.Coupons.Add(legacy);
        await _dbContext.SaveChangesAsync();
        var (valid, _, coupon) = await _service.ValidateCouponAsync("  legacy\n", _productId, "buyer");
        Assert.IsTrue(valid);
        Assert.AreEqual(legacy.Id, coupon!.Id);
        Assert.IsTrue((await _service.ClaimCouponAsync("buyer", "LEGACY")).Success);
        Assert.AreEqual(prefix + "LEGACY" + suffix, (await _dbContext.Coupons.SingleAsync()).Code);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.CreateAsync(_channelId, "legacy", 1000, false));
    }

    [TestMethod]
    public async Task NewCouponTrimsOnlyBoundariesAndRejectsBlankOrAmbiguousCodes()
    {
        var coupon = await _service.CreateAsync(_channelId, "\u00a0 Save 100 \u3000", 1000, false);
        Assert.AreEqual("SAVE 100", coupon.Code);
        Assert.IsNull(await _service.GetByCodeAsync("SAVE100"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.CreateAsync(_channelId, " \u00a0", 1000, false));
        _dbContext.Coupons.Add(new Coupon { Code = "SAVE 100\u00a0", DistributionChannelId = _channelId, AmountInFen = 2000 });
        await _dbContext.SaveChangesAsync();
        Assert.IsNull(await _service.GetByCodeAsync("SAVE 100"));
        Assert.IsFalse((await _service.ClaimCouponAsync("buyer", "SAVE 100")).Success);
    }

    [TestMethod]
    public async Task AmountEditsRespectApplicableProductPricesAndPreserveClaimHistory()
    {
        var targeted = await _service.CreateAsync(_channelId, "EDIT-TARGETED", 500, false, [_productId]);
        Assert.IsTrue((await _service.ClaimCouponAsync("buyer", targeted.Code)).Success);
        await _service.UpdateAmountAsync(targeted.Id, 2500);
        Assert.AreEqual(2500, (await _service.GetBestApplicableCouponAsync("buyer", _productId))!.AmountInFen);
        foreach (var amount in new[] { -1, 10001 })
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.UpdateAmountAsync(targeted.Id, amount));
        var global = await _service.CreateAsync(_channelId, "EDIT-GLOBAL", 500, false);
        _dbContext.VipProducts.Add(new VipProduct { Name = "Cheaper product", PriceInFen = 600 });
        await _dbContext.SaveChangesAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.UpdateAmountAsync(global.Id, 601));
        await _service.UpdateAmountAsync(global.Id, 0);
        Assert.AreEqual(0, global.AmountInFen);
        Assert.AreEqual(2500, targeted.AmountInFen);
        Assert.AreEqual(1, await _dbContext.UserClaimedCoupons.CountAsync(c => c.CouponId == targeted.Id));
    }

    [TestMethod]
    public async Task StoppingOneCouponPreservesClaimsAndAllowsRestoringAnUnusedClaim()
    {
        var coupon = await _service.CreateAsync(_channelId, "STOP-RESTORE", 500, false);
        Assert.IsTrue((await _service.ClaimCouponAsync("claimant", coupon.Code)).Success);
        await _service.SetEnabledAsync(coupon.Id, false);
        Assert.IsFalse((await _service.ValidateCouponAsync(coupon.Code, _productId, "claimant")).IsValid);
        Assert.IsFalse((await _service.ClaimCouponAsync("other-buyer", coupon.Code)).Success);
        Assert.IsFalse((await _service.GetMyAvailableCouponsAsync("claimant")).Any(c => c.Id == coupon.Id));
        Assert.AreEqual(1, await _dbContext.UserClaimedCoupons.CountAsync(c => c.CouponId == coupon.Id));
        await _service.SetEnabledAsync(coupon.Id, true);
        Assert.IsTrue((await _service.GetMyAvailableCouponsAsync("claimant")).Any(c => c.Id == coupon.Id));
        Assert.IsTrue((await _service.ValidateCouponAsync(coupon.Code, _productId, "claimant")).IsValid);
    }

    [TestMethod]
    public async Task ExistingOrderCanRecordSettlementAfterDisableAndEnablingDoesNotResetSingleUse()
    {
        var coupon = await _service.CreateAsync(_channelId, "ALREADY-ORDERED", 500, true);
        var order = new PaymentOrder { UserId = "buyer", CouponId = coupon.Id, OutTradeNo = "Reserved", Description = "Reserved purchase", AmountInFen = 500, DiscountInFen = 500, Status = PaymentOrderStatus.Paid };
        _dbContext.PaymentOrders.Add(order);
        await _dbContext.SaveChangesAsync();
        await _service.SetEnabledAsync(coupon.Id, false);
        // Settlement records a previously created order; it must not depend on
        // whether the coupon can be offered to new buyers today.
        await _service.RecordUsageAsync(coupon.Id, "buyer", order.Id, 500);
        await _service.SetEnabledAsync(coupon.Id, true);
        _dbContext.ChangeTracker.Clear();
        var stored = (await _dbContext.Coupons.FindAsync(coupon.Id))!;
        Assert.AreEqual("buyer", stored.UsedByUserId);
        Assert.IsNotNull(stored.UsedAt);
        Assert.AreEqual(500, stored.AmountInFen);
        Assert.IsFalse((await _service.ValidateCouponAsync(coupon.Code, _productId, "buyer")).IsValid);
        Assert.IsTrue(await _dbContext.CouponUsages.AnyAsync(u => u.CouponId == coupon.Id && u.PaymentOrderId == order.Id));
        var savedOrder = (await _dbContext.PaymentOrders.FindAsync(order.Id))!;
        Assert.AreEqual(500, savedOrder.AmountInFen);
        Assert.AreEqual(500, savedOrder.DiscountInFen);
    }

    [TestMethod]
    public async Task TestCreateCoupon()
    {
        var coupon = await _service.CreateAsync(_channelId, "SAVE50", 5000, false);
        Assert.IsNotNull(coupon);
        Assert.AreEqual("SAVE50", coupon.Code);
        Assert.AreEqual(5000, coupon.AmountInFen);
        Assert.IsFalse(coupon.IsSingleUse);
    }

    [TestMethod]
    public async Task TestValidateCoupon_Valid()
    {
        await _service.CreateAsync(_channelId, "WELCOME", 1000, false);
        var (isValid, _, coupon) = await _service.ValidateCouponAsync("WELCOME", _productId, "user1");
        Assert.IsTrue(isValid);
        Assert.IsNotNull(coupon);
    }

    [TestMethod]
    public async Task TestValidateCoupon_InvalidCode()
    {
        var (isValid, error, _) = await _service.ValidateCouponAsync("NONEXISTENT", _productId, "user1");
        Assert.IsFalse(isValid);
        Assert.AreEqual("优惠码无效", error);
    }

    [TestMethod]
    public async Task TestClaimCoupon_AndAutoBind()
    {
        var userId = "new-user";
        await _service.CreateAsync(_channelId, "BINDME", 0, false);

        var (success, _) = await _service.ClaimCouponAsync(userId, "BINDME");
        Assert.IsTrue(success);

        // Verify binding
        var binding = await _dbContext.UserDistributionChannels.FirstOrDefaultAsync(b => b.UserId == userId);
        Assert.IsNotNull(binding);
        Assert.AreEqual(_channelId, binding.DistributionChannelId);

        // Verify claim record
        var claim = await _dbContext.UserClaimedCoupons.FirstOrDefaultAsync(c => c.UserId == userId);
        Assert.IsNotNull(claim);
        Assert.IsFalse(claim.IsUsed);
    }

    [TestMethod]
    public async Task TestClaimCoupon_SingleUseRestriction()
    {
        await _service.CreateAsync(_channelId, "SINGLE", 1000, true);

        // User 1 claims
        var (res1, _) = await _service.ClaimCouponAsync("user1", "SINGLE");
        Assert.IsTrue(res1);

        // User 2 attempts to claim the same single-use coupon
        var (res2, error) = await _service.ClaimCouponAsync("user2", "SINGLE");
        Assert.IsFalse(res2);
        Assert.AreEqual("该一次性优惠券已被他人领取", error);
    }

    [TestMethod]
    public async Task TestGetBestApplicableCoupon()
    {
        var userId = "user1";
        // Create two coupons: one for 10 yuan, one for 20 yuan
        await _service.CreateAsync(_channelId, "LOW", 1000, false);
        await _service.CreateAsync(_channelId, "HIGH", 2000, false);

        await _service.ClaimCouponAsync(userId, "LOW");
        await _service.ClaimCouponAsync(userId, "HIGH");

        var best = await _service.GetBestApplicableCouponAsync(userId, _productId);
        Assert.IsNotNull(best);
        Assert.AreEqual(2000, best.AmountInFen); // Should pick the 20 yuan one
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DirectRedemptionRespectsExistingSingleUseClaim(bool singleUse)
    {
        var coupon = await _service.CreateAsync(_channelId, "CLAIMED", 1000, singleUse);
        // Unclaimed codes remain redeemable directly; only existing private claims restrict the user.
        Assert.IsTrue((await _service.ValidateCouponAsync(coupon.Code, _productId, "other-user")).IsValid);
        Assert.IsTrue((await _service.ClaimCouponAsync("owner", coupon.Code)).Success);
        _dbContext.ChangeTracker.Clear();

        var owner = await _service.ValidateCouponAsync(coupon.Code, _productId, "owner");
        var other = await _service.ValidateCouponAsync(coupon.Code, _productId, "other-user");
        Assert.IsTrue(owner.IsValid);
        Assert.AreEqual(!singleUse, other.IsValid);
        if (singleUse) Assert.AreEqual("该一次性优惠券已被他人领取", other.ErrorMessage);
        Assert.AreEqual(1, await _dbContext.UserClaimedCoupons.CountAsync());
        Assert.AreEqual("owner", (await _dbContext.UserClaimedCoupons.SingleAsync()).UserId);
        Assert.IsFalse((await _dbContext.UserClaimedCoupons.SingleAsync()).IsUsed);
        Assert.AreEqual(0, await _dbContext.CouponUsages.CountAsync());
    }

    [TestMethod]
    public async Task TestRecordUsage()
    {
        var userId = "user1";
        var coupon = await _service.CreateAsync(_channelId, "USEME", 500, false);
        await _service.ClaimCouponAsync(userId, "USEME");

        var orderId = Guid.NewGuid();
        await _service.RecordUsageAsync(coupon.Id, userId, orderId, 500);

        // Verify claim is marked as used
        var claim = await _dbContext.UserClaimedCoupons.FirstAsync(c => c.UserId == userId && c.CouponId == coupon.Id);
        Assert.IsTrue(claim.IsUsed);

        // Verify usage record
        var usage = await _dbContext.CouponUsages.AnyAsync(u => u.PaymentOrderId == orderId);
        Assert.IsTrue(usage);
    }

    [TestMethod]
    [DataRow("channel")]
    [DataRow("coupon")]
    [DataRow("consumed")]
    public async Task UnavailableClaimedCouponCannotBeSelectedOrListed(string reason)
    {
        var coupon = await _service.CreateAsync(_channelId, "UNAVAILABLE", 5000, true);
        await _service.ClaimCouponAsync("user1", coupon.Code);
        if (reason == "channel")
            (await _dbContext.DistributionChannels.FindAsync(_channelId))!.IsEnabled = false;
        else if (reason == "coupon")
            coupon.IsEnabled = false;
        else
            coupon.UsedByUserId = "another-user";
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var validation = await _service.ValidateCouponAsync(coupon.Code, _productId, "user1");
        Assert.IsFalse(validation.IsValid);
        Assert.IsNull(await _service.GetBestApplicableCouponAsync("user1", _productId));
        Assert.AreEqual(0, (await _service.GetMyAvailableCouponsAsync("user1")).Count);
        Assert.IsFalse((await _dbContext.UserClaimedCoupons.SingleAsync()).IsUsed);
        Assert.AreEqual(0, await _dbContext.CouponUsages.CountAsync());
    }

    [TestMethod]
    public async Task DisabledChannelPreventsClaimWithoutBindingUserAndCanBeReenabled()
    {
        var coupon = await _service.CreateAsync(_channelId, "CHANNEL", 1000, false);
        var channel = (await _dbContext.DistributionChannels.FindAsync(_channelId))!;
        channel.IsEnabled = false;
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Assert.IsFalse((await _service.ClaimCouponAsync("user1", coupon.Code)).Success);
        Assert.AreEqual(0, await _dbContext.UserClaimedCoupons.CountAsync());
        Assert.AreEqual(0, await _dbContext.UserDistributionChannels.CountAsync());

        (await _dbContext.DistributionChannels.FindAsync(_channelId))!.IsEnabled = true;
        await _dbContext.SaveChangesAsync();
        Assert.IsTrue((await _service.ClaimCouponAsync("user1", coupon.Code)).Success);
        Assert.AreEqual(coupon.Id, (await _service.GetBestApplicableCouponAsync("user1", _productId))!.Id);
    }

    [TestMethod]
    public async Task AutomaticSelectionKeepsBestEligibleProductDiscount()
    {
        var otherChannel = new DistributionChannel { AgencyName = "Other channel" };
        var otherProduct = new VipProduct { Name = "Other school", PriceInFen = 10000, DurationDays = 30 };
        _dbContext.AddRange(otherChannel, otherProduct);
        await _dbContext.SaveChangesAsync();
        var disabled = await _service.CreateAsync(_channelId, "DISABLED", 5000, false);
        var wrongProduct = await _service.CreateAsync(otherChannel.Id, "OTHER", 4000, false, [otherProduct.Id]);
        var best = await _service.CreateAsync(otherChannel.Id, "BEST", 2000, false, [_productId]);
        var lower = await _service.CreateAsync(otherChannel.Id, "LOWER", 1000, false);
        foreach (var coupon in new[] { disabled, wrongProduct, best, lower })
            await _service.ClaimCouponAsync("user1", coupon.Code);
        (await _dbContext.DistributionChannels.FindAsync(_channelId))!.IsEnabled = false;
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Assert.AreEqual(best.Id, (await _service.GetBestApplicableCouponAsync("user1", _productId))!.Id);
        Assert.AreEqual(wrongProduct.Id, (await _service.GetBestApplicableCouponAsync("user1", otherProduct.Id))!.Id);
        CollectionAssert.AreEquivalent(new[] { wrongProduct.Id, best.Id, lower.Id },
            (await _service.GetMyAvailableCouponsAsync("user1")).Select(c => c.Id).ToArray());
        Assert.IsNull(await _service.GetBestApplicableCouponAsync("unrelated-user", _productId));
    }

    [TestMethod]
    public async Task TestCreateCoupon_NegativeDiscount()
    {
        try
        {
            await _service.CreateAsync(_channelId, "NEGATIVE", -100, false);
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException)
        {
            // Success
        }
    }

    [TestMethod]
    public async Task TestCreateCoupon_DiscountTooHigh()
    {
        // Product is 10000 fen (100 CNY), try to create a 20000 fen coupon
        try
        {
            await _service.CreateAsync(_channelId, "TOO_MUCH", 20000, false);
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException)
        {
            // Success
        }
    }

    [TestMethod]
    public async Task TestCreateCoupon_TargetedDiscountTooHigh()
    {
        var product = new VipProduct { Name = "Cheap VIP", PriceInFen = 500, IsEnabled = true };
        _dbContext.VipProducts.Add(product);
        await _dbContext.SaveChangesAsync();

        // Try to create 1000 fen coupon for 500 fen product
        try
        {
            await _service.CreateAsync(_channelId, "TARGET_TOO_MUCH", 1000, false, new List<Guid> { product.Id });
            Assert.Fail("Should have thrown InvalidOperationException");
        }
        catch (InvalidOperationException)
        {
            // Success
        }
    }

    [TestMethod]
    public async Task TieredPerProductDiscountsValidateResolveAndPreserveOnLegacyAmountUpdate()
    {
        var bundle = new VipProduct { Name = "一卡通", PriceInFen = 19800, DurationDays = 365, IsEnabled = true };
        var annual = new VipProduct { Name = "单科年卡", PriceInFen = 6990, DurationDays = 365, IsEnabled = true };
        var school = new VipProduct { Name = "真题年卡", PriceInFen = 3990, DurationDays = 365, IsEnabled = true };
        var month = new VipProduct { Name = "月卡", PriceInFen = 990, DurationDays = 30, IsEnabled = true };
        _dbContext.AddRange(bundle, annual, school, month);
        await _dbContext.SaveChangesAsync();

        // Reject negative override or override exceeding product price
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.CreateAsync(
            _channelId, "BAD-NEG", 0, false, [bundle.Id],
            new Dictionary<Guid, int?> { [bundle.Id] = -1 }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.CreateAsync(
            _channelId, "BAD-HIGH", 0, false, [school.Id],
            new Dictionary<Guid, int?> { [school.Id] = 4000 }));

        // Create mixed tiered coupon: bundle=-8000, annual=-2500, school inherits default=1000, month excluded.
        var tiered = await _service.CreateAsync(
            _channelId,
            "XHS-MIX",
            1000,
            false,
            [bundle.Id, annual.Id, school.Id],
            new Dictionary<Guid, int?>
            {
                [bundle.Id] = 8000,
                [annual.Id] = 2500,
                [school.Id] = null
            });

        var loaded = await _service.GetByIdAsync(tiered.Id);
        Assert.IsNotNull(loaded);
        Assert.IsTrue(loaded.HasPerProductDiscounts);
        Assert.AreEqual((1000, 8000), loaded.GetDiscountRangeInFen());
        Assert.AreEqual(8000, loaded.ResolveDiscountInFen(bundle.PriceInFen, bundle.Id));
        Assert.AreEqual(2500, loaded.ResolveDiscountInFen(annual.PriceInFen, annual.Id));
        Assert.AreEqual(1000, loaded.ResolveDiscountInFen(school.PriceInFen, school.Id));
        Assert.IsFalse(loaded.AppliesToProduct(month.Id));

        // Legacy UpdateAmountAsync respects school's inherited price ceiling (3990) while preserving overrides!
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.UpdateAmountAsync(tiered.Id, 4000));
        await _service.UpdateAmountAsync(tiered.Id, 1200);
        var afterLegacyEdit = await _service.GetByIdAsync(tiered.Id);
        Assert.AreEqual(8000, afterLegacyEdit!.ResolveDiscountInFen(bundle.PriceInFen, bundle.Id));
        Assert.AreEqual(2500, afterLegacyEdit.ResolveDiscountInFen(annual.PriceInFen, annual.Id));
        Assert.AreEqual(1200, afterLegacyEdit.ResolveDiscountInFen(school.PriceInFen, school.Id));

        // UpdateDiscountsAsync replaces targets and overrides atomically
        await _service.UpdateDiscountsAsync(
            tiered.Id,
            0,
            [bundle.Id, school.Id],
            new Dictionary<Guid, int?>
            {
                [bundle.Id] = 7500,
                [school.Id] = 1500
            });
        var afterTierEdit = await _service.GetByIdAsync(tiered.Id);
        Assert.AreEqual(2, afterTierEdit!.TargetVipProducts.Count);
        Assert.AreEqual(7500, afterTierEdit.ResolveDiscountInFen(bundle.PriceInFen, bundle.Id));
        Assert.AreEqual(1500, afterTierEdit.ResolveDiscountInFen(school.PriceInFen, school.Id));
        Assert.IsFalse(afterTierEdit.AppliesToProduct(annual.Id));
    }
}
