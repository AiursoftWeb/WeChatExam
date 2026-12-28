using System.Net;
using System.Text.Json;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.WeChatExam.Tests.ServiceTests;

[TestClass]
public class VirtualPaymentExpiredOrderClosureTests
{
    private SqliteContext _db = null!;
    private DbContextOptions<SqliteContext> _dbOptions = null!;
    private MemoryCache _cache = null!;
    private StubHttpHandler _http = null!;
    private VirtualPaymentAccessTokenService _tokens = null!;
    private IOptions<AppSettings> _settings = null!;
    private User _buyer = null!;
    private VipProduct _product = null!;
    private Coupon _coupon = null!;
    private PaymentOrder _order = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _dbOptions = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite($"Data Source=virtual-expired-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Default Timeout=10").Options;
        _db = new SqliteContext(_dbOptions);
        await _db.Database.OpenConnectionAsync();
        await _db.Database.EnsureCreatedAsync();
        _cache = new MemoryCache(new MemoryCacheOptions());
        _http = new StubHttpHandler();

        _buyer = new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "buyer",
            DisplayName = "Buyer",
            MiniProgramOpenId = "buyer-openid",
            SessionKey = "synthetic-session"
        };
        _product = new VipProduct
        {
            Name = "Course",
            TotalCategory = new TotalCategory { Title = "History" },
            PriceInFen = 19800,
            DurationDays = 30
        };
        _coupon = new Coupon
        {
            Code = "SINGLE130",
            AmountInFen = 13000,
            IsSingleUse = true,
            DistributionChannel = new DistributionChannel { Id = Guid.NewGuid(), AgencyName = "Agency" }
        };
        _order = new PaymentOrder
        {
            OutTradeNo = "WCV-EXPIRED-UNCREATED",
            User = _buyer,
            UserId = _buyer.Id,
            VipProduct = _product,
            Coupon = _coupon,
            DiscountInFen = 13000,
            AmountInFen = 6800,
            Description = "Reserved",
            Channel = PaymentChannel.WeChatVirtual,
            ExpiredAt = DateTime.UtcNow.AddMinutes(30)
        };
        _db.AddRange(_order, new UserClaimedCoupon { UserId = _buyer.Id, CouponId = _coupon.Id });
        await _db.SaveChangesAsync();

        _settings = Options.Create(new AppSettings
        {
            AuthProvider = "Local",
            Local = new LocalSettings(),
            OIDC = new OidcSettings
            {
                Authority = "",
                ClientId = "",
                ClientSecret = "",
                RolePropertyName = "",
                UserIdentityPropertyName = "",
                UserDisplayNamePropertyName = "",
                UsernamePropertyName = "",
                EmailPropertyName = ""
            },
            WeChatEnabled = true,
            WeChat = new WeChatSettings
            {
                AppId = "test-app",
                AppSecret = "app-secret",
                VirtualPayment = new VirtualPaymentSettings
                {
                    Enabled = true,
                    Environment = 1,
                    OfferId = "offer",
                    SandboxAppKey = "synthetic-key",
                    AppKey = "synthetic-live-key",
                    Products = new Dictionary<string, VirtualPaymentProductSettings>
                    {
                        [_product.Id.ToString()] = new() { ProductId = "course", PriceInFen = 19800 }
                    }
                }
            }
        });
        _db.VirtualPaymentSnapshots.Add(new VirtualPaymentParameterService(_settings).Capture(_order, _buyer));
        _buyer.SessionKey = null;
        // Simulate the local 30-minute signing window having elapsed after checkout.
        await _db.SaveChangesAsync();
        await _db.PaymentOrders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ExpiredAt, DateTime.UtcNow.AddMinutes(-31)));
        await _db.SaveChangesAsync();

        _tokens = new VirtualPaymentAccessTokenService(_settings, new StubFactory(_http), _cache);
        _db.ChangeTracker.Clear();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _db.DisposeAsync();
        _cache.Dispose();
        _http.Dispose();
        _tokens.Dispose();
    }

    [TestMethod]
    [DataRow(PaymentOrderStatus.Pending)]
    [DataRow(PaymentOrderStatus.Failed)]
    public async Task ExpiredUncreatedOrderWithGateway268490002ClosesAndIsIdempotent(PaymentOrderStatus status)
    {
        await _db.PaymentOrders.ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status));
        var query = new ThrowingQuery(268490002);
        var service = CreateReconciliation(_db, query);

        var result = await service.ReconcileAsync(_order.OutTradeNo, _order.UserId);
        Assert.IsNotNull(result);
        Assert.AreEqual(PaymentOrderStatus.Closed, result.Status);
        Assert.IsNull(result.PaidAt);
        Assert.IsNull(result.WechatTransactionId);

        // Second reconciliation is idempotent and does not hit gateway again.
        var again = await service.ReconcileAsync(_order.OutTradeNo, _order.UserId);
        Assert.AreEqual(PaymentOrderStatus.Closed, again!.Status);
        Assert.AreEqual(1, query.Calls);

        var log = await _db.PaymentLogs.SingleAsync();
        Assert.AreEqual("VirtualPaymentClosed", log.EventType);
        Assert.Contains("ExpiredOrderNotFoundAtGateway", log.RawData!);
        Assert.Contains("268490002", log.RawData!);

        // No VIP granted, no accounting change, coupon reservation released without consuming it.
        Assert.AreEqual(0, await _db.VipMemberships.CountAsync());
        Assert.AreEqual(0, await _db.CouponUsages.CountAsync());
        Assert.AreEqual(0, await _db.Changes.CountAsync());
        Assert.IsNull((await _db.Coupons.SingleAsync()).UsedByUserId);
        Assert.IsFalse((await _db.UserClaimedCoupons.SingleAsync()).IsUsed);
    }

    [TestMethod]
    public async Task UnexpiredOrderWithGateway268490002RemainsPending()
    {
        // Protects against brief iOS post-payment sync lag and in-flight dialogs.
        await _db.PaymentOrders.ExecuteUpdateAsync(s =>
            s.SetProperty(o => o.ExpiredAt, DateTime.UtcNow.AddMinutes(10)));
        var query = new ThrowingQuery(268490002);
        var result = await CreateReconciliation(_db, query).ReconcileAsync(_order.OutTradeNo, _order.UserId);

        Assert.AreEqual(PaymentOrderStatus.Pending, result!.Status);
        Assert.AreEqual(1, query.Calls);
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync());
        Assert.AreEqual(0, await _db.VipMemberships.CountAsync());
    }

    [TestMethod]
    [DataRow(50000, 1)]
    [DataRow(268490011, 1)]
    [DataRow(-1, 1)]
    [DataRow(40001, 2)]
    public async Task ExpiredOrderWithOtherGatewayErrorCodesRemainsPending(int errorCode, int expectedCalls)
    {
        var query = new ThrowingQuery(errorCode);
        var result = await CreateReconciliation(_db, query).ReconcileAsync(_order.OutTradeNo, _order.UserId);

        Assert.AreEqual(PaymentOrderStatus.Pending, result!.Status);
        Assert.AreEqual(expectedCalls, query.Calls);
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync());
    }

    [TestMethod]
    public async Task ExpiredOrderWithRecordedPlatformOrderIdDoesNotCloseOn268490002()
    {
        await _db.VirtualPaymentSnapshots.ExecuteUpdateAsync(s =>
            s.SetProperty(p => p.PlatformOrderId, "VPO-EXISTING-123"));
        var query = new ThrowingQuery(268490002);
        var result = await CreateReconciliation(_db, query).ReconcileAsync(_order.OutTradeNo, _order.UserId);

        Assert.AreEqual(PaymentOrderStatus.Pending, result!.Status);
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync());
    }

    [TestMethod]
    public async Task ConcurrentPlatformOrderRecordedDuringQueryPreventsClosure()
    {
        var query = new ThrowingQuery(268490002)
        {
            Hook = async () =>
            {
                await using var other = new SqliteContext(_dbOptions);
                await other.VirtualPaymentSnapshots.ExecuteUpdateAsync(s =>
                    s.SetProperty(p => p.PlatformOrderId, "VPO-LATE-ARRIVAL"));
            }
        };
        var result = await CreateReconciliation(_db, query).ReconcileAsync(_order.OutTradeNo, _order.UserId);

        Assert.AreEqual(PaymentOrderStatus.Pending, result!.Status);
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync());
    }

    [TestMethod]
    public async Task ConcurrentPaymentWinsOverExpiredOrderNotFound()
    {
        var query = new ThrowingQuery(268490002)
        {
            Hook = async () =>
            {
                await using var other = new SqliteContext(_dbOptions);
                var paidQuery = new FixedPaidQuery(_order.Id, _order.AmountInFen);
                await CreateReconciliation(other, paidQuery).ReconcileAsync(_order.OutTradeNo, _order.UserId);
            }
        };
        var result = await CreateReconciliation(_db, query).ReconcileAsync(_order.OutTradeNo, _order.UserId);

        Assert.AreEqual(PaymentOrderStatus.Paid, result!.Status);
        Assert.AreEqual(1, await _db.VipMemberships.CountAsync());
        Assert.AreEqual(0, await _db.PaymentLogs.CountAsync(l => l.EventType == "VirtualPaymentClosed"));
    }

    [TestMethod]
    public async Task CheckoutAutomaticallyUnblocksAfterReconcilingExpiredUncreatedOrder()
    {
        var reconciliation = CreateReconciliation(_db, new ThrowingQuery(268490002));
        var checkout = new VirtualPaymentCheckoutService(
            _db,
            new CouponService(_db),
            new PaymentFulfillmentService(_db, new CouponService(_db), new ChangeService(_db), NullLogger<PaymentFulfillmentService>.Instance),
            new VirtualPaymentParameterService(_settings),
            _settings,
            new StubFactory(_http),
            virtualPayments: reconciliation);

        var next = await checkout.CreateAsync(_buyer.Id, _product.Id, "fresh-login", _coupon.Code);

        Assert.AreEqual(PaymentOrderStatus.Pending, next.Status);
        Assert.AreNotEqual(_order.OutTradeNo, next.OutTradeNo);
        Assert.AreEqual(6800, next.AmountInFen);
        Assert.AreEqual(_coupon.Code, next.AppliedCouponCode);

        _db.ChangeTracker.Clear();
        var oldOrder = await _db.PaymentOrders.SingleAsync(o => o.Id == _order.Id);
        Assert.AreEqual(PaymentOrderStatus.Closed, oldOrder.Status);
    }

    [TestMethod]
    public async Task UserCancelClosesUnexpiredOrderNotFoundAtGatewayImmediately()
    {
        await _db.PaymentOrders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ExpiredAt, DateTime.UtcNow.AddMinutes(30)));
        _db.ChangeTracker.Clear();

        var reconciliation = CreateReconciliation(_db, new ThrowingQuery(268490002));
        var canceled = await reconciliation.CancelAsync(_order.OutTradeNo, _buyer.Id);

        Assert.IsNotNull(canceled);
        Assert.AreEqual(PaymentOrderStatus.Closed, canceled.Status);
        Assert.IsTrue(await _db.PaymentLogs.AnyAsync(l => l.PaymentOrderId == _order.Id && l.EventType == "VirtualPaymentCanceledByUser"));
    }

    [TestMethod]
    public async Task UserCancelClosesUnexpiredCreatedUnpaidOrderImmediately()
    {
        await _db.PaymentOrders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ExpiredAt, DateTime.UtcNow.AddMinutes(30)));
        _db.ChangeTracker.Clear();

        var reconciliation = CreateReconciliation(_db, new FixedStateQuery(VirtualPaymentOrderState.Created, _order.Id, _order.AmountInFen));
        var canceled = await reconciliation.CancelAsync(_order.OutTradeNo, _buyer.Id);

        Assert.IsNotNull(canceled);
        Assert.AreEqual(PaymentOrderStatus.Closed, canceled.Status);
    }

    [TestMethod]
    public async Task UserCancelSettlesPaidOrderInsteadOfClosing()
    {
        await _db.PaymentOrders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ExpiredAt, DateTime.UtcNow.AddMinutes(30)));
        _db.ChangeTracker.Clear();

        var reconciliation = CreateReconciliation(_db, new FixedPaidQuery(_order.Id, _order.AmountInFen));
        var settled = await reconciliation.CancelAsync(_order.OutTradeNo, _buyer.Id);

        Assert.IsNotNull(settled);
        Assert.AreEqual(PaymentOrderStatus.Paid, settled.Status);
        Assert.IsTrue(await _db.VipMemberships.AnyAsync(m => m.UserId == _buyer.Id && m.VipProductId == _product.Id));
    }

    [TestMethod]
    public async Task CloseExpiredVirtualOrdersJobClosesExpiredUncreatedOrderAutomatically()
    {
        var reconciliation = CreateReconciliation(_db, new ThrowingQuery(268490002));
        var job = new Services.BackgroundJobs.CloseExpiredVirtualOrdersJob(
            _db, reconciliation, _settings, NullLogger<Services.BackgroundJobs.CloseExpiredVirtualOrdersJob>.Instance);

        await job.ExecuteAsync();

        _db.ChangeTracker.Clear();
        var updated = await _db.PaymentOrders.SingleAsync(o => o.Id == _order.Id);
        Assert.AreEqual(PaymentOrderStatus.Closed, updated.Status);
    }

    private sealed class FixedStateQuery(VirtualPaymentOrderState state, Guid orderId, int amountInFen) : IVirtualPaymentQueryService
    {
        public Task<VirtualPaymentQueryResult> QueryAsync(PaymentOrder order, VirtualPaymentSnapshot snapshot,
            string accessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VirtualPaymentQueryResult(state, "VPO-UNPAID-123", null, orderId, amountInFen));
    }

    private VirtualPaymentReconciliationService CreateReconciliation(SqliteContext db, IVirtualPaymentQueryService query) =>
        new(db, query, _tokens,
            new PaymentFulfillmentService(db, new CouponService(db), new ChangeService(db), NullLogger<PaymentFulfillmentService>.Instance),
            _settings, NullLogger<VirtualPaymentReconciliationService>.Instance);

    private sealed class ThrowingQuery(int errorCode) : IVirtualPaymentQueryService
    {
        public int Calls { get; private set; }
        public Func<Task>? Hook { get; set; }

        public async Task<VirtualPaymentQueryResult> QueryAsync(PaymentOrder order, VirtualPaymentSnapshot snapshot,
            string accessToken, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Hook != null) await Hook();
            throw new VirtualPaymentGatewayException(errorCode);
        }
    }

    private sealed class FixedPaidQuery(Guid orderId, int amountInFen) : IVirtualPaymentQueryService
    {
        public Task<VirtualPaymentQueryResult> QueryAsync(PaymentOrder order, VirtualPaymentSnapshot snapshot,
            string accessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VirtualPaymentQueryResult(
                VirtualPaymentOrderState.PaidAwaitingDelivery,
                "VPO-PAID-123",
                null,
                orderId,
                amountInFen));
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = path.Contains("jscode2session", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new { errcode = 0, openid = "buyer-openid", session_key = "fresh-session" })
                : JsonSerializer.Serialize(new { access_token = "tok-1", expires_in = 7200 });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
