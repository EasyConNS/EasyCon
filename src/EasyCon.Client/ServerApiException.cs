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