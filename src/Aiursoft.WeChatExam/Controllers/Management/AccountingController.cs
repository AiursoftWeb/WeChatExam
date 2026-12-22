using System.Globalization;
using System.Text;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Models.AccountingViewModels;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Controllers.Management;

[Authorize]
[LimitPerMin]
public class AccountingController(
    ChangeService changeService,
    WeChatExamDbContext dbContext) : Controller
{
    [Authorize(Policy = AppPermissionNames.CanManageAccounting)] 
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Payment Management",
        CascadedLinksIcon = "credit-card",
        CascadedLinksOrder = 70,
        LinkText = "Finance Reports",
        LinkOrder = 3)]
    public async Task<IActionResult> Index(decimal bonusPerBuyer = 4.00m)
    {
        var normalizedBonus = NormalizeBonusPerBuyer(bonusPerBuyer);
        var reports = await changeService.GetMonthlyReports();
        
        // General Stats
        var totalUsers = await dbContext.Users.CountAsync();
        var now = DateTime.UtcNow;
        var activePaidUsers = await dbContext.VipMemberships
            .Where(v => v.StartTime <= now && v.EndTime > now)
            .Select(v => v.UserId)
            .Distinct()
            .CountAsync();

        var day30DaysAgo = now.AddDays(-30);
        var newUsersLast30Days = await dbContext.Users
            .Where(u => u.CreationTime >= day30DaysAgo)
            .CountAsync();
        
        var newVipActivationsLast30Days = await dbContext.Changes
            .Where(c => c.CreateTime >= day30DaysAgo && 
                       (c.Type == ChangeType.VipActivatedViaPayment || 
                        c.Type == ChangeType.VipActivatedViaCoupon || 
                        c.Type == ChangeType.VipActivatedViaAdmin))
            .CountAsync();

        var opsSummaries = await BuildMonthlyOpsPayoutSummariesAsync(now);

        var model = new IndexViewModel
        {
            Reports = reports,
            TotalUsers = totalUsers,
            ActivePaidUsers = activePaidUsers,
            NewUsersLast30Days = newUsersLast30Days,
            NewVipActivationsLast30Days = newVipActivationsLast30Days,
            OpsBonusPerBuyerYuan = normalizedBonus,
            OpsMonthlySummaries = opsSummaries
        };

        // Chart Data
        var usersHistory = await dbContext.Users
            .Where(t => t.CreationTime > day30DaysAgo)
            .GroupBy(t => t.CreationTime.Date)
            .Select(t => new { Time = t.Key, Count = t.Count() })
            .ToListAsync();

        var vipHistory = await dbContext.Changes
            .Where(t => t.CreateTime > day30DaysAgo && 
                       (t.Type == ChangeType.VipActivatedViaPayment || 
                        t.Type == ChangeType.VipActivatedViaCoupon || 
                        t.Type == ChangeType.VipActivatedViaAdmin))
            .GroupBy(t => t.CreateTime.Date)
            .Select(t => new { Time = t.Key, Count = t.Count() })
            .ToListAsync();

        for (var i = 0; i <= 30; i++)
        {
            var date = day30DaysAgo.Date.AddDays(i);
            model.ChartLabels.Add(date.ToString("MM-dd", CultureInfo.InvariantCulture));
            model.NewUsersData.Add(usersHistory.FirstOrDefault(t => t.Time == date)?.Count ?? 0);
            model.NewVipData.Add(vipHistory.FirstOrDefault(t => t.Time == date)?.Count ?? 0);
        }

        return this.StackView(model);
    }

    [Authorize(Policy = AppPermissionNames.CanManageAccounting)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Payment Management",
        CascadedLinksIcon = "credit-card",
        CascadedLinksOrder = 70,
        LinkText = "VIP Change History",
        LinkOrder = 4)]
    public async Task<IActionResult> History()
    {
        var changes = await changeService.GetAllHistory();
        return this.StackView(new HistoryViewModel
        {
            Changes = changes
        });
    }

    [Authorize(Policy = AppPermissionNames.CanManageAccounting)]
    public async Task<IActionResult> Details(DateTime month)
    {
        var start = new DateTime(month.Year, month.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddMonths(1).AddTicks(-1);

        var report = await changeService.GetReportForMonth(start, end);
        var model = new DetailsViewModel(month)
        {
            Report = report
        };
        
        return this.StackView(model);
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanManageAccounting)]
    public async Task<IActionResult> ExportOpsPayoutCsv(decimal bonusPerBuyer = 4.00m)
    {
        var normalizedBonus = NormalizeBonusPerBuyer(bonusPerBuyer);
        var now = DateTime.UtcNow;
        var rows = await BuildMonthlyOpsPayoutSummariesAsync(now);

        var sb = new StringBuilder();
        sb.AppendLine("月份(北京时间),净付费人数(去重不含退款与0元单),实付订单数,实付总额(元),已退款订单数,0元兑换单数,单人激励单价(元),参考运营激励总额(元)");
        foreach (var row in rows)
        {
            var revenueYuan = (row.NetRevenueInFen / 100m).ToString("F2", CultureInfo.InvariantCulture);
            var payoutYuan = (row.NetPayingBuyers * normalizedBonus).ToString("F2", CultureInfo.InvariantCulture);
            sb.AppendLine(string.Join(",",
                EscapeCsv(row.Month),
                row.NetPayingBuyers.ToString(CultureInfo.InvariantCulture),
                row.PaidOrderCount.ToString(CultureInfo.InvariantCulture),
                revenueYuan,
                row.RefundedOrderCount.ToString(CultureInfo.InvariantCulture),
                row.FreeOrderCount.ToString(CultureInfo.InvariantCulture),
                normalizedBonus.ToString("F2", CultureInfo.InvariantCulture),
                payoutYuan));
        }

        var bom = Encoding.UTF8.GetPreamble();
        var content = Encoding.UTF8.GetBytes(sb.ToString());
        var bytes = new byte[bom.Length + content.Length];
        Buffer.BlockCopy(bom, 0, bytes, 0, bom.Length);
        Buffer.BlockCopy(content, 0, bytes, bom.Length, content.Length);

        var localNow = TimeZoneInfo.ConvertTimeFromUtc(now, SelfServiceReferralService.ShanghaiTimeZone);
        return File(bytes, "text/csv; charset=utf-8", $"ops-payout-report-{localNow:yyyyMMdd}.csv");
    }

    private static decimal NormalizeBonusPerBuyer(decimal bonusPerBuyer) =>
        Math.Clamp(Math.Round(bonusPerBuyer, 2, MidpointRounding.AwayFromZero), 0m, 1000m);

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        var safe = value;
        if (safe[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            safe = "'" + safe;
        }
        return "\"" + safe.Replace("\"", "\"\"") + "\"";
    }

    private async Task<List<MonthlyOpsPayoutRow>> BuildMonthlyOpsPayoutSummariesAsync(DateTime nowUtc)
    {
        var rawOrders = await dbContext.PaymentOrders.AsNoTracking()
            .Where(o => o.Status == PaymentOrderStatus.Paid || o.Status == PaymentOrderStatus.Refunded)
            .Select(o => new
            {
                o.UserId,
                o.Status,
                o.AmountInFen,
                TimestampUtc = o.PaidAt ?? o.CreatedAt
            })
            .ToListAsync(HttpContext.RequestAborted);

        var tz = SelfServiceReferralService.ShanghaiTimeZone;
        var currentMonth = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), tz)
            .ToString("yyyy-MM", CultureInfo.InvariantCulture);

        var grouped = new Dictionary<string, (HashSet<string> Buyers, int PaidOrders, int FreeOrders, int RefundedOrders, long NetRevenue)>(StringComparer.Ordinal)
        {
            [currentMonth] = (new HashSet<string>(StringComparer.Ordinal), 0, 0, 0, 0L)
        };

        foreach (var order in rawOrders)
        {
            var utc = DateTime.SpecifyKind(order.TimestampUtc, DateTimeKind.Utc);
            var monthKey = TimeZoneInfo.ConvertTimeFromUtc(utc, tz).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (!grouped.TryGetValue(monthKey, out var bucket))
            {
                bucket = (new HashSet<string>(StringComparer.Ordinal), 0, 0, 0, 0L);
            }

            if (order.Status == PaymentOrderStatus.Paid)
            {
                if (order.AmountInFen > 0)
                {
                    bucket.Buyers.Add(order.UserId);
                    bucket.PaidOrders++;
                    bucket.NetRevenue += order.AmountInFen;
                }
                else
                {
                    bucket.FreeOrders++;
                }
            }
            else if (order.Status == PaymentOrderStatus.Refunded && order.AmountInFen > 0)
            {
                bucket.RefundedOrders++;
            }

            grouped[monthKey] = bucket;
        }

        return grouped
            .OrderByDescending(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new MonthlyOpsPayoutRow
            {
                Month = kv.Key,
                NetPayingBuyers = kv.Value.Buyers.Count,
                PaidOrderCount = kv.Value.PaidOrders,
                FreeOrderCount = kv.Value.FreeOrders,
                RefundedOrderCount = kv.Value.RefundedOrders,
                NetRevenueInFen = kv.Value.NetRevenue
            })
            .ToList();
    }
}
