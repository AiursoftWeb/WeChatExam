using Aiursoft.UiStack.Layout;
using Aiursoft.WeChatExam.Services;

namespace Aiursoft.WeChatExam.Models.DistributionChannelsViewModels;

public class ReferralSettlementViewModel : UiStackLayoutViewModel
{
    public ReferralSettlementViewModel()
    {
        PageTitle = "Referral Settlement";
    }

    public required MonthlyReferralSettlementReport Report { get; set; }
    public required string Month { get; set; }
    public string? Search { get; set; }
}
