using Aiursoft.WeChatExam.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Services;

public class DistributionChannelService(WeChatExamDbContext context) : IDistributionChannelService
{
    // Base32 characters for generating readable short codes (excludes confusing chars like 0, O, I, L)
    private const string Base32Chars = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public async Task<DistributionChannel> CreateAsync(string agencyName)
    {
        var channel = new DistributionChannel
        {
            Id = Guid.NewGuid(),
            AgencyName = agencyName,
            IsEnabled = true
        };

        context.DistributionChannels.Add(channel);
        
        // Create a default public coupon for this channel
        var code = await GenerateUniqueCodeAsync();
        var coupon = new Coupon
        {
            DistributionChannelId = channel.Id,
            Code = code,
            AmountInFen = 0, // Default no discount
            IsSingleUse = false,
            IsEnabled = true
        };
        context.Coupons.Add(coupon);

        await context.SaveChangesAsync();
        return channel;
    }

    public async Task<List<DistributionChannel>> GetAllAsync()
    {
        return await context.DistributionChannels
            .Include(c => c.OwnerUser)
            .Include(c => c.Coupons)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
    }

    public async Task<DistributionChannel?> GetByIdAsync(Guid id)
    {
        return await context.DistributionChannels
            .Include(c => c.OwnerUser)
            .Include(c => c.Coupons)
            .ThenInclude(co => co.TargetVipProducts)
            .ThenInclude(tp => tp.VipProduct)
            .AsSplitQuery()
            .FirstOrDefaultAsync(c => c.Id == id);
    }

    public async Task SetEnabledAsync(Guid id, bool isEnabled)
    {
        var channel = await context.DistributionChannels.FindAsync(id);
        if (channel != null)
        {
            channel.IsEnabled = isEnabled;
            await context.SaveChangesAsync();
        }
    }

    public async Task<bool> BindUserByCouponCodeAsync(string userId, string code)
    {
        // Check if user already has a binding
        var existingBinding = await context.UserDistributionChannels
            .FirstOrDefaultAsync(b => b.UserId == userId);
        
        if (existingBinding != null)
        {
            return false;
        }

        // Find the coupon by direct code or encoded QR scene token (k=<base64url Guid>)
        Coupon? coupon;
        if (ReferralSceneCodec.TryDecodePrefixedCouponToken(code, out var couponId))
        {
            coupon = await context.Coupons
                .Include(c => c.DistributionChannel)
                .FirstOrDefaultAsync(c => c.Id == couponId);
        }
        else
        {
            var normalized = code.Trim().ToUpperInvariant();
            coupon = await context.Coupons
                .Include(c => c.DistributionChannel)
                .FirstOrDefaultAsync(c => c.Code == normalized);
        }

        if (coupon == null || coupon.DistributionChannel == null)
        {
            return false;
        }

        if (!coupon.IsEnabled || !coupon.DistributionChannel.IsEnabled)
        {
            return false;
        }

        // Prevent a user from binding themselves to their own self-service referral channel.
        if (coupon.DistributionChannel.IsSelfService &&
            string.Equals(coupon.DistributionChannel.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return false;
        }

        // Create the binding
        var binding = new UserDistributionChannel
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            DistributionChannelId = coupon.DistributionChannelId
        };

        context.UserDistributionChannels.Add(binding);
        await context.SaveChangesAsync();

        return true;
    }

    public async Task<ChannelStats> GetStatsAsync(Guid channelId)
    {
        // 1. Create a query for bound user IDs
        var boundUserIdsQuery = context.UserDistributionChannels
            .Where(b => b.DistributionChannelId == channelId)
            .Select(b => b.UserId);

        // 2. Create the combined stats query for paid orders
        // This includes orders from bound users OR orders that used a coupon from this channel
        var statsQuery = context.PaymentOrders
            .Where(o => o.Status == PaymentOrderStatus.Paid && 
                        (boundUserIdsQuery.Contains(o.UserId) || 
                         (o.Coupon != null && o.Coupon.DistributionChannelId == channelId)));

        // 3. Execute count and sum in DB (using long? to handle potential overflow and empty results safely)
        var registrationCount = await context.UserDistributionChannels.CountAsync(b => b.DistributionChannelId == channelId);
        var paidOrderCount = await statsQuery.CountAsync();
        var totalPaidAmountFen = await statsQuery.SumAsync(o => (long?)o.AmountInFen) ?? 0L;

        return new ChannelStats
        {
            RegistrationCount = registrationCount,
            PaidOrderCount = paidOrderCount,
            TotalPaidAmount = totalPaidAmountFen / 100m
        };
    }

    public Task<CouponDeletionSummary> GetDeletionSummaryAsync(Guid id) =>
        CouponDeletionSummary.LoadAsync(context, context.Coupons.Where(c => c.DistributionChannelId == id));

    public Task DeleteAsync(Guid id) => context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
    {
        context.ChangeTracker.Clear();
        // Keep the checks and deletion together: new claims/orders must not slip
        // between them and be erased by the existing cascading relationships.
        await using var transaction = context.Database.IsRelational()
            ? await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        if (!(await GetDeletionSummaryAsync(id)).CanDelete)
            throw new InvalidOperationException(CouponDeletionSummary.HistoryExists);

        var channel = await context.DistributionChannels.FindAsync(id);
        if (channel != null)
        {
            context.DistributionChannels.Remove(channel);
            await context.SaveChangesAsync();
        }
        if (transaction != null) await transaction.CommitAsync();
    });

    private async Task<string> GenerateUniqueCodeAsync()
    {
        const int codeLength = 8;
        var random = new Random();
        string code;

        do
        {
            var chars = new char[codeLength];
            for (int i = 0; i < codeLength; i++)
            {
                chars[i] = Base32Chars[random.Next(Base32Chars.Length)];
            }
            code = new string(chars);
        }
        while (await context.Coupons.AnyAsync(c => c.Code == code));

        return code;
    }
}
