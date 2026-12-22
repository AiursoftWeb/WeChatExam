using Aiursoft.UiStack.Layout;
using Aiursoft.WeChatExam.Services;

namespace Aiursoft.WeChatExam.Models.AccountingViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Accounting Reports";
    }

    public List<MonthlyActiveUserReport> Reports { get; set; } = [];

    // General Stats
    public int TotalUsers { get; set; }
    public int ActivePaidUsers { get; set; }
    public int NewUsersLast30Days { get; set; }
    public int NewVipActivationsLast30Days { get; set; }

    // Chart Data
    public List<string> ChartLabels { get; set; } = [];
    public List<int> NewUsersData { get; set; } = [];
    public List<int> NewVipData { get; set; } = [];

    // Monthly Net Paying Buyers & Operations Incentive Calculator
    public decimal OpsBonusPerBuyerYuan { get; set; } = 4.00m;
    public List<MonthlyOpsPayoutRow> OpsMonthlySummaries { get; set; } = [];
}

public sealed class MonthlyOpsPayoutRow
{
    public string Month { get; set; } = string.Empty;
    public int NetPayingBuyers { get; set; }
    public int PaidOrderCount { get; set; }
    public int FreeOrderCount { get; set; }
    public int RefundedOrderCount { get; set; }
    public long NetRevenueInFen { get; set; }
}
