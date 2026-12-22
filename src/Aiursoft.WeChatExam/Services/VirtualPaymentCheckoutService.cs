using System.Data;
using System.Text.Json;
using Aiursoft.Scanner.Abstractions;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SKIT.FlurlHttpClient;
using SKIT.FlurlHttpClient.Wechat.Api;
using SKIT.FlurlHttpClient.Wechat.Api.Models;

namespace Aiursoft.WeChatExam.Services;

/// <summary>
/// Reserves a virtual purchase, reconciling ordinary and same-target reservations
/// through their original service first. No gateway charge or virtual-order resume.
/// Nothing payable escapes before the order and immutable snapshot commit.
/// </summary>
public class VirtualPaymentCheckoutService(WeChatExamDbContext db, ICouponService coupons,
    PaymentFulfillmentService fulfillment, VirtualPaymentParameterService parameters,
    IOptions<AppSettings> options, IHttpClientFactory httpClientFactory, IWeChatPayService? legacyPayments = null,
    VirtualPaymentReconciliationService? virtualPayments = null) : IScopedDependency
{
    public async Task<VirtualPaymentCheckoutResult> CreateAsync(string userId, Guid productId, string loginCode,
        string? couponCode = null, CancellationToken cancellationToken = default, bool isAppleClient = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = options.Value.WeChat;
        if (!options.Value.WeChatEnabled || !settings.VirtualPayment.Enabled)
            throw new VirtualPaymentCheckoutException("Virtual payment is not enabled.");
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction != null || System.Transactions.Transaction.Current != null)
            throw new InvalidOperationException("Virtual checkout requires its own relational transaction.");
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(loginCode) || loginCode.Length > 512 ||
            string.IsNullOrWhiteSpace(settings.AppId) || string.IsNullOrWhiteSpace(settings.AppSecret))
            throw new VirtualPaymentCheckoutException("Please sign in again before paying.");
        var buyer = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (buyer == null || string.IsNullOrWhiteSpace(buyer.MiniProgramOpenId))
            throw new VirtualPaymentCheckoutException("Please sign in again before paying.");

        // A JWT or a historical stored session_key is not a fresh payment session.
        // Refresh outside database locks; never persist or return this session_key.
        using (var client = new SessionClient(new WechatApiClientOptions
               { AppId = settings.AppId, AppSecret = settings.AppSecret },
                   httpClientFactory.CreateClient(nameof(VirtualPaymentCheckoutService))))
        {
            SnsJsCode2SessionResponse response;
            try { response = await client.ExecuteSnsJsCode2SessionAsync(new SnsJsCode2SessionRequest { JsCode = loginCode }, cancellationToken); }
            catch (CommonException) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
            catch (CommonException) { throw new VirtualPaymentCheckoutException("Payment login could not be verified. Please sign in again."); }
            if (!response.IsSuccessful() || response.OpenId != buyer.MiniProgramOpenId || string.IsNullOrWhiteSpace(response.SessionKey))
                throw new VirtualPaymentCheckoutException("Payment login could not be verified. Please sign in again.");
            buyer.SessionKey = response.SessionKey;
        }

        // Reconcile old reservations on this product or any sibling tier/bundle sharing
        // an overlapping course/institution target before entering our transaction.
        // A later rejection must not roll back a recovered payment or closure.
        var target = await db.VipProducts.AsNoTracking()
            .Include(p => p.BundleCategories)
            .Include(p => p.BundleInstitutions)
            .AsSplitQuery()
            .SingleOrDefaultAsync(p => p.Id == productId, cancellationToken);
        var targetProductIds = new List<Guid> { productId };
        if (target != null && target.HasValidTarget())
        {
            var candidates = await db.VipProducts.AsNoTracking()
                .Include(p => p.BundleCategories)
                .Include(p => p.BundleInstitutions)
                .AsSplitQuery()
                .Where(p => p.Id == productId ||
                            p.Type == VipProductType.Category ||
                            p.Type == VipProductType.Institution ||
                            p.Type == VipProductType.Bundle)
                .ToListAsync(cancellationToken);
            targetProductIds = candidates
                .Where(p => p.Id == productId || p.OverlapsWith(target))
                .Select(p => p.Id)
                .Distinct()
                .ToList();
        }

        var reconciledToPaid = false;
        if (legacyPayments != null)
        {
            var legacyPendingOrders = await db.PaymentOrders.AsNoTracking()
                .Where(o => o.UserId == userId && o.VipProductId.HasValue &&
                            targetProductIds.Contains(o.VipProductId.Value) &&
                            o.Channel == PaymentChannel.WeChatJsApi &&
                            (o.Status == PaymentOrderStatus.Pending || o.Status == PaymentOrderStatus.Failed))
                .Select(o => new { o.Id, VipProductId = o.VipProductId!.Value })
                .ToListAsync(cancellationToken);
            var legacyPendingProductIds = legacyPendingOrders.Select(o => o.VipProductId).Distinct().ToList();
            if (!legacyPendingProductIds.Contains(productId))
                legacyPendingProductIds.Insert(0, productId);
            foreach (var legacyProductId in legacyPendingProductIds)
                await legacyPayments.ReconcilePreviousOrdersAsync(userId, legacyProductId);
            if (legacyPendingOrders.Count > 0)
            {
                var legacyIds = legacyPendingOrders.Select(o => o.Id).ToList();
                reconciledToPaid = await db.PaymentOrders.AsNoTracking()
                    .AnyAsync(o => legacyIds.Contains(o.Id) && o.Status == PaymentOrderStatus.Paid, cancellationToken);
            }
        }
        if (virtualPayments != null)
        {
            // Re-entry, a cancelled dialog and a lost response can all leave a
            // local reservation after WeChat has already closed the attempt.
            // Commit that verified result before attempting a fresh checkout.
            var previous = await db.PaymentOrders.AsNoTracking().Where(o => o.UserId == userId &&
                    o.VipProductId.HasValue && targetProductIds.Contains(o.VipProductId.Value) &&
                    o.Channel == PaymentChannel.WeChatVirtual &&
                    (o.Status == PaymentOrderStatus.Pending || o.Status == PaymentOrderStatus.Failed))
                .OrderBy(o => o.CreatedAt).Select(o => o.OutTradeNo).ToListAsync(cancellationToken);
            foreach (var oldNumber in previous)
            {
                var reconciled = await virtualPayments.ReconcileAsync(oldNumber, userId, cancellationToken);
                if (reconciled?.Status == PaymentOrderStatus.Paid)
                    reconciledToPaid = true;
            }
        }
        if (reconciledToPaid)
            throw new VirtualPaymentCheckoutException("A previous payment was just confirmed. Please check your membership status before purchasing again.");
        cancellationToken.ThrowIfCancellationRequested();

        // Stable across EF execution-strategy retries, including an uncertain commit.
        var id = Guid.NewGuid();
        var number = $"WCV{DateTime.UtcNow:yyyyMMddHHmmss}{id:N}"[..32];
        var retrying = false;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (retrying) db.ChangeTracker.Clear();
            retrying = true;
            await using var transaction = await db.Database.BeginTransactionAsync(db.Database.IsSqlite()
                ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, cancellationToken);
            // Same cross-process buyer -> coupon -> order lock ordering as old checkout.
            if (await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u =>
                    u.SetProperty(x => x.ConcurrencyStamp, x => x.ConcurrencyStamp), cancellationToken) != 1 ||
                !await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.MiniProgramOpenId == buyer.MiniProgramOpenId, cancellationToken))
                throw new VirtualPaymentCheckoutException("The payment identity changed. Please sign in again.");

            var saved = await db.PaymentOrders.Include(o => o.Coupon).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
            if (saved != null)
            {
                // Only OUR same execution-strategy attempt can reach this path.
                // Never reuse another request's WeChat order number here.
                var oldSnapshot = await db.VirtualPaymentSnapshots.SingleOrDefaultAsync(s => s.PaymentOrderId == id, cancellationToken);
                var retried = ToResult(saved, saved.Status == PaymentOrderStatus.Paid
                    ? null : parameters.Prepare(saved, buyer, oldSnapshot ?? throw new InvalidOperationException("The saved purchase is incomplete.")));
                await transaction.CommitAsync(cancellationToken);
                return retried;
            }

            // Serialize a new virtual reservation with commercial edits. Existing
            // reservations continue to use their immutable price/goods snapshot.
            await db.VipProducts.Where(p => p.Id == productId).ExecuteUpdateAsync(s =>
                s.SetProperty(p => p.PriceInFen, p => p.PriceInFen), cancellationToken);
            var product = await db.VipProducts
                .Include(p => p.TotalCategory)
                .Include(p => p.Institution)
                .Include(p => p.BundleCategories).ThenInclude(bc => bc.TotalCategory)
                .Include(p => p.BundleInstitutions).ThenInclude(bi => bi.Institution)
                .AsSplitQuery()
                .SingleOrDefaultAsync(p => p.Id == productId, cancellationToken);
            if (product is not { IsEnabled: true, PriceInFen: >= 0, DurationDays: > 0 } || !product.HasValidTarget())
                throw new VirtualPaymentCheckoutException("The requested VIP product is unavailable.");
            var now = DateTime.UtcNow;
            // Local expiration, Failed and another gateway are NOT proof of closure.
            // Block concurrent unpaid orders across all tiers and bundles overlapping the same
            // course/institution target so switching tiers cannot open a second payable reservation.
            var unclosedOrders = await db.PaymentOrders.AsNoTracking()
                .Include(o => o.VipProduct!).ThenInclude(p => p.BundleCategories)
                .Include(o => o.VipProduct!).ThenInclude(p => p.BundleInstitutions)
                .AsSplitQuery()
                .Where(o => o.UserId == userId &&
                            (o.Status == PaymentOrderStatus.Pending || o.Status == PaymentOrderStatus.Failed))
                .ToListAsync(cancellationToken);
            var hasUnclosedSameTargetOrder = unclosedOrders.Any(o =>
                o.VipProductId == productId ||
                o.VipProduct != null && o.VipProduct.OverlapsWith(product));
            if (hasUnclosedSameTargetOrder)
                throw new VirtualPaymentCheckoutException("The previous payment is not confirmed closed. Please check its status before purchasing again.");

            if (product.MaxPurchasesPerUser.HasValue)
            {
                var completedPurchases = await db.PaymentOrders.CountAsync(o =>
                    o.UserId == userId && o.VipProductId == productId &&
                    o.Status == PaymentOrderStatus.Paid, cancellationToken);
                if (completedPurchases >= product.MaxPurchasesPerUser.Value)
                    throw new VirtualPaymentCheckoutException("You have reached the purchase limit for this product.");
            }

            Coupon? coupon;
            if (!string.IsNullOrWhiteSpace(couponCode))
            {
                var validation = await coupons.ValidateCouponAsync(couponCode, productId, userId);
                if (!validation.IsValid) throw new VirtualPaymentCheckoutException(validation.ErrorMessage ?? "Invalid coupon.");
                coupon = validation.Coupon;
            }
            else coupon = await coupons.GetBestApplicableCouponAsync(userId, productId);
            if (coupon != null)
            {
                var lockedCouponId = coupon.Id;
                await db.Coupons.Where(c => c.Id == lockedCouponId).ExecuteUpdateAsync(c => c.SetProperty(x => x.IsEnabled, x => x.IsEnabled), cancellationToken);
                await db.Entry(coupon).ReloadAsync(cancellationToken);
                foreach (var targetEntry in db.ChangeTracker.Entries<CouponVipProduct>().Where(e => e.Entity.CouponId == lockedCouponId).ToList())
                {
                    targetEntry.State = EntityState.Detached;
                }
                coupon.TargetVipProducts.Clear();
                await db.Entry(coupon).Collection(c => c.TargetVipProducts).LoadAsync(cancellationToken);
                if (coupon.IsSingleUse && await db.PaymentOrders.AnyAsync(o => o.CouponId == lockedCouponId &&
                        (o.Status == PaymentOrderStatus.Pending || o.Status == PaymentOrderStatus.Failed), cancellationToken))
                    throw new VirtualPaymentCheckoutException("This coupon is reserved by another pending payment.");
                var validation = await coupons.ValidateCouponAsync(coupon.Code, productId, userId);
                if (!validation.IsValid) throw new VirtualPaymentCheckoutException(validation.ErrorMessage ?? "Invalid coupon.");
                coupon = validation.Coupon ?? coupon;
                if (coupon.GetConfiguredDiscountInFen(product) is not >= 0) throw new VirtualPaymentCheckoutException("Invalid coupon amount.");
            }
            var discount = coupon == null ? 0 : coupon.ResolveDiscountInFen(product);
            var payable = product.PriceInFen - discount;
            // Snapshot single-tier direct referral reward immutably at order creation.
            // Zero-yuan fully discounted orders and self-referrals never accrue cash rewards.
            var referralReward = payable > 0 &&
                coupon is { UseProductReferralRules: true, DistributionChannel: { IsSelfService: true, OwnerUserId: var ownerId } } &&
                !string.Equals(ownerId, userId, StringComparison.Ordinal)
                ? coupon.ResolveReferralRewardInFen(product)
                : 0;
            // Apple supports live payments of at least 1 yuan. Reject an
            // unsupported positive amount before persisting any reservation;
            // otherwise the rejected native attempt could strand its coupon.
            // A fully discounted order still uses atomic local fulfillment.
            // The hint never selects credentials, confirms money or grants access.
            if (isAppleClient && payable > 0)
            {
                if (settings.VirtualPayment.Environment != 0)
                    throw new VirtualPaymentCheckoutException("Apple payments require the live environment.");
                if (payable < 100)
                    throw new VirtualPaymentCheckoutException("Apple payments require at least 1 yuan. Use a different coupon.");
            }
            var order = new PaymentOrder
            {
                Id = id, OutTradeNo = number, UserId = userId, VipProductId = productId, Channel = PaymentChannel.WeChatVirtual,
                CouponId = coupon?.Id, Coupon = coupon, DiscountInFen = discount, ReferralRewardInFen = referralReward, AmountInFen = payable,
                Description = product.BuildOrderDescription(),
                ExpiredAt = now.AddMinutes(30)
            };
            db.PaymentOrders.Add(order);
            db.PaymentLogs.Add(new PaymentLog { PaymentOrderId = id, EventType = "Created", RawData = JsonSerializer.Serialize(new { number, productId, order.AmountInFen, discount }) });
            VirtualPaymentParameters? pay = null;
            if (order.AmountInFen == 0)
            {
                // A fully discounted purchase never calls requestVirtualPayment.
                // Coupon, entitlement and accounting still commit atomically.
                order.PrepayId = "FREE_ORDER";
                await fulfillment.CompleteAsync(order, null);
            }
            else
            {
                var synchronized = options.Value.WeChat.VirtualPayment.GoodsSync.Enabled
                    ? await new VirtualPaymentGoodsCatalog(db, options).ResolveAsync(product, cancellationToken) : null;
                var snapshot = parameters.Capture(order, buyer, synchronized);
                db.VirtualPaymentSnapshots.Add(snapshot);
                pay = parameters.Prepare(order, buyer, snapshot);
            }
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ToResult(order, pay);
        });
    }

    private static VirtualPaymentCheckoutResult ToResult(PaymentOrder order, VirtualPaymentParameters? pay) =>
        new(order.OutTradeNo, order.Status, order.AmountInFen, order.DiscountInFen, order.Coupon?.Code.Trim(), pay);

    private sealed class SessionClient(WechatApiClientOptions settings, HttpClient httpClient) : WechatApiClient(settings, httpClient);
}

public sealed record VirtualPaymentCheckoutResult(string OutTradeNo, PaymentOrderStatus Status, int AmountInFen,
    int DiscountInFen, string? AppliedCouponCode, VirtualPaymentParameters? PayParams);

// Deliberate, safe business feedback; infrastructure exceptions remain private.
public sealed class VirtualPaymentCheckoutException(string message) : InvalidOperationException(message);
