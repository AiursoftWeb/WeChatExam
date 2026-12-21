using System.Net;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class AdminOperationsUpgradeTests : TestBase
{
    [TestMethod]
    public async Task DashboardShowsBusinessOverviewForAdminAndHidesItWithoutPaymentPermission()
    {
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var student = new User { DisplayName = "看板测试学员", UserName = Guid.NewGuid().ToString("N") };
            var channel = new DistributionChannel { AgencyName = "测试分销员", IsEnabled = true };
            var coupon = new Coupon { Code = "DASH99", DistributionChannel = channel, AmountInFen = 1000 };
            db.AddRange(student, channel, coupon);
            db.PaymentOrders.AddRange(
                new PaymentOrder
                {
                    UserId = student.Id, CouponId = coupon.Id, OutTradeNo = "DASH-PAID-1",
                    Description = "苏州大学真题", AmountInFen = 2990, DiscountInFen = 1000,
                    Status = PaymentOrderStatus.Paid, PaidAt = DateTime.UtcNow
                },
                new PaymentOrder
                {
                    UserId = student.Id, OutTradeNo = "DASH-UNPAID-2",
                    Description = "未支付测试", AmountInFen = 19800,
                    Status = PaymentOrderStatus.Pending
                });
            await db.SaveChangesAsync();
        }

        await LoginAsAdmin();
        var adminHtml = WebUtility.HtmlDecode(await Http.GetStringAsync("/Dashboard"));
        Assert.Contains("id=\"business-overview\"", adminHtml);
        Assert.Contains("29.90", adminHtml);
        Assert.Contains("看板测试学员", adminHtml);
        Assert.Contains("DASH99", adminHtml);
        Assert.Contains("测试分销员", adminHtml);

        // Regular signed-in user without CanReadPaymentOrders must not see revenue cards.
        var (email, password) = await RegisterAndLoginAsync();
        await PostForm("/Account/Login", new Dictionary<string, string> { ["EmailOrUserName"] = email, ["Password"] = password });
        var nonAdminHtml = await Http.GetStringAsync("/Dashboard");
        Assert.DoesNotContain("id=\"business-overview\"", nonAdminHtml);
    }

    [TestMethod]
    public async Task VipProductEditorsRenderYuanInputAndMiniProgramCardPreview()
    {
        await LoginAsAdmin();
        var createHtml = await Http.GetStringAsync("/VipProducts/Create");
        Assert.Contains("id=\"priceYuanInput\"", createHtml);
        Assert.Contains("id=\"miniProgramCardPreview\"", createHtml);
        Assert.Contains("data-preset-yuan=\"69.90\"", createHtml);
        Assert.Contains("data-preset-yuan=\"198.00\"", createHtml);

        Guid productId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var course = new TotalCategory { Title = "中音史测试" };
            var product = new VipProduct
            {
                Name = "中音史30天月卡",
                Type = VipProductType.Category,
                TotalCategory = course,
                PriceInFen = 5990,
                DurationDays = 30,
                IsEnabled = false
            };
            db.AddRange(course, product);
            await db.SaveChangesAsync();
            productId = product.Id;
        }

        var editHtml = WebUtility.HtmlDecode(await Http.GetStringAsync($"/VipProducts/Edit/{productId}"));
        Assert.Contains("id=\"priceYuanInput\"", editHtml);
        Assert.Contains("value=\"59.90\"", editHtml);
        Assert.Contains("id=\"miniProgramCardPreview\"", editHtml);
        Assert.Contains("中音史30天月卡", editHtml);
    }
}
