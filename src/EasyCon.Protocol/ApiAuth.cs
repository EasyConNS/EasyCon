#nullable enable

namespace EasyCon.Protocol;

/// <summary>
/// UI/Server 请求鉴权约定：请求头 <c>Authorization: Bearer &lt;token&gt;</c>。
/// 客户端与服务端共用本文件的常量，避免两边各写一份字符串。
/// 当前为临时方案：token 写死（见 <see cref="DefaultToken"/>），不读环境变量；签发/过期/刷新后续再研究。
/// </summary>
public static class ApiAuth
{
    /// <summary>鉴权请求头名（标准 Authorization 头）。</summary>
    public const string HeaderName = "Authorization";

    /// <summary>鉴权方案名（标准 Bearer）。</summary>
    public const string Scheme = "Bearer";

    /// <summary>租约身份请求头：携带已激活的 ownerId（easycon-owner-&lt;32hex&gt;）。</summary>
    public const string OwnerHeaderName = "X-EasyCon-Owner";

    /// <summary>临时固定 token；仅用于本地联调，不代表任何安全强度。</summary>
    public const string DefaultToken = "easycon-token-test";

    /// <summary>构造 <c>Authorization</c> 头的完整值（<c>Bearer &lt;token&gt;</c>）。</summary>
    public static string BuildHeaderValue(string token) => $"{Scheme} {token}";

    /// <summary>
    /// 从 <c>Authorization</c> 头值中取出 token；头缺失或不是 <c>Bearer &lt;token&gt;</c> 形式时返回 false。
    /// </summary>
    public static bool TryParseBearer(string? headerValue, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(headerValue)) return false;
        string value = headerValue.Trim();
        if (!value.StartsWith(Scheme + " ", StringComparison.OrdinalIgnoreCase)) return false;
        string candidate = value[(Scheme.Length + 1)..].Trim();
        if (candidate.Length == 0) return false;
        token = candidate;
        return true;
    }
}