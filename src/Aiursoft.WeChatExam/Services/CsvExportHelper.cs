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
            EscapeCell("订单原价(元)"),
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

        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }
}
