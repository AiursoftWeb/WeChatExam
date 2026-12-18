using System.Net;
using System.Text.Json;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.InMemory;
using Aiursoft.WeChatExam.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.WeChatExam.Tests.ServiceTests;

[TestClass]
public class OrderPaidNotificationServiceTests
{
    [TestMethod]
    public void TryValidateWebhookUriAllowsHttpsPublicAndRejectsUnsafeUrls()
    {
        Assert.IsTrue(OrderPaidNotificationService.TryValidateWebhookUri("https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=abc", out _));
        Assert.IsTrue(OrderPaidNotificationService.TryValidateWebhookUri("https://open.feishu.cn/open-apis/bot/v2/hook/xyz", out _));

        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("", out _));
        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("http://qyapi.weixin.qq.com/hook", out _));
        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("https://localhost/hook", out _));
        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("https://127.0.0.1/hook", out _));
        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("https://10.0.0.5/hook", out _));
        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("https://192.168.1.10/hook", out _));
        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("https://169.254.169.254/latest/meta-data", out _));
        Assert.IsFalse(OrderPaidNotificationService.TryValidateWebhookUri("https://service.internal/hook", out _));
    }

    [TestMethod]
    public void BuildWebhookJsonAdaptsFormatPerPlatform()
    {
        var payload = new OrderPaidNotificationPayload(
            OutTradeNo: "WCV202612180001",
            ProductName: "苏州大学真题",
            StudentName: "张同学",
            OriginalAmountInFen: 19800,
            DiscountInFen: 16810,
            PaidAmountInFen: 2990,
            CouponCode: "苏州大学",
            ChannelName: "苏大-张学姐",
            PaidAtUtc: new DateTime(2026, 12, 18, 4, 0, 0, DateTimeKind.Utc));

        using var wecom = JsonDocument.Parse(OrderPaidNotificationService.BuildWebhookJson(
            new Uri("https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=1"), payload));
        Assert.AreEqual("markdown", wecom.RootElement.GetProperty("msgtype").GetString());
        Assert.Contains("¥29.90", wecom.RootElement.GetProperty("markdown").GetProperty("content").GetString()!);

        using var feishu = JsonDocument.Parse(OrderPaidNotificationService.BuildWebhookJson(
            new Uri("https://open.feishu.cn/open-apis/bot/v2/hook/1"), payload));
        Assert.AreEqual("text", feishu.RootElement.GetProperty("msg_type").GetString());
        Assert.Contains("苏大-张学姐", feishu.RootElement.GetProperty("content").GetProperty("text").GetString()!);

        using var dingtalk = JsonDocument.Parse(OrderPaidNotificationService.BuildWebhookJson(
            new Uri("https://oapi.dingtalk.com/robot/send?access_token=1"), payload));
        Assert.AreEqual("text", dingtalk.RootElement.GetProperty("msgtype").GetString());

        using var generic = JsonDocument.Parse(OrderPaidNotificationService.BuildWebhookJson(
            new Uri("https://sctapi.ftqq.com/send.send"), payload));
        Assert.AreEqual("order.paid", generic.RootElement.GetProperty("event").GetString());
        Assert.AreEqual(2990, generic.RootElement.GetProperty("order").GetProperty("paidAmountInFen").GetInt32());
    }

    [TestMethod]
    public async Task NotifyOrderPaidSendsForPaidOrderSkipsPendingAndSwallowsHttpFailure()
    {
        var dbOptions = new DbContextOptionsBuilder<InMemoryContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new InMemoryContext(dbOptions);

        var channel = new DistributionChannel { Id = Guid.NewGuid(), AgencyName = "钱老师" };
        var coupon = new Coupon { Id = Guid.NewGuid(), Code = "SUDA", DistributionChannel = channel, AmountInFen = 1000 };
        var student = new User { Id = Guid.NewGuid().ToString("N"), DisplayName = "测试同学", UserName = "stu1" };
        var paidOrder = new PaymentOrder
        {
            Id = Guid.NewGuid(), OutTradeNo = "PAID-1", UserId = student.Id, User = student,
            CouponId = coupon.Id, Coupon = coupon, Description = "中国音乐史",
            AmountInFen = 2990, DiscountInFen = 1000, Status = PaymentOrderStatus.Paid, PaidAt = DateTime.UtcNow
        };
        var pendingOrder = new PaymentOrder
        {
            Id = Guid.NewGuid(), OutTradeNo = "PEND-2", UserId = student.Id, User = student,
            Description = "西方音乐史", AmountInFen = 19800, Status = PaymentOrderStatus.Pending
        };
        db.AddRange(channel, coupon, student, paidOrder, pendingOrder);
        await db.SaveChangesAsync();

        using var handler = new CaptureHandler();
        var settings = new FakeSettings("https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=test");
        var service = new OrderPaidNotificationService(db, settings, new FakeHttpClientFactory(handler), NullLogger<OrderPaidNotificationService>.Instance);

        await service.NotifyOrderPaidAsync(pendingOrder.Id);
        Assert.IsEmpty(handler.Bodies);

        await service.NotifyOrderPaidAsync(paidOrder.Id);
        Assert.HasCount(1, handler.Bodies);
        Assert.Contains("PAID-1", handler.Bodies[0]);
        Assert.Contains("钱老师", handler.Bodies[0]);

        // Upstream 500 must not throw.
        handler.StatusCode = HttpStatusCode.InternalServerError;
        await service.NotifyOrderPaidAsync(paidOrder.Id);
        Assert.HasCount(2, handler.Bodies);
    }

    private sealed class FakeSettings(string webhookUrl) : IGlobalSettingsService
    {
        public Task<string> GetSettingValueAsync(string key) =>
            Task.FromResult(key == SettingsMap.OrderNotificationWebhookUrl ? webhookUrl : string.Empty);

        public Task<bool> GetBoolSettingAsync(string key) => Task.FromResult(false);
        public Task<int> GetIntSettingAsync(string key) => Task.FromResult(0);
        public Task UpdateSettingAsync(string key, string value) => Task.CompletedTask;
        public Task SeedSettingsAsync() => Task.CompletedTask;
        public Task<bool> IsAiSearchEnabledAsync() => Task.FromResult(false);
        public Task<string> GetEmbeddingEndpointAsync() => Task.FromResult(string.Empty);
        public Task<string> GetEmbeddingTokenAsync() => Task.FromResult(string.Empty);
        public bool IsOverriddenByConfig(string key) => false;
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(StatusCode);
        }
    }
}
