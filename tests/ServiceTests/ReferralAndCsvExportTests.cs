using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.WeChatExam.Configuration;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Aiursoft.WeChatExam.Tests.ServiceTests;

[TestClass]
public class ReferralAndCsvExportTests
{
    [TestMethod]
    public void ReferralSceneCodecEncodesAsciiDirectlyAndChineseAsCompactToken()
    {
        var asciiCoupon = new Coupon { Id = Guid.NewGuid(), Code = "ZHANG99" };
        Assert.IsTrue(ReferralSceneCodec.CanEncodeDirectCode(asciiCoupon.Code));
        Assert.AreEqual("c=ZHANG99", ReferralSceneCodec.BuildScene(asciiCoupon));

        var chineseCoupon = new Coupon { Id = Guid.NewGuid(), Code = "苏州大学" };
        Assert.IsFalse(ReferralSceneCodec.CanEncodeDirectCode(chineseCoupon.Code));
        var scene = ReferralSceneCodec.BuildScene(chineseCoupon);
        Assert.StartsWith("k=", scene);
        Assert.IsLessThanOrEqualTo(32, scene.Length);
        Assert.IsTrue(ReferralSceneCodec.TryDecodePrefixedCouponToken(scene, out var decoded));
        Assert.AreEqual(chineseCoupon.Id, decoded);
        Assert.IsTrue(ReferralSceneCodec.TryDecodeGuidToken(scene[2..], out var decodedRaw));
        Assert.AreEqual(chineseCoupon.Id, decodedRaw);

        // Long ASCII code (>30 chars) also falls back to compact token.
        var longCoupon = new Coupon { Id = Guid.NewGuid(), Code = new string('A', 31) };
        Assert.IsFalse(ReferralSceneCodec.CanEncodeDirectCode(longCoupon.Code));
        var longScene = ReferralSceneCodec.BuildScene(longCoupon);
        Assert.StartsWith("k=", longScene);
        Assert.AreEqual(24, longScene.Length);

        // Plain codes must not be misidentified as prefixed tokens.
        Assert.IsFalse(ReferralSceneCodec.TryDecodePrefixedCouponToken("ZHANG99", out _));
        Assert.IsFalse(ReferralSceneCodec.TryDecodeGuidToken("not-a-guid-token", out _));
    }

    [TestMethod]
    public void CsvExportHelperWritesUtf8BomConvertsTimeZoneAndNeutralizesFormulaInjection()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        var bytes = CsvExportHelper.BuildDistributionPurchasesCsv(
            [
                new DistributionPurchaseExportRow(
                    PaidAtUtc: new DateTime(2026, 12, 8, 15, 2, 56, DateTimeKind.Utc),
                    OutTradeNo: "WCV20261208150245",
                    ChannelName: "乐府学堂官方",
                    CouponCode: "苏州大学",
                    AttributionType: "优惠码成交",
                    StudentName: "=CMD(\"calc\")",
                    Description: "苏州大学, \"真题\"",
                    OriginalAmountInFen: 19800,
                    DiscountInFen: 16810,
                    PaidAmountInFen: 2990)
            ],
            zone,
            "Asia/Shanghai");

        // Verify UTF-8 BOM (EF BB BF) for Excel compatibility.
        Assert.IsGreaterThanOrEqualTo(3, bytes.Length);
        Assert.AreEqual(0xEF, bytes[0]);
        Assert.AreEqual(0xBB, bytes[1]);
        Assert.AreEqual(0xBF, bytes[2]);

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("完成时间 (Asia/Shanghai)", text);
        Assert.Contains("2026-12-08 23:02:56", text);
        Assert.Contains("'=CMD(\"\"calc\"\")", text);
        Assert.Contains("\"苏州大学, \"\"真题\"\"\"", text);
        Assert.Contains("198.00,168.10,29.90", text);
    }

    private static IOptions<AppSettings> CreateSettings(string appSecret = "wx-test-secret") => Options.Create(new AppSettings
    {
        AuthProvider = "Local",
        OIDC = new()
        {
            Authority = "",
            ClientId = "",
            ClientSecret = "",
            RolePropertyName = "",
            UserIdentityPropertyName = "",
            UserDisplayNamePropertyName = "",
            UsernamePropertyName = "",
            EmailPropertyName = ""
        },
        Local = new(),
        WeChatEnabled = true,
        WeChat = new WeChatSettings { AppId = "wx-test-app", AppSecret = appSecret }
    });

    [TestMethod]
    public async Task MiniProgramQrCodeServiceGeneratesCachesAndRetriesRejectedToken()
    {
        using var handler = new QrHandler { RejectFirstQrWith40001 = true };
        var options = CreateSettings();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new TestHttpClientFactory(handler);
        using var tokens = new VirtualPaymentAccessTokenService(options, factory, cache);
        var service = new MiniProgramQrCodeService(options, factory, tokens, cache);

        var first = await service.GenerateUnlimitedQrCodeAsync("c=ZHANG99", "pages/index/index", "release", 430);
        Assert.AreEqual("image/png", first.ContentType);
        Assert.AreEqual(0x89, first.ImageBytes[0]);
        Assert.AreEqual(2, handler.TokenCalls);
        Assert.AreEqual(2, handler.QrCalls);

        // Second call with identical parameters must hit cache.
        var second = await service.GenerateUnlimitedQrCodeAsync("c=ZHANG99", "pages/index/index", "release", 430);
        Assert.AreEqual(first.ImageBytes.Length, second.ImageBytes.Length);
        Assert.AreEqual(2, handler.QrCalls);
    }

    [TestMethod]
    public async Task MiniProgramQrCodeServiceRejectsWeChatErrorWithoutLeakingSecrets()
    {
        using var handler = new QrHandler { PermanentErrorCode = 41030 };
        var options = CreateSettings("super-secret-value");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new TestHttpClientFactory(handler);
        using var tokens = new VirtualPaymentAccessTokenService(options, factory, cache);
        var service = new MiniProgramQrCodeService(options, factory, tokens, cache);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GenerateUnlimitedQrCodeAsync("c=ZHANG99"));
        Assert.Contains("41030", ex.Message);
        Assert.DoesNotContain("super-secret-value", ex.Message);
    }

    private sealed class TestHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class QrHandler : HttpMessageHandler
    {
        public bool RejectFirstQrWith40001 { get; set; }
        public int? PermanentErrorCode { get; set; }
        public int TokenCalls { get; private set; }
        public int QrCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("stable_token", StringComparison.Ordinal))
            {
                TokenCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { access_token = $"token-{TokenCalls}", expires_in = 7200 }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path.Contains("getwxacodeunlimit", StringComparison.Ordinal))
            {
                QrCalls++;
                _ = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (PermanentErrorCode.HasValue)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"errcode\":{PermanentErrorCode.Value},\"errmsg\":\"invalid page\"}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                if (RejectFirstQrWith40001 && QrCalls == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"errcode\":40001,\"errmsg\":\"invalid credential\"}", Encoding.UTF8, "application/json")
                    };
                }

                byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(pngHeader)
                    {
                        Headers = { ContentType = new("image/png") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
