#nullable enable

using EasyCon.Protocol;
using System.Net;
using System.Text.Json;

namespace EasyCon.Client;

/// <summary>服务端结构化错误（ApiErrorEnvelope）；程序逻辑只看 <see cref="Code"/>。</summary>
public sealed class ServerApiException : Exception
{
    public string Code { get; }
    public HttpStatusCode? StatusCode { get; }
    public JsonElement? Details { get; }

    /// <summary>错误详情 <c>details.heldBy</c> 中的当前持有方标识；不存在或类型不符时返回 null。</summary>
    public string? HeldBy
    {
        get
        {
            if (Details is { ValueKind: JsonValueKind.Object } details
                && details.TryGetProperty("heldBy", out JsonElement value)
                && value.ValueKind == JsonValueKind.String)
                return value.GetString();
            return null;
        }
    }

    public ServerApiException(string code, string message, HttpStatusCode? statusCode = null, JsonElement? details = null)
        : base(message)
    {
        Code = code;
        StatusCode = statusCode;
        Details = details;
    }

    public static ServerApiException FromResponse(HttpStatusCode statusCode, string body)
    {
        try
        {
            ApiErrorEnvelope? envelope = JsonSerializer.Deserialize<ApiErrorEnvelope>(body, ApiJson.Options);
            if (envelope?.Error != null)
            {
                JsonElement? details = null;
                if (envelope.Error.Details != null)
                    details = JsonSerializer.SerializeToElement(envelope.Error.Details, ApiJson.Options);
                return new ServerApiException(envelope.Error.Code, envelope.Error.Message, statusCode, details);
            }
        }
        catch (JsonException)
        {
        }
        return new ServerApiException("internal", $"服务端返回错误 ({(int)statusCode})", statusCode);
    }
}