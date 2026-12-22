using Aiursoft.UiStack.Layout;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Models.DistributionChannelsViewModels;

public class CouponPromoViewModel : UiStackLayoutViewModel
{
    public CouponPromoViewModel()
    {
        PageTitle = "Promotion QR Code";
    }

    public required Coupon Coupon { get; set; }
    public required string ChannelName { get; set; }
    public required string Scene { get; set; }
    public bool UsesShortToken { get; set; }
    public required string MiniProgramPath { get; set; }
    public required string PagePath { get; set; }
    public required string EnvVersion { get; set; }
    public bool WeChatEnabled { get; set; }
    public List<VipProduct> ReferralEligibleProducts { get; set; } = [];
}
