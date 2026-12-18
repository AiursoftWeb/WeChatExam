using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Services;

public sealed record OrderPaidNotificationPayload(
    string OutTradeNo,
    string ProductName,
    string StudentName,
    long OriginalAmountInFen,
    int DiscountInFen,
    int PaidAmountInFen,
    string? CouponCode,
    string? ChannelName,
    DateTime PaidAtUtc);

/// <summary>
/// Sends an asynchronous HTTPS webhook notification when a payment order completes.
/// Never throws back into payment fulfillment and never logs raw webhook URLs/tokens.
/// </summary>
public class OrderPaidNotificationService(
    WeChatExamDbContext dbContext,
    IGlobalSettingsService globalSettings,
    IHttpClientFactory httpClientFactory,
    ILogger<OrderPaidNotificationService> logger)
{
    private static readonly JsonSerializerOptions WebhookJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public async Task NotifyOrderPaidAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        try
        {
            var rawUrl = await globalSettings.GetSettingValueAsync(SettingsMap.OrderNotificationWebhookUrl);
            if (!TryValidateWebhookUri(rawUrl, out var webhookUri))
            {
                return;
            }

            var order = await dbContext.PaymentOrders.AsNoTracking()
                .Include(o => o.User)
                .Include(o => o.VipProduct)
                .Include(o => o.Coupon)
                    .ThenInclude(c => c!.DistributionChannel)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            // Re-verify persisted status so rolled-back transactions never trigger alerts.
            if (order is not { Status: PaymentOrderStatus.Paid })
            {
                return;
            }

            var channelName = order.Coupon?.DistributionChannel?.AgencyName;
            if (string.IsNullOrWhiteSpace(channelName))
            {
                channelName = await dbContext.UserDistributionChannels.AsNoTracking()
                    .Where(u => u.UserId == order.UserId)
                    .Select(u => u.DistributionChannel != null ? u.DistributionChannel.AgencyName : null)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            var payload = new OrderPaidNotificationPayload(
                OutTradeNo: order.OutTradeNo,
                ProductName: order.VipProduct?.Name ?? order.Description,
                StudentName: string.IsNullOrWhiteSpace(order.User?.DisplayName) ? "微信学员" : order.User!.DisplayName,
                OriginalAmountInFen: (long)order.AmountInFen + order.DiscountInFen,
                DiscountInFen: order.DiscountInFen,
                PaidAmountInFen: order.AmountInFen,
                CouponCode: order.Coupon?.Code,
                ChannelName: channelName,
                PaidAtUtc: order.PaidAt ?? DateTime.UtcNow);

            var json = BuildWebhookJson(webhookUri!, payload);
            var client = httpClientFactory.CreateClient(nameof(OrderPaidNotificationService));
            client.Timeout = TimeSpan.FromSeconds(10);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(webhookUri, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Order paid webhook to host '{Host}' returned HTTP {StatusCode} for order {OrderId}.",
                    webhookUri!.Host, (int)response.StatusCode, orderId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Order paid webhook notification failed for order {OrderId}.", orderId);
        }
    }

    public static bool TryValidateWebhookUri(string? rawUrl, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(parsed.Host)) return false;

        var host = parsed.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip) && IsPrivateOrLoopback(ip))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static string BuildWebhookJson(Uri webhookUri, OrderPaidNotificationPayload payload)
    {
        var paidYuan = (payload.PaidAmountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture);
        var originalYuan = (payload.OriginalAmountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture);
        var discountYuan = (payload.DiscountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture);
        var cstTime = FormatShanghaiTime(payload.PaidAtUtc);
        var channelText = string.IsNullOrWhiteSpace(payload.ChannelName) ? "自然流量" : payload.ChannelName;
        var couponText = string.IsNullOrWhiteSpace(payload.CouponCode) ? "未使用" : payload.CouponCode;

        var title = $"乐府学堂新成交 ¥{paidYuan} · {payload.ProductName}";
        var plainText =
            $"{title}\n" +
            $"学员：{payload.StudentName}\n" +
            $"实付：¥{paidYuan}（原价 ¥{originalYuan}，优惠 ¥{discountYuan}）\n" +
            $"分销渠道：{channelText}｜优惠码：{couponText}\n" +
            $"时间：{cstTime}\n" +
            $"订单号：{payload.OutTradeNo}";

        var host = webhookUri.Host.ToLowerInvariant();
        if (host.Contains("qyapi.weixin.qq.com", StringComparison.Ordinal))
        {
            var markdown =
                $"### 🎉 {title}\n" +
                $"> 学员：**{payload.StudentName}**\n" +
                $"> 实付：**¥{paidYuan}**（原价 ¥{originalYuan} / 优惠 ¥{discountYuan}）\n" +
                $"> 渠道：{channelText}｜优惠码：{couponText}\n" +
                $"> 时间：{cstTime}\n" +
                $"> 订单号：`{payload.OutTradeNo}`";
            return JsonSerializer.Serialize(new { msgtype = "markdown", markdown = new { content = markdown } }, WebhookJsonOptions);
        }

        if (host.Contains("open.feishu.cn", StringComparison.Ordinal) ||
            host.Contains("open.larksuite.com", StringComparison.Ordinal))
        {
            return JsonSerializer.Serialize(new { msg_type = "text", content = new { text = plainText } }, WebhookJsonOptions);
        }

        if (host.Contains("oapi.dingtalk.com", StringComparison.Ordinal))
        {
            return JsonSerializer.Serialize(new { msgtype = "text", text = new { content = plainText } }, WebhookJsonOptions);
        }

        return JsonSerializer.Serialize(new
        {
            @event = "order.paid",
            title,
            desp = plainText,
            text = plainText,
            order = new
            {
                outTradeNo = payload.OutTradeNo,
                productName = payload.ProductName,
                studentName = payload.StudentName,
                originalAmountInFen = payload.OriginalAmountInFen,
                discountInFen = payload.DiscountInFen,
                paidAmountInFen = payload.PaidAmountInFen,
                couponCode = payload.CouponCode,
                channelName = payload.ChannelName,
                paidAtUtc = payload.PaidAtUtc
            }
        }, WebhookJsonOptions);
    }

    private static string FormatShanghaiTime(DateTime utc)
    {
        var utcTime = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            return TimeZoneInfo.ConvertTimeFromUtc(utcTime, zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " (北京时间)";
        }
        catch (TimeZoneNotFoundException)
        {
            return utcTime.AddHours(8).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " (UTC+8)";
        }
    }

    private static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254) ||
                   b[0] == 127 ||
                   b[0] == 0;
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
    }
}
