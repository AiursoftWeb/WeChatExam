using System.Globalization;
using System.Text;

namespace Aiursoft.WeChatExam.Services;

public sealed record DistributionPurchaseExportRow(
    DateTime? PaidAtUtc,
    string OutTradeNo,
    string ChannelName,
    string? CouponCode,
    string AttributionType,
    string StudentName,
    string Description,
    long OriginalAmountInFen,
    int DiscountInFen,
    int PaidAmountInFen);

public static class CsvExportHelper
{
    public static string EscapeCell(string? value, bool numeric = false)
    {
        var text = value ?? string.Empty;
        if (!numeric && text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        if (text.IndexOfAny([',', '"', '\r', '\n']) >= 0)
        {
            return $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return text;
    }

    public static byte[] BuildDistributionPurchasesCsv(
        IEnumerable<DistributionPurchaseExportRow> rows,
        TimeZoneInfo timeZone,
        string timeZoneLabel)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(',',
            EscapeCell($"完成时间 ({timeZoneLabel})"),
            EscapeCell("订单号"),
            EscapeCell("分销渠道"),
            EscapeCell("优惠码"),
            EscapeCell("归因方式"),
            EscapeCell("学生昵称"),
            EscapeCell("已购内容"),
            EscapeCell("订单标准价(元)"),
            EscapeCell("优惠抵扣(元)"),
            EscapeCell("实付金额(元)")));

        foreach (var row in rows)
        {
            var completedAt = row.PaidAtUtc.HasValue
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(row.PaidAtUtc.Value, DateTimeKind.Utc), timeZone)
                    .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : string.Empty;

            sb.AppendLine(string.Join(',',
                EscapeCell(completedAt),
                EscapeCell(row.OutTradeNo),
                EscapeCell(row.ChannelName),
                EscapeCell(row.CouponCode ?? string.Empty),
                EscapeCell(row.AttributionType),
                EscapeCell(row.StudentName),
                EscapeCell(row.Description),
                EscapeCell((row.OriginalAmountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.DiscountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.PaidAmountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true)));
        }

        return ToUtf8BomBytes(sb.ToString());
    }

    public static byte[] BuildReferralSettlementSummaryCsv(MonthlyReferralSettlementReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(',',
            EscapeCell("结算月份"),
            EscapeCell("推广员"),
            EscapeCell("专属推广码"),
            EscapeCell("收款微信号"),
            EscapeCell("渠道状态"),
            EscapeCell("本月可结算单数"),
            EscapeCell("本月应结返佣(元)"),
            EscapeCell("本月冷静期单数"),
            EscapeCell("本月冷静期返佣(元)"),
            EscapeCell("顺延下月单数"),
            EscapeCell("顺延下月返佣(元)"),
            EscapeCell("已退款单数"),
            EscapeCell("单月超800元个税提醒")));

        foreach (var row in report.Promoters)
        {
            sb.AppendLine(string.Join(',',
                EscapeCell(report.MonthLabel),
                EscapeCell(row.PromoterName),
                EscapeCell(row.CouponCode ?? string.Empty),
                EscapeCell(row.PayoutContact ?? string.Empty),
                EscapeCell(row.IsEnabled ? "已启用" : "已停用"),
                EscapeCell(row.SettleableOrderCount.ToString(CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.SettleableRewardInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell(row.CoolingOffOrderCount.ToString(CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.CoolingOffRewardInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell(row.DeferredToNextMonthCount.ToString(CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.DeferredToNextMonthRewardInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell(row.RefundedOrderCount.ToString(CultureInfo.InvariantCulture), numeric: true),
                EscapeCell(row.RequiresTaxNotice ? "是（单月超800元，请按劳务报酬代扣个税）" : "否")));
        }

        return ToUtf8BomBytes(sb.ToString());
    }

    public static byte[] BuildReferralSettlementOrdersCsv(MonthlyReferralSettlementReport report)
    {
        var timeZone = SelfServiceReferralService.ShanghaiTimeZone;
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(',',
            EscapeCell("结算月份"),
            EscapeCell("支付时间(北京时间)"),
            EscapeCell("满冷静期时间(北京时间)"),
            EscapeCell("订单号"),
            EscapeCell("推广员"),
            EscapeCell("专属推广码"),
            EscapeCell("收款微信号"),
            EscapeCell("购买学员"),
            EscapeCell("商品名称"),
            EscapeCell("标准价(元)"),
            EscapeCell("优惠立减(元)"),
            EscapeCell("实付金额(元)"),
            EscapeCell("推广返佣(元)"),
            EscapeCell("结算状态"),
            EscapeCell("归属结算月")));

        foreach (var row in report.Orders)
        {
            var paidLocal = row.PaidAtUtc.HasValue
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(row.PaidAtUtc.Value, DateTimeKind.Utc), timeZone)
                    .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : string.Empty;
            var maturesLocal = row.MaturesAtUtc.HasValue
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(row.MaturesAtUtc.Value, DateTimeKind.Utc), timeZone)
                    .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : string.Empty;

            sb.AppendLine(string.Join(',',
                EscapeCell(report.MonthLabel),
                EscapeCell(paidLocal),
                EscapeCell(maturesLocal),
                EscapeCell(row.OutTradeNo),
                EscapeCell(row.PromoterName),
                EscapeCell(row.CouponCode ?? string.Empty),
                EscapeCell(row.PayoutContact ?? string.Empty),
                EscapeCell(row.StudentName),
                EscapeCell(row.ProductName),
                EscapeCell((row.StandardPriceInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.DiscountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.PaidAmountInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell((row.ReferralRewardInFen / 100m).ToString("F2", CultureInfo.InvariantCulture), numeric: true),
                EscapeCell(FormatSettlementState(row.State)),
                EscapeCell(row.TargetSettlementMonth)));
        }

        return ToUtf8BomBytes(sb.ToString());
    }

    private static string FormatSettlementState(ReferralOrderSettlementState state) => state switch
    {
        ReferralOrderSettlementState.Settleable => "本月可结算",
        ReferralOrderSettlementState.CoolingOffCurrentMonth => "冷静期中（本月满期）",
        ReferralOrderSettlementState.DeferredToNextMonth => "冷静期中（顺延下月）",
        ReferralOrderSettlementState.RefundedExcluded => "已退款（不计返佣）",
        _ => state.ToString()
    };

    private static byte[] ToUtf8BomBytes(string content)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(content);
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }
}
