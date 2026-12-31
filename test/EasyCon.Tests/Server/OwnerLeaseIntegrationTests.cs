#nullable enable
using EasyCon.Protocol;
using EasyCon.Server;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Tests.Server;

/// <summary>
/// 租约接口端到端契约测试：LeaseTable 生命周期、HTTP 双因子矩阵、MCU owner 独占与释放回收、
/// pad WS owner 握手/cmd/keepalive、全局音频端点非 owner 可达。
/// </summary>
[TestFixture]
public sealed class OwnerLeaseIntegrationTests
{
    private static string TempDir() => Directory.CreateTempSubdirectory("easycon-owner-tests-").FullName;

    private static HttpClient CreateClient(ApiHost host, string? ownerId = null)
    {
        HttpClient client = new() { BaseAddress = new Uri(host.BaseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(ApiAuth.Scheme, ApiAuth.DefaultToken);
        if (ownerId != null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, ownerId);
        }
        return client;
    }

    private static async Task<LeaseDto> AcquireLeaseAsync(ApiHost host, string? reuse = null)
    {
        using HttpClient client = CreateClient(host);
        using HttpResponseMessage response = await client.PostAsJsonAsync(ApiRoutes.Leases, new LeaseAcquireRequest(reuse)).ConfigureAwait(false);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        LeaseDto? lease = await response.Content.ReadFromJsonAsync<LeaseDto>().ConfigureAwait(false);
        Assert.That(lease, Is.Not.Null);
        Assert.That(lease!.OwnerId, Is.Not.Empty);
        return lease;
    }

    private static async Task<ApiErrorEnvelope> ReadErrorAsync(HttpResponseMessage response)
    {
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        ApiErrorEnvelope? envelope = JsonSerializer.Deserialize<ApiErrorEnvelope>(text, ApiJson.Options);
        Assert.That(envelope, Is.Not.Null, $"非协议错误信封: {text}");
        return envelope!;
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket socket, TimeSpan timeout)
    {
        using CancellationTokenSource cts = new(timeout);
        byte[] buffer = new byte[65536];
        using MemoryStream ms = new();
        while (true)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, cts.Token).ConfigureAwait(false);
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text), "期望文本 JSON 帧");
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static async Task<JsonElement> ReceiveJsonMatchingAsync(ClientWebSocket socket, Func<JsonElement, bool> predicate, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            Assert.That(remaining, Is.GreaterThan(TimeSpan.Zero), "等待匹配 WS 帧超时");
            string text = await ReceiveTextAsync(socket, remaining).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement root = doc.RootElement.Clone();
            if (predicate(root))
                return root;
        }
    }

    private static async Task SendTextAsync(ClientWebSocket socket, string text)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
    }

    private static string ToWsUrl(ApiHost host, string wsUrlOrPath)
    {
        if (Uri.TryCreate(wsUrlOrPath, UriKind.Absolute, out Uri? absolute))
            return $"ws://127.0.0.1:{host.Port}{absolute.PathAndQuery}";
        return $"ws://127.0.0.1:{host.Port}{(wsUrlOrPath.StartsWith('/') ? wsUrlOrPath : "/" + wsUrlOrPath)}";
    }

    private static ClientWebSocket CreateOwnerSocket(string ownerId)
    {
        ClientWebSocket socket = new();
        socket.Options.SetRequestHeader(ApiAuth.HeaderName, ApiAuth.BuildHeaderValue(ApiAuth.DefaultToken));
        socket.Options.SetRequestHeader(ApiAuth.OwnerHeaderName, ownerId);
        return socket;
    }

    [Test]
    public void LeaseTable_AcquireTouchReuseSweepAndRelease()
    {
        LeaseTable table = new(TimeSpan.FromMinutes(10));
        Assert.That(table.Ttl, Is.EqualTo(TimeSpan.FromMinutes(10)));
        List<string> released = new();
        table.Released += id => released.Add(id);

        Assert.That(table.TryAcquire(null, out LeaseDto lease1, out string? err1), Is.True, err1);
        Assert.That(lease1.TtlMs, Is.EqualTo(TimeSpan.FromMinutes(10).TotalMilliseconds));
        Assert.That(table.IsActive(lease1.OwnerId), Is.True);
        Assert.That(table.Active(), Has.Count.EqualTo(1));

        Assert.That(table.TryAcquire(lease1.OwnerId, out LeaseDto reused, out string? reuseErr), Is.True, reuseErr);
        Assert.That(reused.OwnerId, Is.EqualTo(lease1.OwnerId), "reuse 应续签同一 ownerId");
        Assert.That(table.Active(), Has.Count.EqualTo(1));

        Assert.That(table.TryAcquire("easycon-owner-" + new string('f', 32), out _, out string? badReuse), Is.False);
        Assert.That(badReuse, Is.EqualTo(ApiErrorCodes.OwnerExpired));

        DateTimeOffset beforeTouch = table.Get(lease1.OwnerId)!.LastSeenAt;
        DateTimeOffset touchAt = DateTimeOffset.UtcNow.AddSeconds(5);
        // Touch 内部用当前时间刷新，验证 LastSeenAt 单调不减。
        table.Touch(lease1.OwnerId);
        Assert.That(table.Get(lease1.OwnerId)!.LastSeenAt, Is.GreaterThanOrEqualTo(beforeTouch));

        int swept = table.SweepExpired(touchAt.AddMinutes(20));
        Assert.That(swept, Is.GreaterThanOrEqualTo(1));
        Assert.That(table.IsActive(lease1.OwnerId), Is.False);
        Assert.That(released, Does.Contain(lease1.OwnerId));

        Assert.That(table.TryAcquire(lease1.OwnerId, out _, out string? expiredErr), Is.False);
        Assert.That(expiredErr, Is.EqualTo(ApiErrorCodes.OwnerExpired));

        Assert.That(table.TryAcquire(null, out LeaseDto lease2, out _), Is.True);
        Assert.That(table.Release(lease2.OwnerId), Is.True);
        Assert.That(table.Release(lease2.OwnerId), Is.False, "重复释放幂等返回 false");
        Assert.That(table.Active(), Is.Empty);
    }

    [Test]
    public async Task LeasesHttp_AcquireReuseListRelease_AndInvalidReuseRejected()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);

            using (HttpClient anon = new() { BaseAddress = new Uri(host.BaseUrl) })
            using (HttpResponseMessage unauth = await anon.PostAsync(ApiRoutes.Leases, new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                Assert.That(unauth.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            }

            using HttpClient client = CreateClient(host);
            using (HttpResponseMessage healthResp = await client.GetAsync(ApiRoutes.Health))
            {
                Assert.That(healthResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                HealthResponse? health = await healthResp.Content.ReadFromJsonAsync<HealthResponse>();
                Assert.That(health?.SupportsOwner, Is.True, "health.supportsOwner 必须为 true");
            }

            LeaseDto lease1 = await AcquireLeaseAsync(host);
            LeaseDto lease2 = await AcquireLeaseAsync(host);
            Assert.That(lease2.OwnerId, Is.Not.EqualTo(lease1.OwnerId));

            using (HttpResponseMessage listResp = await client.GetAsync(ApiRoutes.Leases))
            {
                Assert.That(listResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                LeaseListDto? list = await listResp.Content.ReadFromJsonAsync<LeaseListDto>();
                Assert.That(list?.Active.Select(l => l.OwnerId), Is.SupersetOf(new[] { lease1.OwnerId, lease2.OwnerId }));
            }

            LeaseDto reused = await AcquireLeaseAsync(host, lease1.OwnerId);
            Assert.That(reused.OwnerId, Is.EqualTo(lease1.OwnerId));

            using (HttpResponseMessage badReuse = await client.PostAsJsonAsync(ApiRoutes.Leases, new LeaseAcquireRequest("easycon-owner-" + new string('a', 32))))
            {
                Assert.That(badReuse.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That((await ReadErrorAsync(badReuse)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerExpired));
            }

            using (HttpResponseMessage snapResp = await client.GetAsync(ApiRoutes.Snapshot))
            {
                Assert.That(snapResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                ServerSnapshotDto? snap = await snapResp.Content.ReadFromJsonAsync<ServerSnapshotDto>();
                Assert.That(snap?.Server.SupportsOwner, Is.True);
                Assert.That(snap?.Leases, Is.Not.Null);
                Assert.That(snap!.Leases!.Active.Any(l => l.OwnerId == lease1.OwnerId), Is.True);
            }

            // 释放必须携带与目标租约一致的 owner 头：无头请求一律拒绝（堵住匿名释放他人租约的漏洞）。
            using (HttpRequestMessage delNoOwner = new(HttpMethod.Delete, ApiRoutes.LeasesCurrent))
            {
                using HttpResponseMessage delResp = await client.SendAsync(delNoOwner);
                Assert.That(delResp.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That((await ReadErrorAsync(delResp)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing));
            }
            Assert.That(runtime.Leases.IsActive(lease1.OwnerId), Is.True, "匿名释放被拒后租约必须仍活跃");

            using (HttpRequestMessage del = new(HttpMethod.Delete, ApiRoutes.LeasesCurrent))
            {
                del.Headers.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, lease1.OwnerId);
                using HttpResponseMessage delResp = await client.SendAsync(del);
                Assert.That(delResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), await delResp.Content.ReadAsStringAsync());
            }

            using (HttpRequestMessage staleSse = new(HttpMethod.Get, ApiRoutes.Events))
            {
                staleSse.Headers.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, lease1.OwnerId);
                using HttpResponseMessage staleResp = await client.SendAsync(staleSse, HttpCompletionOption.ResponseHeadersRead);
                Assert.That(staleResp.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That((await ReadErrorAsync(staleResp)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerExpired));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task RequiresOwnerMatrix_MissingOrExpiredOwnerRejected_SystemEndpointsOpen()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);
            using HttpClient client = CreateClient(host);

            (HttpMethod Method, string Path, string? Body)[] protectedCases =
            [
                (HttpMethod.Get, ApiRoutes.McuPorts, null),
                (HttpMethod.Post, ApiRoutes.McuConnect, "{\"endpoint\":\"mock\"}"),
                (HttpMethod.Post, ApiRoutes.McuDisconnect, "{}"),
                (HttpMethod.Post, ApiRoutes.McuCommand, "{\"op\":\"get-version\"}"),
                (HttpMethod.Get, ApiRoutes.CaptureSources, null),
                (HttpMethod.Post, ApiRoutes.CaptureConnect, "{\"sourceId\":\"fake\"}"),
                (HttpMethod.Post, ApiRoutes.CaptureDisconnect, "{}"),
                (HttpMethod.Get, ApiRoutes.Events, null),
                (HttpMethod.Get, ApiRoutes.Runs, null),
                (HttpMethod.Get, ApiRoutes.RunsCurrent, null),
                (HttpMethod.Get, ApiRoutes.Runs + "/sample", null),
                (HttpMethod.Post, ApiRoutes.Runs, "{\"sourceKind\":\"inline\",\"content\":\"WAIT 1\"}"),
                (HttpMethod.Post, ApiRoutes.RunsCurrentStop, null),
                (HttpMethod.Delete, ApiRoutes.LeasesCurrent, null),
                (HttpMethod.Post, ApiRoutes.PadCurrent, "{}"),
            ];

            foreach ((HttpMethod method, string path, string? body) in protectedCases)
            {
                using HttpRequestMessage request = new(method, path);
                if (body != null)
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), $"{method} {path} 无 owner 应 409");
                Assert.That((await ReadErrorAsync(response)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing), $"{method} {path}");
            }

            string ghostOwner = "easycon-owner-" + new string('e', 32);
            foreach ((HttpMethod method, string path, string? body) in protectedCases.Take(5))
            {
                using HttpRequestMessage request = new(method, path);
                request.Headers.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, ghostOwner);
                if (body != null)
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), $"{method} {path} 伪造 owner 应 409");
                Assert.That((await ReadErrorAsync(response)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerExpired));
            }

            foreach (string path in new[] { ApiRoutes.Snapshot, ApiRoutes.Options,
                         ApiRoutes.AlertsConfig, ApiRoutes.AudioDevices, ApiRoutes.AudioLabels })
            {
                using HttpResponseMessage response = await client.GetAsync(path);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"GET {path} 不应要求 owner: {await response.Content.ReadAsStringAsync()}");
            }

            using (HttpResponseMessage audioDisconnect = await client.PostAsync(ApiRoutes.AudioDisconnect, new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                Assert.That(audioDisconnect.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }
            using (HttpResponseMessage audioExplain = await client.GetAsync(ApiRoutes.AudioStream))
            {
                Assert.That(audioExplain.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(await audioExplain.Content.ReadAsStringAsync(), Is.Not.Empty);
            }
            using (HttpResponseMessage audioRecognize = await client.PostAsJsonAsync(ApiRoutes.AudioRecognize, new AudioRecognizeRequest("live")))
            {
                Assert.That(audioRecognize.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That((await ReadErrorAsync(audioRecognize)).Error.Code, Is.EqualTo(ApiErrorCodes.AudioNotFound));
            }
            using (HttpResponseMessage recognize = await client.PostAsJsonAsync(ApiRoutes.Recognize, new RecognizeRequestDto("ocr")))
            {
                ApiErrorEnvelope? envelope = await recognize.Content.ReadFromJsonAsync<ApiErrorEnvelope>();
                Assert.That(envelope?.Error.Code, Is.Not.EqualTo(ApiErrorCodes.OwnerMissing), "/recognize 走系统态空 owner");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task McuConnect_IsPerOwnerIsolatedWithoutGlobalState_AndLeaseReleaseFreesOwnDevice()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);
            LeaseDto leaseA = await AcquireLeaseAsync(host);
            LeaseDto leaseB = await AcquireLeaseAsync(host);
            using HttpClient clientA = CreateClient(host, leaseA.OwnerId);
            using HttpClient clientB = CreateClient(host, leaseB.OwnerId);

            using (HttpResponseMessage connectA = await clientA.PostAsJsonAsync(ApiRoutes.McuConnect, new ConnectMcuRequest("mock")))
            {
                Assert.That(connectA.StatusCode, Is.EqualTo(HttpStatusCode.OK), await connectA.Content.ReadAsStringAsync());
            }

            using (HttpResponseMessage snapBResp = await clientB.GetAsync(ApiRoutes.Snapshot))
            {
                ServerSnapshotDto snapB = (await snapBResp.Content.ReadFromJsonAsync<ServerSnapshotDto>())!;
                Assert.That(snapB.Mcu.Connected, Is.False, "B 的快照绝不应包含 A 的 MCU 连接状态");
                Assert.That(snapB.Mcu.Endpoint, Is.Null);
                Assert.That(snapB.Leases?.Active.FirstOrDefault(l => l.OwnerId == leaseA.OwnerId)?.HeldDevices, Does.Contain("mcu"));
            }
            using (HttpResponseMessage snapAResp = await clientA.GetAsync(ApiRoutes.Snapshot))
            {
                ServerSnapshotDto snapA = (await snapAResp.Content.ReadFromJsonAsync<ServerSnapshotDto>())!;
                Assert.That(snapA.Mcu.Connected, Is.True, "A 的快照只反映 A 自己的 MCU 状态");
                Assert.That(snapA.Mcu.Endpoint, Is.EqualTo("mock"));
            }
            using (HttpClient noOwnerClient = CreateClient(host))
            using (HttpResponseMessage snapNoOwnerResp = await noOwnerClient.GetAsync(ApiRoutes.Snapshot))
            {
                ServerSnapshotDto snapNoOwner = (await snapNoOwnerResp.Content.ReadFromJsonAsync<ServerSnapshotDto>())!;
                Assert.That(snapNoOwner.Mcu.Connected, Is.False, "无 owner 的全局快照不得暴露任何 MCU 连接状态");
            }

            // 每个 owner 独立持有自己的 MCU（mock 会话互不冲突）；B 断开自己的 mock 不影响 A。
            using (HttpResponseMessage connectB = await clientB.PostAsJsonAsync(ApiRoutes.McuConnect, new ConnectMcuRequest("mock")))
            {
                Assert.That(connectB.StatusCode, Is.EqualTo(HttpStatusCode.OK), await connectB.Content.ReadAsStringAsync());
            }

            using (HttpResponseMessage disconnectB = await clientB.PostAsync(ApiRoutes.McuDisconnect, new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                Assert.That(disconnectB.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }
            using (HttpResponseMessage snapAAfterBDisconnect = await clientA.GetAsync(ApiRoutes.Snapshot))
            {
                ServerSnapshotDto snapA = (await snapAAfterBDisconnect.Content.ReadFromJsonAsync<ServerSnapshotDto>())!;
                Assert.That(snapA.Mcu.Connected, Is.True, "B 断开自己的 MCU 绝不能影响 A 的 MCU 连接状态");
            }

            using (HttpRequestMessage del = new(HttpMethod.Delete, ApiRoutes.LeasesCurrent))
            {
                using HttpResponseMessage delResp = await clientA.SendAsync(del);
                Assert.That(delResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // 释放租约应自动回收其 MCU 外设占用，使 ownerB 随后可连。
            DateTime deadline = DateTime.UtcNow.AddSeconds(8);
            bool bConnected = false;
            while (DateTime.UtcNow < deadline)
            {
                using HttpResponseMessage retry = await clientB.PostAsJsonAsync(ApiRoutes.McuConnect, new ConnectMcuRequest("mock"));
                if (retry.StatusCode == HttpStatusCode.OK)
                {
                    bConnected = true;
                    break;
                }
                await Task.Delay(200);
            }
            Assert.That(bConnected, Is.True, "租约释放后 ownerB 仍无法连接 mock MCU");
            using HttpResponseMessage cleanup = await clientB.PostAsync(ApiRoutes.McuDisconnect, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.That(cleanup.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task PadWebSocket_EnforcesOwnerHandshake_FrameOwnerCheck_AndCmdAck()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);
            LeaseDto leaseA = await AcquireLeaseAsync(host);
            LeaseDto leaseB = await AcquireLeaseAsync(host);
            using HttpClient clientA = CreateClient(host, leaseA.OwnerId);

            using (HttpResponseMessage connectA = await clientA.PostAsJsonAsync(ApiRoutes.McuConnect, new ConnectMcuRequest("mock")))
            {
                Assert.That(connectA.StatusCode, Is.EqualTo(HttpStatusCode.OK), await connectA.Content.ReadAsStringAsync());
            }

            string wsUrl;
            using (HttpResponseMessage padResp = await clientA.PostAsJsonAsync(ApiRoutes.PadCurrent, new PadSessionRequest("ui")))
            {
                Assert.That(padResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), await padResp.Content.ReadAsStringAsync());
                PadSessionDto dto = (await padResp.Content.ReadFromJsonAsync<PadSessionDto>())!;
                wsUrl = ToWsUrl(host, dto.WsUrl);
            }

            using (ClientWebSocket crossOwner = CreateOwnerSocket(leaseB.OwnerId))
            using (CancellationTokenSource cts = new(TimeSpan.FromSeconds(10)))
            {
                await Assert.ThrowsAsync<WebSocketException>(async () =>
                    await crossOwner.ConnectAsync(new Uri(wsUrl), cts.Token));
            }

            using (ClientWebSocket ok = CreateOwnerSocket(leaseA.OwnerId))
            using (CancellationTokenSource cts = new(TimeSpan.FromSeconds(10)))
            {
                await ok.ConnectAsync(new Uri(wsUrl), cts.Token);
                Assert.That(ok.State, Is.EqualTo(WebSocketState.Open));

                // 帧内 ownerId 与握手不一致 → device-busy 错误信封。
                await SendTextAsync(ok, JsonSerializer.Serialize(new { type = "key", keyCode = 3, down = true, ownerId = leaseB.OwnerId }, ApiJson.Options));
                JsonElement busyEnvelope = await ReceiveJsonMatchingAsync(ok,
                    e => e.TryGetProperty("error", out JsonElement err) && err.TryGetProperty("code", out JsonElement c) && c.GetString() == ApiErrorCodes.DeviceBusy,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(busyEnvelope.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo(ApiErrorCodes.DeviceBusy));

                // input-begin 有 result 成功回执（连接 mock MCU 且未跑脚本）。
                string inputSession = Guid.NewGuid().ToString("N");
                await SendTextAsync(ok, JsonSerializer.Serialize(new { type = "cmd", cmd = "input-begin", sessionId = inputSession, ownerId = leaseA.OwnerId }, ApiJson.Options));
                JsonElement beginAck = await ReceiveJsonMatchingAsync(ok,
                    e => e.TryGetProperty("type", out JsonElement t) && t.GetString() == "result"
                         && e.TryGetProperty("cmd", out JsonElement c) && c.GetString() == "input-begin",
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(beginAck.GetProperty("ok").GetBoolean(), Is.True, beginAck.ToString());

                // keepalive 刷新 LastSeenAt，且不发 pong 帧。
                LeaseDto before = runtime.ActiveLeases().First(l => l.OwnerId == leaseA.OwnerId);
                await Task.Delay(80);
                await SendTextAsync(ok, JsonSerializer.Serialize(new { type = "keepalive", ownerId = leaseA.OwnerId }, ApiJson.Options));
                await Task.Delay(250);
                LeaseDto after = runtime.ActiveLeases().FirstOrDefault(l => l.OwnerId == leaseA.OwnerId)!;
                Assert.That(after, Is.Not.Null);
                Assert.That(after.LastSeenAt, Is.GreaterThanOrEqualTo(before.LastSeenAt));

                await SendTextAsync(ok, JsonSerializer.Serialize(new { type = "cmd", cmd = "input-end", sessionId = inputSession, ownerId = leaseA.OwnerId }, ApiJson.Options));
                using CancellationTokenSource closeCts = new(TimeSpan.FromSeconds(3));
                try { await ok.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token); } catch { }
            }

            using (HttpResponseMessage delPad = await clientA.DeleteAsync(ApiRoutes.PadCurrent))
            {
                Assert.That(delPad.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task AudioConnect_BogusDeviceRejected_NotSilentlySucceeding()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);
            using HttpClient client = CreateClient(host);

            using HttpResponseMessage response = await client.PostAsJsonAsync(ApiRoutes.AudioConnect, new AudioConnectRequest("definitely-not-a-real-device-000000"));
            Assert.That(response.IsSuccessStatusCode, Is.False, "伪造音频设备 ID 不应连接成功");
            Assert.That((int)response.StatusCode, Is.EqualTo(409).Or.EqualTo(422).Or.EqualTo(400));
            string text = await response.Content.ReadAsStringAsync();
            Assert.That(text, Is.Not.Empty);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task SnapshotAndSse_AreScopedToOwner_NeverLeakGlobalMcuState()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);
            LeaseDto leaseA = await AcquireLeaseAsync(host);
            LeaseDto leaseB = await AcquireLeaseAsync(host);
            using HttpClient clientA = CreateClient(host, leaseA.OwnerId);
            using HttpClient clientB = CreateClient(host, leaseB.OwnerId);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));

            async Task<HttpResponseMessage> OpenSseAsync(HttpClient client)
            {
                HttpRequestMessage request = new(HttpMethod.Get, ApiRoutes.Events);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                return response;
            }

            static async Task<ServerEventEnvelope> ReadNextStateEnvelopeAsync(StreamReader reader, CancellationToken token)
            {
                while (true)
                {
                    string? line = await reader.ReadLineAsync(token);
                    Assert.That(line, Is.Not.Null, "SSE 流提前关闭");
                    if (line!.StartsWith("data: ", StringComparison.Ordinal))
                    {
                        ServerEventEnvelope? env = JsonSerializer.Deserialize<ServerEventEnvelope>(line[6..], ApiJson.Options);
                        if (env is { Kind: "state", Snapshot: not null }) return env;
                    }
                }
            }

            using HttpResponseMessage sseA = await OpenSseAsync(clientA);
            using HttpResponseMessage sseB = await OpenSseAsync(clientB);
            using StreamReader readerA = new(await sseA.Content.ReadAsStreamAsync(cts.Token), Encoding.UTF8);
            using StreamReader readerB = new(await sseB.Content.ReadAsStreamAsync(cts.Token), Encoding.UTF8);

            ServerEventEnvelope initB = await ReadNextStateEnvelopeAsync(readerB, cts.Token);
            Assert.That(initB.OwnerId, Is.EqualTo(leaseB.OwnerId), "SSE 初始快照必须归属订阅者自己的 owner");
            Assert.That(initB.Snapshot!.Mcu.Connected, Is.False);

            ServerEventEnvelope initA = await ReadNextStateEnvelopeAsync(readerA, cts.Token);
            Assert.That(initA.OwnerId, Is.EqualTo(leaseA.OwnerId));
            Assert.That(initA.Snapshot!.Mcu.Connected, Is.False);

            using HttpResponseMessage connectA = await clientA.PostAsJsonAsync(ApiRoutes.McuConnect, new ConnectMcuRequest("mock"), cts.Token);
            Assert.That(connectA.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            bool sawConnectedA = false;
            while (!sawConnectedA)
            {
                ServerEventEnvelope env = await ReadNextStateEnvelopeAsync(readerA, cts.Token);
                Assert.That(env.OwnerId, Is.EqualTo(leaseA.OwnerId), "A 的 SSE 流不得收到其他 owner 的 state 事件");
                sawConnectedA = env.Snapshot!.Mcu.Connected;
            }

            // A 连接 mock 的同时，B 的 SSE 流绝不应出现 A 的连接态或全局 MCU 连接态。
            // 窗口读取用独立链接令牌：窗口内无事件即通过，随后必须取消悬空读取再释放流，
            // 否则释放时 ReadLineAsync 返回 null 会触发「SSE 流提前关闭」断言，把正确行为误判为失败。
            using CancellationTokenSource peekCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            Task<ServerEventEnvelope> nextBTask = ReadNextStateEnvelopeAsync(readerB, peekCts.Token);
            Task completed = await Task.WhenAny(nextBTask, Task.Delay(TimeSpan.FromMilliseconds(700), cts.Token));
            if (completed == nextBTask)
            {
                ServerEventEnvelope leaked = await nextBTask;
                Assert.That(leaked.OwnerId, Is.Not.EqualTo(leaseA.OwnerId), "B 的 SSE 流不得收到 A 的 state 事件");
                Assert.That(leaked.Snapshot!.Mcu.Connected, Is.False, "B 的 SSE 快照不得携带全局或其他 owner 的 MCU 连接态");
            }
            peekCts.Cancel();
            try { await nextBTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}