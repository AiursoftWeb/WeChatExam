using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.WeChatExam.Tests.ServiceTests;

[TestClass]
public class VirtualPaymentCheckoutTests
{
    private SqliteContext _db = null!;
    private LoginHandler _handler = null!;
    private DbContextOptions<SqliteContext> _dbOptions = null!;
    private User _buyer = null!;
    private VipProduct _product = null!;
    private Coupon _coupon = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _dbOptions = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite($"Data Source=checkout-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Default Timeout=10").Options;
        _db = new SqliteContext(_dbOptions);
        await _db.Database.OpenConnectionAsync();
        await _db.Database.EnsureCreatedAsync();
        _handler = new LoginHandler();
        _buyer = new User { Id = Guid.NewGuid().ToString(), UserName = "buyer", DisplayName = "Buyer", MiniProgramOpenId = "buyer-openid", SessionKey = "old-session" };
        _product = new VipProduct { Name = "Course", TotalCategory = new TotalCategory { Title = "History" }, PriceInFen = 19800, DurationDays = 30 };
        _coupon = new Coupon { Code = "VIRTUAL120", AmountInFen = 12000, IsSingleUse = true,
            DistributionChannel = new DistributionChannel { Id = Guid.NewGuid(), AgencyName = "Agency" } };
        _db.AddRange(_buyer, _product, _coupon);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [TestCleanup]
    public async Task Cleanup() { await _db.DisposeAsync(); _handler.Dispose(); }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task FirstPurchaseCommitsExactSnapshotBeforeExposingFreshSessionSignatures(int environment)
    {
        var result = await CreateService(environment: environment).CreateAsync(_buyer.Id, _product.Id, "fresh-login", " VIRTUAL120 ");
        Assert.AreEqual(PaymentOrderStatus.Pending, result.Status);
        Assert.AreEqual(7800, result.AmountInFen); Assert.AreEqual(12000, result.DiscountInFen);
        Assert.AreEqual("VIRTUAL120", result.AppliedCouponCode);
        Assert.IsNull(_db.Database.CurrentTransaction);
        _db.ChangeTracker.Clear();
        var order = await _db.PaymentOrders.SingleAsync();
        var snapshot = await _db.VirtualPaymentSnapshots.SingleAsync();
        Assert.AreEqual(PaymentChannel.WeChatVirtual, order.Channel);
        Assert.AreEqual(order.OutTradeNo, result.OutTradeNo);
        Assert.AreEqual(order.Id, snapshot.PaymentOrderId);
        Assert.AreEqual("buyer-openid", snapshot.OpenId); Assert.AreEqual("test-app", snapshot.AppId);
        Assert.AreEqual(snapshot.SignData, result.PayParams!.SignData);
        using var json = JsonDocument.Parse(snapshot.SignData);
        Assert.AreEqual(19800, json.RootElement.GetProperty("goodsPrice").GetInt32());
        Assert.AreEqual(7800, json.RootElement.GetProperty("activitySellingPrice").GetInt32());
        Assert.AreEqual(environment, json.RootElement.GetProperty("env").GetInt32());
        Assert.AreEqual(Sign("requestVirtualPayment&" + snapshot.SignData, environment == 0 ? "live-key" : "sandbox-key"), result.PayParams.PaySig);
        Assert.AreEqual(Sign(snapshot.SignData, "fresh-session"), result.PayParams.Signature);
        Assert.AreNotEqual(Sign(snapshot.SignData, "old-session"), result.PayParams.Signature);
        Assert.AreEqual("old-session", (await _db.Users.SingleAsync()).SessionKey);
        Assert.AreEqual(1, await _db.PaymentLogs.CountAsync());
        Assert.AreEqual(0, await _db.VipMemberships.CountAsync());
        Assert.AreEqual(0, await _db.CouponUsages.CountAsync());
        Assert.AreEqual(0, await _db.Changes.CountAsync());
        Assert.IsNull((await _db.Coupons.SingleAsync()).UsedByUserId);
        Assert.AreEqual(1, _handler.Calls);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(_handler.Url!.Query);
        Assert.AreEqual("test-app", query["appid"].ToString());
        Assert.AreEqual("app-secret", query["secret"].ToString());
        Assert.AreEqual("fresh-login", query["js_code"].ToString());
        Assert.AreEqual("authorization_code", query["grant_type"].ToString());
        var response = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("fresh-session", response); Assert.DoesNotContain("app-secret", response);
        Assert.DoesNotContain("sandbox-key", response); Assert.DoesNotContain("live-key", response);
    }

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("wechat-off")]
    [DataRow("missing-user")]
    [DataRow("missing-openid")]
    [DataRow("empty-code")]
    [DataRow("large-code")]
    [DataRow("missing-appsecret")]
    public async Task InvalidPreconditionsDoNotConsumeLoginCodesOrCreateOrders(string fault)
    {
        if (fault == "missing-openid") await _db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.MiniProgramOpenId, (string?)null));
        var service = CreateService(enabled: fault != "disabled", weChatEnabled: fault != "wechat-off", secret: fault == "missing-appsecret" ? "" : "app-secret");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(fault == "missing-user" ? "missing" : _buyer.Id,
            _product.Id, fault == "empty-code" ? " " : fault == "large-code" ? new string('x', 513) : "fresh-login"));
        Assert.AreEqual(0, _handler.Calls); await AssertEmptyPurchase();
    }

    [TestMethod]
    [DataRow("openid")]
    [DataRow("missing-session")]
    [DataRow("platform")]
    [DataRow("network")]
    [DataRow("malformed")]
    public async Task FailedFreshLoginCannotChargeAnotherAccountOrExposeCredentials(string fault)
    {
        _handler.Fault = fault;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login"));
        Assert.DoesNotContain("sensitive", ex.ToString()); Assert.DoesNotContain("app-secret", ex.ToString());
        Assert.AreEqual("old-session", (await _db.Users.SingleAsync()).SessionKey);
        await AssertEmptyPurchase();
    }

    [TestMethod]
    public async Task ChangedBuyerAfterLoginCannotReserveAnOrder()
    {
        _handler.Hook = async () => { await _db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.MiniProgramOpenId, "changed")); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login"));
        await AssertEmptyPurchase();
    }

    [TestMethod]
    [DataRow(PaymentChannel.WeChatJsApi, PaymentOrderStatus.Pending)]
    [DataRow(PaymentChannel.WeChatJsApi, PaymentOrderStatus.Failed)]
    [DataRow(PaymentChannel.WeChatVirtual, PaymentOrderStatus.Pending)]
    [DataRow(PaymentChannel.WeChatVirtual, PaymentOrderStatus.Failed)]
    public async Task LocalExpirationDoesNotCloseOrReplaceAnEarlierPayment(PaymentChannel channel, PaymentOrderStatus status)
    {
        var old = new PaymentOrder { UserId = _buyer.Id, VipProductId = _product.Id, Channel = channel, Status = status,
            OutTradeNo = "OLD-ORDER", Description = "Old", AmountInFen = 19800, ExpiredAt = DateTime.UtcNow.AddDays(-1) };
        _db.Add(old); await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        var rejection = await Assert.ThrowsAsync<VirtualPaymentCheckoutException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login"));
        Assert.AreEqual("The previous payment is not confirmed closed. Please check its status before purchasing again.", rejection.Message);
        Assert.AreEqual(1, await _db.PaymentOrders.CountAsync());
        Assert.AreEqual(status, (await _db.PaymentOrders.SingleAsync()).Status);
        Assert.AreEqual(0, await _db.VirtualPaymentSnapshots.CountAsync());
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync());
    }

    [TestMethod]
    [DataRow(PaymentChannel.WeChatJsApi)]
    [DataRow(PaymentChannel.WeChatVirtual)]
    public async Task ReservedSingleUseCouponStaysReservedAcrossChannelsAndUsers(PaymentChannel channel)
    {
        var other = new User { Id = Guid.NewGuid().ToString(), UserName = "other", DisplayName = "Other" };
        _db.Add(new PaymentOrder { User = other, UserId = other.Id, OutTradeNo = "OTHER-ORDER", Description = "Other",
            Channel = channel, CouponId = _coupon.Id, AmountInFen = 7800, ExpiredAt = DateTime.UtcNow.AddDays(-1) });
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code));
        Assert.AreEqual(1, await _db.PaymentOrders.CountAsync());
        Assert.AreEqual(0, await _db.VirtualPaymentSnapshots.CountAsync());
        Assert.IsNull((await _db.Coupons.SingleAsync()).UsedByUserId);
    }

    [TestMethod]
    [DataRow("disabled-product")]
    [DataRow("negative-price")]
    [DataRow("missing-mapping")]
    [DataRow("wrong-price")]
    [DataRow("purchase-limit-reached")]
    [DataRow("disabled-coupon")]
    [DataRow("claimed-by-other")]
    public async Task InvalidCatalogAndCouponConditionsCannotLeavePartialReservations(string fault)
    {
        if (fault == "disabled-product") await _db.VipProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsEnabled, false));
        if (fault == "negative-price") await _db.VipProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.PriceInFen, -1));
        if (fault == "disabled-coupon") await _db.Coupons.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsEnabled, false));
        if (fault == "purchase-limit-reached")
        {
            await _db.VipProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.MaxPurchasesPerUser, 1));
            _db.Add(new PaymentOrder { UserId = _buyer.Id, VipProductId = _product.Id, OutTradeNo = "PRIOR-PAID", Description = "Prior", AmountInFen = 19800, Status = PaymentOrderStatus.Paid, Channel = PaymentChannel.WeChatVirtual, PaidAt = DateTime.UtcNow.AddMinutes(-5) });
        }
        if (fault == "claimed-by-other")
        {
            var other = new User { Id = Guid.NewGuid().ToString(), UserName = "other", DisplayName = "Other" };
            _db.Add(new UserClaimedCoupon { User = other, UserId = other.Id, CouponId = _coupon.Id });
        }
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService(mapping: fault != "missing-mapping", price: fault == "wrong-price" ? 19801 : 19800)
            .CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code));
        Assert.AreEqual(fault == "purchase-limit-reached" ? 1 : 0, await _db.PaymentOrders.CountAsync()); Assert.AreEqual(0, await _db.VirtualPaymentSnapshots.CountAsync());
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync()); Assert.AreEqual(0, await _db.Changes.CountAsync());
    }

    [TestMethod]
    public async Task ExplicitCouponWinsOverTheBestPreviouslyClaimedCoupon()
    {
        var best = new Coupon { Code = "OLDER130", AmountInFen = 13000, IsSingleUse = false, DistributionChannelId = _coupon.DistributionChannelId };
        _db.Add(new UserClaimedCoupon { UserId = _buyer.Id, Coupon = best, CouponId = best.Id });
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        var result = await CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code);
        Assert.AreEqual(7800, result.AmountInFen); Assert.AreEqual(_coupon.Code, result.AppliedCouponCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ZeroAmountCommitsRightsAndAccountingWithoutVirtualParameters(bool failAccounting)
    {
        await _db.Coupons.ExecuteUpdateAsync(s => s.SetProperty(c => c.AmountInFen, 25000));
        _db.Add(new UserClaimedCoupon { UserId = _buyer.Id, CouponId = _coupon.Id }); await _db.SaveChangesAsync();
        if (failAccounting) await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_checkout BEFORE INSERT ON Changes BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;");
        if (failAccounting)
        {
            await Assert.ThrowsExactlyAsync<DbUpdateException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code));
            _db.ChangeTracker.Clear(); await AssertEmptyPurchase();
            Assert.IsFalse((await _db.UserClaimedCoupons.SingleAsync()).IsUsed);
        }
        else
        {
            var result = await CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code);
            Assert.AreEqual(PaymentOrderStatus.Paid, result.Status); Assert.AreEqual(0, result.AmountInFen);
            Assert.AreEqual(19800, result.DiscountInFen); Assert.IsNull(result.PayParams);
            Assert.AreEqual(0, await _db.VirtualPaymentSnapshots.CountAsync()); Assert.AreEqual(1, await _db.VipMemberships.CountAsync());
            Assert.AreEqual(1, await _db.CouponUsages.CountAsync()); Assert.AreEqual(1, await _db.Changes.CountAsync());
            Assert.AreEqual(ChangeType.VipActivatedViaCoupon, (await _db.Changes.SingleAsync()).Type);
            Assert.AreEqual(_buyer.Id, (await _db.Coupons.SingleAsync()).UsedByUserId);
        }
    }

    [TestMethod]
    public async Task SnapshotInsertFailureRollsBackTheOrderAndCouponReservation()
    {
        await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_snapshot BEFORE INSERT ON VirtualPaymentSnapshots BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;");
        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code));
        _db.ChangeTracker.Clear(); await AssertEmptyPurchase();
        await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_snapshot;");
        Assert.IsNotNull((await CreateService().CreateAsync(_buyer.Id, _product.Id, "another-code", _coupon.Code)).PayParams);
    }

    [TestMethod]
    public async Task RepeatedSeparateRequestDoesNotExposeOrReplaceTheSamePayableNumber()
    {
        var service = CreateService(); var first = await service.CreateAsync(_buyer.Id, _product.Id, "first-code");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(_buyer.Id, _product.Id, "second-code"));
        Assert.AreEqual(first.OutTradeNo, (await _db.PaymentOrders.SingleAsync()).OutTradeNo);
        Assert.AreEqual(1, await _db.VirtualPaymentSnapshots.CountAsync());
    }

    [TestMethod]
    public async Task CallerOwnedTransactionIsRejectedBeforeConsumingLoginCode()
    {
        await using (await _db.Database.BeginTransactionAsync())
            await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login"));
        Assert.AreEqual(0, _handler.Calls); await AssertEmptyPurchase();
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login"));
        Assert.AreEqual(0, _handler.Calls); await AssertEmptyPurchase();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationBeforeReservationCannotLeavePayableData(bool duringLogin)
    {
        using var cancellation = new CancellationTokenSource();
        if (duringLogin) _handler.Hook = cancellation.CancelAsync;
        else await cancellation.CancelAsync();
        var token = cancellation.Token;
        await Assert.ThrowsAsync<OperationCanceledException>(() => CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login", cancellationToken: token));
        Assert.AreEqual(duringLogin ? 1 : 0, _handler.Calls); await AssertEmptyPurchase();
    }

    [TestMethod]
    public async Task SeparateConcurrentRequestsCannotReserveTwoPaymentsForTheSamePurchase()
    {
        var arrivals = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Hook = async () => { if (Interlocked.Increment(ref arrivals) == 2) gate.SetResult(); await gate.Task; };
        await using var first = new SqliteContext(_dbOptions);
        await using var second = new SqliteContext(_dbOptions);
        async Task<bool> Reserve(SqliteContext db)
        {
            try { await CreateService(db).CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code); return true; }
            catch (InvalidOperationException) { return false; }
            catch (System.Data.Common.DbException) { return false; }
        }
        var results = await Task.WhenAll(Reserve(first), Reserve(second));
        Assert.AreEqual(1, results.Count(r => r));
        Assert.AreEqual(1, await _db.PaymentOrders.CountAsync()); Assert.AreEqual(1, await _db.VirtualPaymentSnapshots.CountAsync());
        Assert.AreEqual(1, await _db.PaymentLogs.CountAsync()); Assert.AreEqual(0, await _db.Changes.CountAsync());
    }

    [TestMethod]
    public async Task SynchronizingCatalogBlocksNewOrdersAndDoesNotFallBackToManualMapping()
    {
        await Assert.ThrowsExactlyAsync<VirtualPaymentCheckoutException>(() => CreateService(goodsSync: true)
            .CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code));
        await AssertEmptyPurchase();
    }

    [TestMethod]
    public async Task PublishedDatabaseMappingSignsCouponPriceAndOldSnapshotSurvivesLaterEdits()
    {
        var product = await _db.VipProducts.SingleAsync();
        var row = new VirtualPaymentGoods
        {
            SourceProductId = product.Id, VipProductId = product.Id, AppId = "test-app", Environment = 1,
            OfferId = "offer", Fingerprint = VirtualPaymentGoodsCatalog.Fingerprint(product, "https://example.test/goods.png"),
            GoodsId = "published-db-item", Name = product.Name, PriceInFen = 19800, DurationDays = product.DurationDays,
            Remark = "Membership", PictureUrl = "https://example.test/goods.png", State = VirtualGoodsState.Published,
            PublishedAt = DateTime.UtcNow.AddMinutes(-11)
        };
        _db.Add(row); await _db.SaveChangesAsync();
        var service = CreateService(goodsSync: true);
        var result = await service.CreateAsync(_buyer.Id, product.Id, "fresh-login", _coupon.Code);
        Assert.AreEqual(7800, result.AmountInFen); Assert.AreEqual(12000, result.DiscountInFen);
        Assert.IsNotNull(result.PayParams);
        using var json = JsonDocument.Parse(result.PayParams.SignData);
        Assert.AreEqual("published-db-item", json.RootElement.GetProperty("productId").GetString());
        Assert.AreEqual(7800, json.RootElement.GetProperty("activitySellingPrice").GetInt32());
        var original = (await _db.VirtualPaymentSnapshots.SingleAsync()).SignData;
        product.PriceInFen = 20800; product.DurationDays = 1; await _db.SaveChangesAsync();
        Assert.AreEqual(original, (await _db.VirtualPaymentSnapshots.SingleAsync()).SignData);
        Assert.AreEqual(7800, (await _db.PaymentOrders.SingleAsync()).AmountInFen);
        Assert.AreEqual(19800, row.PriceInFen);
        Assert.AreEqual(row.Id, (await _db.VirtualPaymentSnapshots.SingleAsync()).VirtualPaymentGoodsId);
        Assert.AreEqual(0, await _db.CouponUsages.CountAsync()); Assert.AreEqual(0, await _db.VipMemberships.CountAsync());
        await using var transaction = await _db.Database.BeginTransactionAsync();
        var fulfillment = new PaymentFulfillmentService(_db, new CouponService(_db), new ChangeService(_db),
            NullLogger<PaymentFulfillmentService>.Instance);
        await fulfillment.CompleteAsync(await _db.PaymentOrders.SingleAsync(), "confirmed-platform-transaction");
        await transaction.CommitAsync();
        var membership = await _db.VipMemberships.SingleAsync();
        Assert.AreEqual(row.DurationDays, (membership.EndTime - membership.StartTime).TotalDays, 0.001);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(99)]
    public async Task UnsupportedAppleAmountRollsBackBeforeReservingOrderOrCoupon(int payable)
    {
        await _db.Coupons.ExecuteUpdateAsync(c => c.SetProperty(x => x.AmountInFen, 19800 - payable));
        var error = await Assert.ThrowsExactlyAsync<VirtualPaymentCheckoutException>(() =>
            CreateService(environment: 0).CreateAsync(_buyer.Id, _product.Id, "fresh-login", "VIRTUAL120", isAppleClient: true));
        Assert.Contains("at least 1 yuan", error.Message);
        Assert.AreEqual(1, _handler.Calls);
        await AssertEmptyPurchase();
    }

    [TestMethod]
    [DataRow(0, true, 0)]
    [DataRow(0, true, 1)]
    [DataRow(100, true, 0)]
    [DataRow(200, true, 0)]
    [DataRow(1, false, 0)]
    [DataRow(99, false, 0)]
    public async Task AppleMinimumDoesNotChangeFreeFulfillmentOrOtherClients(int payable, bool appleClient, int environment)
    {
        await _db.Coupons.ExecuteUpdateAsync(c => c.SetProperty(x => x.AmountInFen, 19800 - payable));
        var result = await CreateService(environment: environment).CreateAsync(_buyer.Id, _product.Id, "fresh-login", "VIRTUAL120", isAppleClient: appleClient);
        Assert.AreEqual(payable, result.AmountInFen);
        Assert.AreEqual(payable == 0 ? PaymentOrderStatus.Paid : PaymentOrderStatus.Pending, result.Status);
        Assert.AreEqual(payable == 0, result.PayParams == null);
        Assert.AreEqual(payable == 0 ? 1 : 0, await _db.VipMemberships.CountAsync());
        Assert.AreEqual(payable == 0 ? 1 : 0, await _db.CouponUsages.CountAsync());
        if (payable > 0)
            Assert.IsNull((await _db.VirtualPaymentSnapshots.SingleAsync()).Platform,
                "A client hint must not become a verified payment platform.");
    }

    [TestMethod]
    public async Task PaidAppleSandboxCheckoutIsRejectedBeforeReservingAnything()
    {
        var error = await Assert.ThrowsExactlyAsync<VirtualPaymentCheckoutException>(() =>
            CreateService(environment: 1).CreateAsync(_buyer.Id, _product.Id, "fresh-login", isAppleClient: true));
        Assert.Contains("live environment", error.Message);
        Assert.AreEqual(1, _handler.Calls);
        await AssertEmptyPurchase();
    }

    [TestMethod]
    public async Task ActiveSameProductAndCrossTierPurchasesAreAllowedAndStackFromLatestTargetEndTime()
    {
        var weekly = new VipProduct
        {
            Name = "Weekly Pass",
            Type = VipProductType.Category,
            TotalCategoryId = _product.TotalCategoryId,
            PriceInFen = 990,
            DurationDays = 9
        };
        _db.Add(weekly);
        var now = DateTime.UtcNow;
        var initialEnd = now.AddDays(4); // Bought 9 days, 5 days elapsed, 4 days remaining
        _db.Add(new VipMembership
        {
            UserId = _buyer.Id,
            VipProductId = weekly.Id,
            StartTime = now.AddDays(-5),
            EndTime = initialEnd
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // Buy 30-day tier while 9-day tier has 4 days remaining -> stacks to 34 days
        var first = await CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login");
        Assert.AreEqual(PaymentOrderStatus.Pending, first.Status);
        var firstOrder = await _db.PaymentOrders.SingleAsync(o => o.OutTradeNo == first.OutTradeNo);
        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            var fulfillment = new PaymentFulfillmentService(_db, new CouponService(_db), new ChangeService(_db),
                NullLogger<PaymentFulfillmentService>.Instance);
            await fulfillment.CompleteAsync(firstOrder, "tx-1");
            await tx.CommitAsync();
        }
        _db.ChangeTracker.Clear();
        var secondTierMembership = await _db.VipMemberships.SingleAsync(v => v.VipProductId == _product.Id);
        Assert.AreEqual(initialEnd.AddDays(30), secondTierMembership.EndTime);

        // Renew same 30-day tier while active -> stacks to 64 days
        var renewal = await CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login-2");
        Assert.AreEqual(PaymentOrderStatus.Pending, renewal.Status);
        var renewalOrder = await _db.PaymentOrders.SingleAsync(o => o.OutTradeNo == renewal.OutTradeNo);
        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            var fulfillment = new PaymentFulfillmentService(_db, new CouponService(_db), new ChangeService(_db),
                NullLogger<PaymentFulfillmentService>.Instance);
            await fulfillment.CompleteAsync(renewalOrder, "tx-2");
            await tx.CommitAsync();
        }
        _db.ChangeTracker.Clear();
        var renewed = await _db.VipMemberships.SingleAsync(v => v.VipProductId == _product.Id);
        Assert.AreEqual(initialEnd.AddDays(60), renewed.EndTime);
    }

    [TestMethod]
    [DataRow(PaymentChannel.WeChatJsApi, PaymentOrderStatus.Pending)]
    [DataRow(PaymentChannel.WeChatJsApi, PaymentOrderStatus.Failed)]
    [DataRow(PaymentChannel.WeChatVirtual, PaymentOrderStatus.Pending)]
    [DataRow(PaymentChannel.WeChatVirtual, PaymentOrderStatus.Failed)]
    public async Task PendingOrFailedOrderOnSiblingProductOfSameTargetBlocksCheckoutAcrossTiers(PaymentChannel channel, PaymentOrderStatus status)
    {
        var sibling = new VipProduct
        {
            Name = "Sibling Tier",
            Type = VipProductType.Category,
            TotalCategoryId = _product.TotalCategoryId,
            PriceInFen = 990,
            DurationDays = 7
        };
        var unrelated = new VipProduct
        {
            Name = "Other Course",
            Type = VipProductType.Category,
            TotalCategory = new TotalCategory { Title = "Music" },
            PriceInFen = 19800,
            DurationDays = 30
        };
        _db.AddRange(sibling, unrelated);
        _db.Add(new PaymentOrder
        {
            UserId = _buyer.Id,
            VipProductId = sibling.Id,
            Channel = channel,
            Status = status,
            OutTradeNo = "SIBLING-OPEN",
            Description = "Sibling",
            AmountInFen = 990,
            ExpiredAt = DateTime.UtcNow.AddMinutes(30)
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var ex = await Assert.ThrowsExactlyAsync<VirtualPaymentCheckoutException>(() =>
            CreateService().CreateAsync(_buyer.Id, _product.Id, "fresh-login"));
        Assert.AreEqual("The previous payment is not confirmed closed. Please check its status before purchasing again.", ex.Message);

        // Unrelated course is NOT blocked by pending order on History course
        var otherResult = await CreateService(extraProducts: new() { [unrelated.Id.ToString()] = new() { ProductId = "other", PriceInFen = 19800 } })
            .CreateAsync(_buyer.Id, unrelated.Id, "fresh-login-other");
        Assert.AreEqual(PaymentOrderStatus.Pending, otherResult.Status);
    }

    [TestMethod]
    public async Task PerUserPurchaseLimitEnforcesPaidOrdersAndAllowsOtherUsersOrRefundedOrders()
    {
        await _db.VipProducts.ExecuteUpdateAsync(s => s.SetProperty(p => p.MaxPurchasesPerUser, 2));
        await _db.Coupons.ExecuteUpdateAsync(s => s.SetProperty(c => c.AmountInFen, 19800).SetProperty(c => c.IsSingleUse, false));
        _db.ChangeTracker.Clear();

        // 1st purchase (free 0-yuan coupon order -> Paid) succeeds
        var first = await CreateService().CreateAsync(_buyer.Id, _product.Id, "code-1", _coupon.Code);
        Assert.AreEqual(PaymentOrderStatus.Paid, first.Status);
        // 2nd purchase succeeds (limit is 2)
        var second = await CreateService().CreateAsync(_buyer.Id, _product.Id, "code-2", _coupon.Code);
        Assert.AreEqual(PaymentOrderStatus.Paid, second.Status);
        // 3rd purchase blocked
        var blocked = await Assert.ThrowsExactlyAsync<VirtualPaymentCheckoutException>(() =>
            CreateService().CreateAsync(_buyer.Id, _product.Id, "code-3", _coupon.Code));
        Assert.AreEqual("You have reached the purchase limit for this product.", blocked.Message);

        // Another user is NOT affected by buyer's quota
        var other = new User { Id = Guid.NewGuid().ToString(), UserName = "other2", DisplayName = "Other 2", MiniProgramOpenId = "buyer-openid" };
        _db.Add(other);
        await _db.SaveChangesAsync();
        var otherOrder = await CreateService().CreateAsync(other.Id, _product.Id, "code-other", _coupon.Code);
        Assert.AreEqual(PaymentOrderStatus.Paid, otherOrder.Status);

        // If one of buyer's paid orders is refunded, buyer can purchase again
        await _db.PaymentOrders.Where(o => o.OutTradeNo == second.OutTradeNo)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, PaymentOrderStatus.Refunded));
        var afterRefund = await CreateService().CreateAsync(_buyer.Id, _product.Id, "code-4", _coupon.Code);
        Assert.AreEqual(PaymentOrderStatus.Paid, afterRefund.Status);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SiblingTierPendingVirtualOrderIsReconciledBeforeNewCheckout(bool siblingWasPaid)
    {
        var sibling = new VipProduct
        {
            Name = "Weekly Tier",
            Type = VipProductType.Category,
            TotalCategoryId = _product.TotalCategoryId,
            PriceInFen = 990,
            DurationDays = 7
        };
        _db.Add(sibling);
        await _db.SaveChangesAsync();

        var siblingOrder = new PaymentOrder
        {
            UserId = _buyer.Id,
            VipProductId = sibling.Id,
            Channel = PaymentChannel.WeChatVirtual,
            Status = PaymentOrderStatus.Pending,
            OutTradeNo = "SIBLING-RECON",
            Description = "Sibling",
            AmountInFen = 990,
            ExpiredAt = DateTime.UtcNow.AddMinutes(30)
        };
        _db.Add(siblingOrder);
        var settings = Options.Create(new AppSettings
        {
            AuthProvider = "Local", Local = new LocalSettings(), WeChatEnabled = true,
            OIDC = new OidcSettings { Authority = "", ClientId = "", ClientSecret = "", RolePropertyName = "", UserIdentityPropertyName = "", UserDisplayNamePropertyName = "", UsernamePropertyName = "", EmailPropertyName = "" },
            WeChat = new WeChatSettings { AppId = "test-app", AppSecret = "app-secret", VirtualPayment = new VirtualPaymentSettings
            { Enabled = true, Environment = 1, OfferId = "offer", SandboxAppKey = "sandbox-key", AppKey = "live-key",
                Products = new()
                {
                    [_product.Id.ToString()] = new() { ProductId = "course", PriceInFen = 19800 },
                    [sibling.Id.ToString()] = new() { ProductId = "weekly", PriceInFen = 990 }
                } } }
        });
        var paramService = new VirtualPaymentParameterService(settings);
        _buyer.SessionKey = "fresh-session";
        _db.Add(paramService.Capture(siblingOrder, _buyer));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var fakeQuery = new FixedStateQueryService(siblingOrder.Id, 990, siblingWasPaid ? VirtualPaymentOrderState.Delivered : VirtualPaymentOrderState.Closed);
        var tokenHandler = new TokenHttpHandler();
        var reconciliation = new VirtualPaymentReconciliationService(_db, fakeQuery,
            new VirtualPaymentAccessTokenService(settings, new HandlerFactory(tokenHandler), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())),
            new PaymentFulfillmentService(_db, new CouponService(_db), new ChangeService(_db), NullLogger<PaymentFulfillmentService>.Instance),
            settings, NullLogger<VirtualPaymentReconciliationService>.Instance);
        var checkout = new VirtualPaymentCheckoutService(_db, new CouponService(_db),
            new PaymentFulfillmentService(_db, new CouponService(_db), new ChangeService(_db), NullLogger<PaymentFulfillmentService>.Instance),
            paramService, settings, new LoginFactory(_handler), virtualPayments: reconciliation);

        if (siblingWasPaid)
        {
            // Recovering an already-paid sibling order must NOT accidentally open a second pay sheet in the same click.
            var ex = await Assert.ThrowsExactlyAsync<VirtualPaymentCheckoutException>(() => checkout.CreateAsync(_buyer.Id, _product.Id, "fresh-login"));
            Assert.AreEqual("A previous payment was just confirmed. Please check your membership status before purchasing again.", ex.Message);
            Assert.AreEqual(PaymentOrderStatus.Paid, (await _db.PaymentOrders.SingleAsync(o => o.Id == siblingOrder.Id)).Status);
            Assert.AreEqual(1, await _db.VipMemberships.CountAsync());
            // A subsequent intentional purchase now succeeds and stacks cleanly on top.
            var next = await checkout.CreateAsync(_buyer.Id, _product.Id, "fresh-login-2");
            Assert.AreEqual(PaymentOrderStatus.Pending, next.Status);
        }
        else
        {
            var created = await checkout.CreateAsync(_buyer.Id, _product.Id, "fresh-login");
            Assert.AreEqual(PaymentOrderStatus.Pending, created.Status);
            Assert.AreEqual(PaymentOrderStatus.Closed, (await _db.PaymentOrders.SingleAsync(o => o.Id == siblingOrder.Id)).Status);
        }
    }

    private VirtualPaymentCheckoutService CreateService(SqliteContext? db = null, int environment = 1, bool enabled = true,
        bool weChatEnabled = true, string secret = "app-secret", bool mapping = true, int price = 19800, bool goodsSync = false, Dictionary<string, VirtualPaymentProductSettings>? extraProducts = null)
    {
        db ??= _db;
        var settings = Options.Create(new AppSettings
        {
            AuthProvider = "Local", Local = new LocalSettings(), WeChatEnabled = weChatEnabled,
            OIDC = new OidcSettings { Authority = "", ClientId = "", ClientSecret = "", RolePropertyName = "", UserIdentityPropertyName = "", UserDisplayNamePropertyName = "", UsernamePropertyName = "", EmailPropertyName = "" },
            WeChat = new WeChatSettings { AppId = "test-app", AppSecret = secret, VirtualPayment = new VirtualPaymentSettings
            { Enabled = enabled, Environment = environment, OfferId = "offer", SandboxAppKey = "sandbox-key", AppKey = "live-key",
                GoodsSync = new() { Enabled = goodsSync, PictureUrl = "https://example.test/goods.png" },
                Products = BuildProducts(mapping, price, extraProducts) } }
        });
        return new VirtualPaymentCheckoutService(db, new CouponService(db),
            new PaymentFulfillmentService(db, new CouponService(db), new ChangeService(db), NullLogger<PaymentFulfillmentService>.Instance),
            new VirtualPaymentParameterService(settings), settings, new LoginFactory(_handler));
    }

    private async Task AssertEmptyPurchase()
    {
        Assert.AreEqual(0, await _db.PaymentOrders.CountAsync()); Assert.AreEqual(0, await _db.VirtualPaymentSnapshots.CountAsync());
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync()); Assert.AreEqual(0, await _db.VipMemberships.CountAsync());
        Assert.AreEqual(0, await _db.CouponUsages.CountAsync()); Assert.AreEqual(0, await _db.Changes.CountAsync());
        Assert.IsNull((await _db.Coupons.SingleAsync()).UsedByUserId);
    }

    private Dictionary<string, VirtualPaymentProductSettings> BuildProducts(bool mapping, int price, Dictionary<string, VirtualPaymentProductSettings>? extraProducts)
    {
        var products = mapping ? new Dictionary<string, VirtualPaymentProductSettings> { [_product.Id.ToString()] = new() { ProductId = "course", PriceInFen = price } } : new Dictionary<string, VirtualPaymentProductSettings>();
        if (extraProducts != null)
            foreach (var kv in extraProducts) products[kv.Key] = kv.Value;
        return products;
    }

    private sealed class FixedStateQueryService(Guid orderId, int amountInFen, VirtualPaymentOrderState state) : IVirtualPaymentQueryService
    {
        public Task<VirtualPaymentQueryResult> QueryAsync(PaymentOrder order, VirtualPaymentSnapshot snapshot, string accessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VirtualPaymentQueryResult(state, "platform-state", null, orderId, amountInFen));
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class TokenHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { access_token = "tok", expires_in = 7200 })) });
    }

    private static string Sign(string data, string key) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data)));
    private sealed class LoginFactory(LoginHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class LoginHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Uri? Url { get; private set; }
        public string? Fault { get; set; }
        public Func<Task>? Hook { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; Url = request.RequestUri;
            if (Hook != null) await Hook();
            if (Fault == "network") throw new HttpRequestException("sensitive " + request.RequestUri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Fault == "malformed" ? "sensitive" :
                JsonSerializer.Serialize(new { errcode = Fault == "platform" ? 40029 : 0, errmsg = "sensitive",
                    openid = Fault == "openid" ? "another-openid" : "buyer-openid", session_key = Fault == "missing-session" ? "" : "fresh-session" })) };
        }
    }
}
