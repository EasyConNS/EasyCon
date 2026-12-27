#nullable enable
using EasyCon.Capture;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyCon.Server;
using OpenCvSharp;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Tests.Server;

[TestFixture]
public sealed class ServerOwnershipTests
{
    private sealed class StaticSource : IFrameSource
    {
        public bool IsOpened => true;
        public Mat GetMatFrame() => new(1080, 1920, MatType.CV_8UC3, new Scalar(1, 2, 3));
        public void SetProperties(int width, int height) { }
        public void Dispose() { }
    }

    private static string TempDir()
    {
        string dir = Directory.CreateTempSubdirectory("easycon-server-tests-").FullName;
        return dir;
    }

    /// <summary>直连 server API 的客户端统一带鉴权头（/api/v1 全部接口要求 Authorization: Bearer）。</summary>
    private static HttpClient CreateClient(ApiHost host)
    {
        HttpClient client = new() { BaseAddress = new Uri(host.BaseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(ApiAuth.Scheme, ApiAuth.DefaultToken);
        return client;
    }

    private static async Task<JsonDocument> SendJsonAsync(HttpClient client, HttpMethod method, string path, object? body = null)
    {
        using HttpRequestMessage request = new(method, path);
        if (body != null)
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, ApiJson.Options), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{method} {path}: {text}");
        return JsonDocument.Parse(text);
    }

    private static async Task<int> ExpectErrorAsync(HttpClient client, HttpMethod method, string path, string body)
    {
        using HttpRequestMessage request = new(method, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
        Assert.That(response.IsSuccessStatusCode, Is.False);
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(text);
        Assert.That(doc.RootElement.TryGetProperty("error", out _), Is.True);
        return (int)response.StatusCode;
    }

    [Test]
    public async Task RootPage_ServesStaticRunningHtml()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host);

            using HttpResponseMessage response = await client.GetAsync("/").ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/html"));
            string html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.That(html, Does.Contain("伊机控运行中"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task Options_PersistRestore_AndRejectUnknownFields()
    {
        string dir = TempDir();
        string optionsPath = Path.Combine(dir, "server-options.json");
        try
        {
            ServerOptionsDto initial;
            await using (ServerRuntime runtime = new(optionsPath: optionsPath, alertConfigPath: Path.Combine(dir, "alert.json")))
            {
                await using ApiHost host = new(runtime, 0);
                await host.StartAsync(CancellationToken.None);
                using HttpClient client = CreateClient(host);

                using (JsonDocument options = await SendJsonAsync(client, HttpMethod.Get, ApiRoutes.Options))
                {
                    initial = options.RootElement.Deserialize<ServerOptionsDto>(ApiJson.Options)!;
                    Assert.That(initial.OcrProfile, Is.Null);
                }
                using (JsonDocument updated = await SendJsonAsync(client, HttpMethod.Patch, ApiRoutes.Options,
                    new { ocrProfile = "/tmp/profile.json" }))
                {
                    ServerOptionsDto dto = updated.RootElement.Deserialize<ServerOptionsDto>(ApiJson.Options)!;
                    Assert.That(dto.OcrProfile, Is.EqualTo("/tmp/profile.json"));
                }
                int status = await ExpectErrorAsync(client, HttpMethod.Patch, ApiRoutes.Options, """{"unknownField":1}""");
                Assert.That(status, Is.EqualTo(400));
                // 运行选项只接受已知字段：历史字段名同样按未知字段拒绝
                int timingStatus = await ExpectErrorAsync(client, HttpMethod.Patch, ApiRoutes.Options, """{"highResolutionTiming":true}""");
                Assert.That(timingStatus, Is.EqualTo(400), "未知字段必须返回 400");
                Assert.That(File.Exists(optionsPath), Is.True);
            }

            await using (ServerRuntime restored = new(optionsPath: optionsPath, alertConfigPath: Path.Combine(dir, "alert.json")))
            {
                Assert.That(restored.Options().OcrProfile, Is.EqualTo("/tmp/profile.json"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task AlertsConfig_HidesSecret_Persists_AndValidates()
    {
        string dir = TempDir();
        string alertPath = Path.Combine(dir, "alert.json");
        try
        {
            await using (ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"), alertConfigPath: alertPath))
            {
                await using ApiHost host = new(runtime, 0);
                await host.StartAsync(CancellationToken.None);
                using HttpClient client = CreateClient(host);

                AlertConfigDto saved;
                using (JsonDocument response = await SendJsonAsync(client, HttpMethod.Put, ApiRoutes.AlertsConfig, new AlertConfigDto(
                    Timeout: 7,
                    Alerts:
                    [
                        new AlertChannelDto(Id: "hook", Provider: "webhook", Name: "hook", Enable: true,
                            Method: "GET", Url: "http://127.0.0.1:1/hook", Token: "s3cr3t"),
                        new AlertChannelDto(Id: "qq", Provider: "qq", Name: "bot", Enable: false,
                            Qq: new AlertQqSettingsDto(AppId: "app", Secret: "qq-secret", UserOpenId: "user",
                                UserEnabled: true, GroupEnabled: false, AttachImage: true)),
                    ])))
                {
                    saved = response.RootElement.Deserialize<AlertConfigDto>(ApiJson.Options)!;
                    Assert.That(saved.Timeout, Is.EqualTo(7));
                    Assert.That(saved.Alerts!.Count, Is.EqualTo(2));
                    AlertChannelDto qq = saved.Alerts!.Single(c => c.Id == "qq");
                    Assert.That(qq.Qq!.Secret, Is.Null, "明文 QQ secret 不能回传");
                    Assert.That(response.RootElement.GetRawText(), Does.Not.Contain("qq-secret"));
                }

                int invalidTimeout = await ExpectErrorAsync(client, HttpMethod.Put, ApiRoutes.AlertsConfig, """{"timeout":0,"alerts":[]}""");
                Assert.That(invalidTimeout, Is.EqualTo(400));
                int invalidProvider = await ExpectErrorAsync(client, HttpMethod.Put, ApiRoutes.AlertsConfig,
                    """{"timeout":10,"alerts":[{"id":"x","provider":"bogus","name":"x","enable":true}]}""");
                Assert.That(invalidProvider, Is.EqualTo(400));
                int invalidQq = await ExpectErrorAsync(client, HttpMethod.Put, ApiRoutes.AlertsConfig,
                    """{"timeout":10,"alerts":[{"id":"qq","provider":"qq","name":"bot","enable":true,"qq":{}}]}""");
                Assert.That(invalidQq, Is.EqualTo(400));
                Assert.That(File.Exists(alertPath), Is.True);
            }

            await using (ServerRuntime restored = new(optionsPath: Path.Combine(dir, "options.json"), alertConfigPath: alertPath))
            {
                AlertConfigDto dto = restored.Alerts.GetConfig();
                Assert.That(dto.Timeout, Is.EqualTo(7));
                Assert.That(dto.Alerts!.Select(a => a.Id), Is.EqualTo(new[] { "hook", "qq" }));
                Assert.That(restored.Alerts.GetConfig().Alerts!.Single(a => a.Id == "qq").Qq!.Secret, Is.Null);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task AlertsTest_PublishesPerChannelResultsAndSseAlert()
    {
        string dir = TempDir();
        int receiverPort = FreePort();
        using HttpListener receiver = new();
        receiver.Prefixes.Add($"http://127.0.0.1:{receiverPort}/");
        receiver.Start();
        Task receiverLoop = Task.Run(async () =>
        {
            while (receiver.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await receiver.GetContextAsync().ConfigureAwait(false); }
                catch { return; }
                ctx.Response.StatusCode = 200;
                ctx.Response.Close();
            }
        });
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"), alertConfigPath: Path.Combine(dir, "alert.json"));
            runtime.Alerts.SaveConfig(new AlertConfigDto(Timeout: 5, Alerts:
            [
                new AlertChannelDto(Id: "ok-hook", Provider: "webhook", Name: "ok hook", Enable: true,
                    Method: "GET", Url: $"http://127.0.0.1:{receiverPort}/ok"),
                new AlertChannelDto(Id: "bad-hook", Provider: "webhook", Name: "bad hook", Enable: true,
                    Method: "GET", Url: $"http://127.0.0.1:{FreePort()}/fail"),
            ]));
            (Guid subId, System.Threading.Channels.ChannelReader<string> reader) = runtime.Events.Subscribe();
            try
            {
                await using ApiHost host = new(runtime, 0);
                await host.StartAsync(CancellationToken.None);
                using HttpClient client = CreateClient(host);
                using JsonDocument response = await SendJsonAsync(client, HttpMethod.Post, ApiRoutes.AlertsTest,
                    new AlertTestRequest(Message: "hello", Title: "test"));
                AlertTestResultDto result = response.RootElement.Deserialize<AlertTestResultDto>(ApiJson.Options)!;
                Assert.That(result.Ok, Is.False);
                Assert.That(result.Results.Count, Is.EqualTo(2));
                Assert.That(result.Results.Single(r => r.Channel == "ok-hook").Ok, Is.True);
                Assert.That(result.Results.Single(r => r.Channel == "bad-hook").Ok, Is.False);

                List<string> frames = [];
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
                while (!frames.Any(f => f.Contains("event: alert", StringComparison.Ordinal)))
                {
                    string frame = await reader.ReadAsync(cts.Token).ConfigureAwait(false);
                    frames.Add(frame);
                }
                string alertFrame = frames.First(f => f.Contains("event: alert", StringComparison.Ordinal));
                int dataIndex = alertFrame.IndexOf("data: ", StringComparison.Ordinal);
                int lineEnd = alertFrame.IndexOf('\n', dataIndex);
                string json = alertFrame[(dataIndex + 6)..lineEnd].Trim();
                using JsonDocument alert = JsonDocument.Parse(json);
                Assert.That(alert.RootElement.GetProperty("kind").GetString(), Is.EqualTo("alert"));
                Assert.That(alert.RootElement.GetProperty("provider").GetString(), Is.EqualTo("webhook"));
                Assert.That(alert.RootElement.TryGetProperty("ok", out JsonElement ok), Is.True);
                Assert.That(ok.ValueKind, Is.EqualTo(JsonValueKind.True));
                Assert.That(alert.RootElement.TryGetProperty("occurredAt", out _), Is.True);
            }
            finally
            {
                runtime.Events.Unsubscribe(subId);
            }
        }
        finally
        {
            try { receiver.Stop(); receiver.Close(); } catch { }
            try { await receiverLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public void CaptureSnapshot_ReportsServerNormalization()
    {
        using FrameHub hub = new();
        FrameNormalization configured = new(new FrameCrop(0, 0, 1280, 720), Rotation: 90, FrameInterpolation.Linear);
        hub.Connect(new StaticSource(), "unit", configured);
        try
        {
            CaptureSession session = new(hub, new ServerLogService());
            try
            {
                CaptureStateDto state = session.State();
                Assert.That(state.Normalization, Is.Not.Null);
                Assert.That(state.Normalization!.Crop, Is.Not.Null);
                Assert.That(state.Normalization.Crop!.Width, Is.EqualTo(1280));
                Assert.That(state.Normalization.Crop.Height, Is.EqualTo(720));
                Assert.That(state.Normalization.Rotation, Is.EqualTo(90));
                Assert.That(state.Normalization.Interpolation, Is.EqualTo("Linear"));
            }
            finally
            {
                session.Dispose();
            }
        }
        finally
        {
            hub.Disconnect();
        }
    }

    [Test]
    public async Task EvalEndpoint_EvaluatesCodeAndRejectsEmptyCode()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host);

            using (JsonDocument response = await SendJsonAsync(client, HttpMethod.Post, ApiRoutes.Eval,
                new EvalRequestDto("$v = 1 + 1\nPRINT $v")))
            {
                EvalResultDto result = response.RootElement.Deserialize<EvalResultDto>(ApiJson.Options)!;
                Assert.That(result.Ok, Is.True);
                Assert.That(result.Text, Is.EqualTo("2"));
            }
            using (JsonDocument response = await SendJsonAsync(client, HttpMethod.Post, ApiRoutes.Eval,
                new EvalRequestDto("$x = ===")))
            {
                EvalResultDto result = response.RootElement.Deserialize<EvalResultDto>(ApiJson.Options)!;
                Assert.That(result.Ok, Is.False);
                Assert.That(result.Text, Does.Contain("编译失败"));
            }
            int status = await ExpectErrorAsync(client, HttpMethod.Post, ApiRoutes.Eval, """{"code":""}""");
            Assert.That(status, Is.EqualTo(400));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    [Test]
    public async Task QqEndpoints_VerifyRedactsSecret_AndBindStatusCancel()
    {
        string dir = TempDir();
        bool blockToken = false;
        using HttpClient alertHttp = new(new DelegateHttpHandler(async (request, ct) =>
        {
            if (blockToken)
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("invalid qq-secret", Encoding.UTF8, "text/plain"),
            };
        }));
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), alertHttp: alertHttp);
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient client = CreateClient(host);

            int missing = await ExpectErrorAsync(client, HttpMethod.Post, ApiRoutes.AlertsQqVerify,
                """{"appId":"","secret":""}""");
            Assert.That(missing, Is.EqualTo(400));

            using (HttpRequestMessage request = new(HttpMethod.Post, ApiRoutes.AlertsQqVerify)
            {
                Content = new StringContent(JsonSerializer.Serialize(
                    new AlertQqVerifyRequest("app", "qq-secret"), ApiJson.Options), Encoding.UTF8, "application/json"),
            })
            using (HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false))
            {
                string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.That((int)response.StatusCode, Is.EqualTo(400));
                Assert.That(text, Does.Not.Contain("qq-secret"));
                using JsonDocument error = JsonDocument.Parse(text);
                string message = error.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
                Assert.That(message, Does.Contain("[已隐藏]"));
            }

            int invalidKind = await ExpectErrorAsync(client, HttpMethod.Post, ApiRoutes.AlertsQqBind,
                """{"appId":"app","secret":"qq-secret","targetKind":"bogus"}""");
            Assert.That(invalidKind, Is.EqualTo(400));

            blockToken = true;
            AlertQqBindStatusDto started;
            using (JsonDocument response = await SendJsonAsync(client, HttpMethod.Post, ApiRoutes.AlertsQqBind,
                new AlertQqBindRequest("app", "qq-secret", "user")))
            {
                started = response.RootElement.Deserialize<AlertQqBindStatusDto>(ApiJson.Options)!;
                Assert.That(started.OperationId, Is.Not.Empty);
                Assert.That(started.State, Is.EqualTo("running"));
                Assert.That(started.TargetKind, Is.EqualTo("user"));
            }
            using (HttpRequestMessage request = new(HttpMethod.Get, $"{ApiRoutes.AlertsQqBind}/{started.OperationId}"))
            using (HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                AlertQqBindStatusDto status = JsonSerializer.Deserialize<AlertQqBindStatusDto>(
                    await response.Content.ReadAsStringAsync().ConfigureAwait(false), ApiJson.Options)!;
                Assert.That(status.State, Is.EqualTo("running"));
            }

            await SendJsonAsync(client, HttpMethod.Post, $"{ApiRoutes.AlertsQqBind}/{started.OperationId}/cancel");
            Task? bindTask = runtime.Alerts.QqBindTask(started.OperationId);
            Assert.That(bindTask, Is.Not.Null);
            await bindTask!.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            using (HttpRequestMessage request = new(HttpMethod.Get, $"{ApiRoutes.AlertsQqBind}/{started.OperationId}"))
            using (HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                AlertQqBindStatusDto status = JsonSerializer.Deserialize<AlertQqBindStatusDto>(
                    await response.Content.ReadAsStringAsync().ConfigureAwait(false), ApiJson.Options)!;
                Assert.That(status.State, Is.EqualTo("cancelled"));
            }

            int unknown = await ExpectErrorAsync(client, HttpMethod.Get, $"{ApiRoutes.AlertsQqBind}/does-not-exist", "");
            Assert.That(unknown, Is.EqualTo(404));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static int FreePort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}