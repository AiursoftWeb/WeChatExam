using System.Buffers.Text;
using System.Text;
using Aiursoft.WeChatExam.Entities;

namespace Aiursoft.WeChatExam.Services;

/// <summary>
/// Encodes and decodes WeChat unlimited mini-program QR code <c>scene</c> parameters.
/// WeChat restricts <c>scene</c> to 1..32 visible ASCII characters:
/// <c>[0-9a-zA-Z!#$&amp;'()*+,/:;=?@-._~]</c>.
/// Short ASCII coupon codes encode directly as <c>c=CODE</c>; Chinese or long codes
/// encode as <c>k=&lt;22-char Base64Url coupon Guid&gt;</c> (24 ASCII chars).
/// </summary>
public static class ReferralSceneCodec
{
    private const int MaxWeChatSceneLength = 32;
    private const string DirectPrefix = "c=";
    private const string TokenPrefix = "k=";

    public static bool CanEncodeDirectCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var trimmed = code.Trim();
        if (trimmed.Length == 0 || trimmed.Length + DirectPrefix.Length > MaxWeChatSceneLength)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (!IsSafeSceneValueChar(ch))
            {
                return false;
            }
        }

        return true;
    }

    public static string BuildScene(Coupon coupon)
    {
        ArgumentNullException.ThrowIfNull(coupon);
        if (CanEncodeDirectCode(coupon.Code))
        {
            return $"{DirectPrefix}{coupon.Code.Trim()}";
        }

        return $"{TokenPrefix}{EncodeGuidToken(coupon.Id)}";
    }

    public static string EncodeGuidToken(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryDecodeGuidToken(string? token, out Guid id)
    {
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var trimmed = token.Trim();
        if (trimmed.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            trimmed = trimmed[TokenPrefix.Length..];
        }

        if (trimmed.Length != 22) return false;
        Span<byte> bytes = stackalloc byte[16];
        if (!Base64Url.TryDecodeFromChars(trimmed.AsSpan(), bytes, out var written) || written != 16)
        {
            return false;
        }

        id = new Guid(bytes);
        return true;
    }

    public static bool TryDecodePrefixedCouponToken(string? codeOrToken, out Guid id)
    {
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(codeOrToken)) return false;
        var trimmed = codeOrToken.Trim();
        if (!trimmed.StartsWith(TokenPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return TryDecodeGuidToken(trimmed[TokenPrefix.Length..], out id);
    }

    public static string SanitizeFileNameSegment(string? input, string fallback = "export")
    {
        if (string.IsNullOrWhiteSpace(input)) return fallback;
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }

            if (sb.Length >= 40) break;
        }

        var cleaned = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    private static bool IsSafeSceneValueChar(char ch) =>
        ch is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
            or '-' or '_' or '.' or '~';
}
