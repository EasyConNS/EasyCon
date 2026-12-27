#nullable enable

using EasyCon.Protocol;
using System.Security.Cryptography;
using System.Text;

namespace EasyCon.Server;

/// <summary>
/// 请求鉴权闸门：服务端在路由之前统一校验 <c>Authorization: Bearer &lt;token&gt;</c>，
/// 覆盖范围与豁免端点集中在本类（<see cref="DefaultProtectedPathPrefixes"/> 与 <see cref="McpRequiresAuthByDefault"/>）。
/// 将来要把 <c>/mcp</c> 纳入校验，只需把 <see cref="McpRequiresAuthByDefault"/> 改成 true（一处开关）。
/// </summary>
public sealed class ApiAuthGate
{
    /// <summary>默认受保护的路径前缀：<c>/api/v1</c> 下的全部接口（含 SSE 与 WebSocket 握手）。</summary>
    public static readonly IReadOnlyList<string> DefaultProtectedPathPrefixes = [ApiRoutes.Prefix];

    /// <summary>
    /// 同端口 MCP 端点（<c>/mcp</c>）是否也纳入鉴权。本轮为 false（/mcp 暂不校验，保证既有 MCP 客户端免改动）。
    /// </summary>
    public const bool McpRequiresAuthByDefault = false;

    private readonly string _expectedToken;
    private readonly IReadOnlyList<string> _protectedPathPrefixes;
    private readonly bool _mcpRequiresAuth;

    /// <param name="token">期望的 token；为空视为拒绝一切请求。</param>
    /// <param name="protectedPathPrefixes">受保护路径前缀；为空时用 <see cref="DefaultProtectedPathPrefixes"/>。</param>
    /// <param name="mcpRequiresAuth">/mcp 是否纳入鉴权。</param>
    public ApiAuthGate(string token, IReadOnlyList<string>? protectedPathPrefixes = null, bool mcpRequiresAuth = McpRequiresAuthByDefault)
    {
        _expectedToken = token ?? string.Empty;
        _protectedPathPrefixes = protectedPathPrefixes ?? DefaultProtectedPathPrefixes;
        _mcpRequiresAuth = mcpRequiresAuth;
    }

    /// <summary>该路径是否需要鉴权。</summary>
    public bool RequiresAuth(string path)
    {
        if (IsMcpPath(path)) return _mcpRequiresAuth;
        foreach (string prefix in _protectedPathPrefixes)
        {
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            if (path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>校验 <c>Authorization</c> 头值；缺失或 token 不匹配返回 false。</summary>
    public bool IsAuthorized(string? authorizationHeader)
    {
        if (_expectedToken.Length == 0) return false;
        if (!ApiAuth.TryParseBearer(authorizationHeader, out string token)) return false;
        byte[] expected = Encoding.UTF8.GetBytes(_expectedToken);
        byte[] actual = Encoding.UTF8.GetBytes(token);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static bool IsMcpPath(string path)
        => path.Equals(ApiRoutes.Mcp, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(ApiRoutes.Mcp + "/", StringComparison.OrdinalIgnoreCase);
}