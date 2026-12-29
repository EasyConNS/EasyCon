#nullable enable
using EasyCon.Protocol;
using EasyCon.Server;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Tests.Server;

/// <summary>
/// 请求鉴权头：/api/v1 全部接口（含 SSE 与 WebSocket 握手）校验 <c>Authorization: Bearer &lt;token&gt;</c>，
/// 缺失或 token 不匹配返回 401 + 协议错误信封；/mcp 本轮不校验，既有 MCP 客户端免改动。
/// token 写死在 <see cref="ApiAuth.DefaultToken"/>，不读任何环境变量。
/// </summary>
[TestFixture]
public sealed class ApiAuthTests
{
    private static string TempDir()
    {
        string dir = Directory.CreateTempSubdirectory("easycon-auth-tests-").FullName;
        return dir;
    }

    private static HttpClient CreateClient(ApiHost host, string? token)
    {
        HttpClient client = new() { BaseAddress = new Uri(host.BaseUrl) };
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(ApiAuth.Scheme, token);
        }
        return client;
    }

    private static async Task<ApiErrorEnvelope> ReadErrorAsync(HttpResponseMessage response)
    {
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        ApiErrorEnvelope? envelope = JsonSerializer.Deserialize<ApiErrorEnvelope>(text, ApiJson.Options);
        Assert.That(envelope, Is.Not.Null, $"响应体不是协议错误信封: {text}");
        return envelope!;
    }

    private static StringContent CreateMcpInitialize()
    {
        string body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-03-26",
                capabilities = new { },
                clientInfo = new { name = "auth-test", version = "0" },
            },
        });
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    [Test]
    public async Task Api_WithoutAuthorizationHeader_Returns401ErrorEnvelope()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host, null);

            using HttpResponseMessage response = await client.GetAsync(ApiRoutes.Health).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            ApiErrorEnvelope envelope = await ReadErrorAsync(response).ConfigureAwait(false);
            Assert.That(envelope.Error.Code, Is.EqualTo(ApiErrorCodes.Unauthorized));
            Assert.That(envelope.Error.Message, Is.Not.Empty);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Api_WithWrongToken_Returns401ErrorEnvelope()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host, "wrong-token");

            using HttpResponseMessage response = await client.GetAsync(ApiRoutes.Snapshot).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            ApiErrorEnvelope envelope = await ReadErrorAsync(response).ConfigureAwait(false);
            Assert.That(envelope.Error.Code, Is.EqualTo(ApiErrorCodes.Unauthorized));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Api_WithCorrectToken_Succeeds()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host, ApiAuth.DefaultToken);

            using (HttpResponseMessage health = await client.GetAsync(ApiRoutes.Health).ConfigureAwait(false))
            {
                Assert.That(health.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                string text = await health.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That(text, Does.Contain("easycon"));
            }
            using (HttpResponseMessage snapshot = await client.GetAsync(ApiRoutes.Snapshot).ConfigureAwait(false))
            {
                Assert.That(snapshot.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Sse_WithoutToken_Returns401_AndWithToken_OpensEventStream()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);

            using (HttpClient anonymous = CreateClient(host, null))
            {
                using HttpResponseMessage response = await anonymous.GetAsync(ApiRoutes.Events).ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            }

            using (HttpClient authorized = CreateClient(host, ApiAuth.DefaultToken))
            using (CancellationTokenSource cts = new(TimeSpan.FromSeconds(10)))
            {
                using HttpRequestMessage request = new(HttpMethod.Get, ApiRoutes.Events);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                using HttpResponseMessage response = await authorized
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/event-stream"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task WebSocketHandshake_WithoutToken_IsRejected_AndWithToken_Connects()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            Uri wsUri = new($"ws://127.0.0.1:{host.Port}{ApiRoutes.CaptureStream}");

            using (ClientWebSocket rejected = new())
            using (CancellationTokenSource rejectCts = new(TimeSpan.FromSeconds(15)))
            {
                await Assert.ThrowsAsync<WebSocketException>(async () =>
                    await rejected.ConnectAsync(wsUri, rejectCts.Token).ConfigureAwait(false));
            }

            using ClientWebSocket accepted = new();
            using CancellationTokenSource acceptCts = new(TimeSpan.FromSeconds(15));
            accepted.Options.SetRequestHeader(ApiAuth.HeaderName, ApiAuth.BuildHeaderValue(ApiAuth.DefaultToken));
            await accepted.ConnectAsync(wsUri, acceptCts.Token).ConfigureAwait(false);
            Assert.That(accepted.State, Is.EqualTo(WebSocketState.Open));
            // 服务端只单向推帧，不回握手关闭帧：用 CloseOutputAsync 避免等待对端响应。
            using CancellationTokenSource closeCts = new(TimeSpan.FromSeconds(15));
            await accepted.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Mcp_WithoutToken_StaysAccessible()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host, null);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

            using HttpResponseMessage response = await client.PostAsync(ApiRoutes.Mcp, CreateMcpInitialize()).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(text, Does.Contain("easycon-server"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Mcp_CanBeProtectedBySingleConfigurationSwitch()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0, mcpRequiresAuth: true);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host, null);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

            using HttpResponseMessage response = await client.PostAsync(ApiRoutes.Mcp, CreateMcpInitialize()).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            ApiErrorEnvelope envelope = await ReadErrorAsync(response).ConfigureAwait(false);
            Assert.That(envelope.Error.Code, Is.EqualTo(ApiErrorCodes.Unauthorized));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Token_FromEnvironmentVariable_IsIgnored_ServerKeepsHardcodedToken()
    {
        const string variable = "EASYCON_API_TOKEN";
        string? original = Environment.GetEnvironmentVariable(variable);
        string dir = TempDir();
        try
        {
            Environment.SetEnvironmentVariable(variable, "token-from-environment");
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);

            using (HttpClient client = CreateClient(host, "token-from-environment"))
            {
                using HttpResponseMessage response = await client.GetAsync(ApiRoutes.Health).ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized),
                    "服务端不应接受环境变量提供的 token");
            }

            using (HttpClient client = CreateClient(host, ApiAuth.DefaultToken))
            {
                using HttpResponseMessage response = await client.GetAsync(ApiRoutes.Health).ConfigureAwait(false);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public void AuthHeader_Conventions_RoundTrip()
    {
        Assert.That(ApiAuth.BuildHeaderValue(ApiAuth.DefaultToken), Is.EqualTo("Bearer easycon-token-test"));
        Assert.That(ApiAuth.TryParseBearer("Bearer easycon-token-test", out string token), Is.True);
        Assert.That(token, Is.EqualTo(ApiAuth.DefaultToken));
        Assert.That(ApiAuth.TryParseBearer("easycon-token-test", out _), Is.False);
        Assert.That(ApiAuth.TryParseBearer("Bearer ", out _), Is.False);
        Assert.That(ApiAuth.TryParseBearer(null, out _), Is.False);
    }
}