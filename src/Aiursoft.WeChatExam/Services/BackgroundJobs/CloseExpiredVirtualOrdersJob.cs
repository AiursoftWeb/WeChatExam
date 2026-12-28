using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.WeChatExam.Services.BackgroundJobs;

public class CloseExpiredVirtualOrdersJob(
    WeChatExamDbContext db,
    VirtualPaymentReconciliationService reconciliation,
    IOptions<AppSettings> options,
    ILogger<CloseExpiredVirtualOrdersJob> logger) : IBackgroundJob
{
    public string Name => "Close Expired Virtual Payment Orders";
    public string Description => "Reconciles expired pending WeChat virtual payment orders so unpaid reservations do not permanently block buyers.";

    public async Task ExecuteAsync()
    {
        var app = options.Value;
        if (!app.WeChatEnabled || !app.WeChat.VirtualPayment.Enabled) return;
        if (!db.Database.IsRelational()) return;

        var now = DateTime.UtcNow;
        var expiredOrders = await db.PaymentOrders.AsNoTracking()
            .Where(o => o.Channel == PaymentChannel.WeChatVirtual &&
                        (o.Status == PaymentOrderStatus.Pending || o.Status == PaymentOrderStatus.Failed) &&
                        o.ExpiredAt <= now)
            .OrderBy(o => o.ExpiredAt)
            .Take(50)
            .Select(o => new { o.OutTradeNo, o.UserId })
            .ToListAsync();

        if (expiredOrders.Count == 0) return;

        var closed = 0;
        var paid = 0;
        foreach (var item in expiredOrders)
        {
            try
            {
                var updated = await reconciliation.ReconcileAsync(item.OutTradeNo, item.UserId);
                if (updated?.Status == PaymentOrderStatus.Closed) closed++;
                else if (updated?.Status == PaymentOrderStatus.Paid) paid++;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Expired virtual order {OutTradeNo} reconciliation skipped: {ExceptionType}.",
                    item.OutTradeNo, ex.GetType().Name);
            }
        }

        if (closed > 0 || paid > 0)
        {
            logger.LogInformation("Expired virtual orders sweep: scanned={Scanned}, closed={Closed}, settledPaid={Paid}.",
                expiredOrders.Count, closed, paid);
        }
    }
}
