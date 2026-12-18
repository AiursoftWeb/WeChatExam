using System.Text.Json;
using Aiursoft.WeChatExam.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SKIT.FlurlHttpClient;
using SKIT.FlurlHttpClient.Wechat.Api;
using SKIT.FlurlHttpClient.Wechat.Api.Models;

namespace Aiursoft.WeChatExam.Services;

public sealed record MiniProgramQrCodeResult(byte[] ImageBytes, string ContentType);

public interface IMiniProgramQrCodeService
{
    Task<MiniProgramQrCodeResult> GenerateUnlimitedQrCodeAsync(
        string scene,
        string pagePath = "pages/index/index",
        string envVersion = "release",
        int width = 430,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Generates unlimited WeChat Mini Program QR codes (<c>wxa/getwxacodeunlimit</c>)
/// using the shared stable access-token cache. Never logs URLs containing access tokens.
/// </summary>
public class MiniProgramQrCodeService(
    IOptions<AppSettings> options,
    IHttpClientFactory httpClientFactory,
    VirtualPaymentAccessTokenService accessTokens,
    IMemoryCache cache) : IMiniProgramQrCodeService
{
    public static readonly IReadOnlySet<string> AllowedPages = new HashSet<string>(StringComparer.Ordinal)
    {
        "pages/index/index",
        "pages/realexam/schoollist",
    };

    public static readonly IReadOnlySet<string> AllowedEnvironments = new HashSet<string>(StringComparer.Ordinal)
    {
        "release",
        "trial",
        "develop",
    };

    public async Task<MiniProgramQrCodeResult> GenerateUnlimitedQrCodeAsync(
        string scene,
        string pagePath = "pages/index/index",
        string envVersion = "release",
        int width = 430,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scene) || scene.Length > 32)
            throw new ArgumentException("Scene must be 1 to 32 characters.", nameof(scene));

        var settings = options.Value;
        if (!settings.WeChatEnabled || string.IsNullOrWhiteSpace(settings.WeChat.AppId) ||
            string.IsNullOrWhiteSpace(settings.WeChat.AppSecret))
        {
            throw new InvalidOperationException("WeChat Mini Program credentials are not configured.");
        }

        var normalizedPage = AllowedPages.Contains(pagePath) ? pagePath : "pages/index/index";
        var normalizedEnv = AllowedEnvironments.Contains(envVersion) ? envVersion : "release";
        var clampedWidth = Math.Clamp(width, 280, 1280);

        var cacheKey = $"wxacode:{settings.WeChat.AppId}:{normalizedEnv}:{normalizedPage}:{clampedWidth}:{scene}";
        if (cache.TryGetValue<MiniProgramQrCodeResult>(cacheKey, out var cached) && cached != null)
        {
            return cached;
        }

        var result = await FetchWithTokenRetryAsync(
            settings.WeChat.AppId, scene, normalizedPage, normalizedEnv, clampedWidth, cancellationToken);
        cache.Set(cacheKey, result, TimeSpan.FromMinutes(15));
        return result;
    }

    private async Task<MiniProgramQrCodeResult> FetchWithTokenRetryAsync(
        string appId,
        string scene,
        string pagePath,
        string envVersion,
        int width,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var accessToken = await accessTokens.GetAsync(appId, cancellationToken);
            using var client = CreateClient(appId);
            WxaGetWxaCodeUnlimitResponse response;
            try
            {
                response = await client.ExecuteWxaGetWxaCodeUnlimitAsync(new WxaGetWxaCodeUnlimitRequest
                {
                    AccessToken = accessToken,
                    Scene = scene,
                    PagePath = pagePath,
                    EnvironmentVersion = envVersion,
                    Width = width,
                    RequireCheckPath = false,
                }, cancellationToken);
            }
            catch (CommonException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (CommonException)
            {
                throw new InvalidOperationException("WeChat QR code request failed.");
            }

            var rawBytes = response.GetRawBytes();
            if (TryDetectImageContentType(rawBytes, out var contentType))
            {
                return new MiniProgramQrCodeResult(rawBytes, contentType);
            }

            var errorCode = TryReadWeChatErrorCode(rawBytes);
            if (attempt == 0 && errorCode is 40001 or 40014 or 42001)
            {
                await accessTokens.ForgetRejectedAsync(appId, accessToken, cancellationToken);
                continue;
            }

            throw new InvalidOperationException(errorCode.HasValue
                ? $"WeChat rejected the QR code request (code {errorCode.Value})."
                : "WeChat returned an unexpected QR code response.");
        }

        throw new InvalidOperationException("WeChat QR code request failed after token refresh.");
    }

    private QrCodeClient CreateClient(string appId)
    {
        var http = httpClientFactory.CreateClient(nameof(MiniProgramQrCodeService));
        http.Timeout = TimeSpan.FromSeconds(15);
        return new QrCodeClient(new WechatApiClientOptions { AppId = appId }, http);
    }

    internal static bool TryDetectImageContentType(byte[]? bytes, out string contentType)
    {
        contentType = string.Empty;
        if (bytes == null || bytes.Length < 4) return false;
        // PNG magic: 89 50 4E 47
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            contentType = "image/png";
            return true;
        }
        // JPEG magic: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            contentType = "image/jpeg";
            return true;
        }

        return false;
    }

    private static int? TryReadWeChatErrorCode(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("errcode", out var errCode) && errCode.TryGetInt32(out var code))
            {
                return code;
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON error bodies.
        }

        return null;
    }

    private sealed class QrCodeClient(WechatApiClientOptions settings, HttpClient http) : WechatApiClient(settings, http);
}
