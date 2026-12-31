#nullable enable
using EasyCon.Protocol;
using EasyCon.Server;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Tests.Server;

[TestFixture]
public sealed class OwnerLeaseTests
{
    private static string TempDir() => Directory.CreateTempSubdirectory("easycon-owner-tests-").FullName;

    private static HttpClient CreateClient(ApiHost host, string? ownerId = null)
    {
        HttpClient client = new() { BaseAddress = new Uri(host.BaseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(ApiAuth.Scheme, ApiAuth.DefaultToken);
        if (!string.IsNullOrEmpty(ownerId))
            client.DefaultRequestHeaders.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, ownerId);
        return client;
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.StatusCode, Is.EqualTo(expected), $"unexpected body: {text}");
        return JsonSerializer.Deserialize<T>(text, ApiJson.Options)!;
    }

    private static async Task<ApiErrorEnvelope> ReadErrorAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.StatusCode, Is.EqualTo(expected), $"unexpected body: {text}");
        ApiErrorEnvelope? envelope = JsonSerializer.Deserialize<ApiErrorEnvelope>(text, ApiJson.Options);
        Assert.That(envelope, Is.Not.Null, text);
        return envelope!;
    }

    private static async Task<string> AcquireLeaseAsync(HttpClient client)
    {
        using HttpResponseMessage response = await client.PostAsync(ApiRoutes.Leases, new StringContent("{}", Encoding.UTF8, "application/json")).ConfigureAwait(false);
        LeaseDto lease = await ReadJsonAsync<LeaseDto>(response, HttpStatusCode.OK).ConfigureAwait(false);
        return lease.OwnerId;
    }

    [Test]
    public void LeaseTable_TokenFormat_Ttl_AndReuseLifecycle()
    {
        using LeaseTable table = new();
        Assert.That(table.Ttl, Is.EqualTo(TimeSpan.FromMinutes(30)));
        Assert.That(table.TryAcquire(null, out LeaseDto first, out string? error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(first.OwnerId, Does.StartWith("easycon-owner-"));
        Assert.That(first.OwnerId, Has.Length.EqualTo(46));
        string hex = first.OwnerId["easycon-owner-".Length..];
        Assert.That(hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), Is.True);
        Assert.That(first.TtlMs, Is.GreaterThan(1_700_000).And.LessThanOrEqualTo(1_800_000));
        Assert.That(table.IsActive(first.OwnerId), Is.True);
        Assert.That(table.Touch(first.OwnerId), Is.True);

        Assert.That(table.TryAcquire(first.OwnerId, out LeaseDto reused, out _), Is.True);
        Assert.That(reused.CreatedAt, Is.EqualTo(first.CreatedAt));
        Assert.That(table.Get(first.OwnerId), Is.Not.Null);

        Assert.That(table.TryAcquire("easycon-owner-0123456789abcdef0123456789abcdef", out _, out string? expiredCode), Is.False);
        Assert.That(expiredCode, Is.EqualTo(ApiErrorCodes.OwnerExpired));
        Assert.That(table.Touch("easycon-owner-00000000000000000000000000000000"), Is.False);

        table.DescribeHoldings = id => (["mcu"], [$"pad-{id}"]);
        Assert.That(table.Get(first.OwnerId)!.HeldDevices, Does.Contain("mcu"));
        Assert.That(table.Active().Single().HeldPadSessions, Has.Count.EqualTo(1));
        table.DescribeHoldings = null;

        Assert.That(table.Release(first.OwnerId), Is.True);
        Assert.That(table.Release(first.OwnerId), Is.False);
        Assert.That(table.IsActive(first.OwnerId), Is.False);
        Assert.That(table.TryAcquire(first.OwnerId, out _, out string? reuseAfterRelease), Is.False);
        Assert.That(reuseAfterRelease, Is.EqualTo(ApiErrorCodes.OwnerExpired));
    }

    [Test]
    public void LeaseTable_SweepExpired_RaisesReleased_AndTouchExtendsLife()
    {
        using LeaseTable table = new(TimeSpan.FromMinutes(1));
        List<string> released = [];
        table.Released += released.Add;
        Assert.That(table.TryAcquire(null, out LeaseDto a, out _), Is.True);
        Assert.That(table.TryAcquire(null, out LeaseDto b, out _), Is.True);

        Thread.Sleep(1100);
        Assert.That(table.Touch(b.OwnerId), Is.True);
        DateTimeOffset bLastSeen = table.Get(b.OwnerId)!.LastSeenAt;
        DateTimeOffset sweepAt = bLastSeen.AddSeconds(59.5);

        int swept = table.SweepExpired(sweepAt);
        Assert.That(swept, Is.EqualTo(1));
        Assert.That(released, Is.EqualTo(new[] { a.OwnerId }));
        Assert.That(table.IsActive(a.OwnerId), Is.False);
        Assert.That(table.IsActive(b.OwnerId), Is.True);
        Assert.That(table.TryAcquire(a.OwnerId, out _, out string? errorCode), Is.False);
        Assert.That(errorCode, Is.EqualTo(ApiErrorCodes.OwnerExpired));
    }

    [Test]
    public void ApiAuthGate_RequiresOwner_Whitelist()
    {
        ApiAuthGate gate = new(ApiAuth.DefaultToken);
        Assert.That(gate.RequiresOwner(ApiRoutes.McuConnect, "POST"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.McuPorts, "GET"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.CaptureConnect, "POST"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.Events, "GET"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.PadCurrent, "POST"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.AlertsStream, "POST"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.Runs, "POST"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.LeasesCurrent, "DELETE"), Is.True);

        Assert.That(gate.RequiresOwner("/health", "GET"), Is.False);
        Assert.That(gate.RequiresOwner(ApiRoutes.Snapshot, "GET"), Is.False);
        Assert.That(gate.RequiresOwner(ApiRoutes.Leases, "POST"), Is.False);
        Assert.That(gate.RequiresOwner(ApiRoutes.Leases, "GET"), Is.False);
        Assert.That(gate.RequiresOwner(ApiRoutes.Runs, "GET"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.RunsCurrent, "GET"), Is.True);
        Assert.That(gate.RequiresOwner(ApiRoutes.AudioDevices, "GET"), Is.False);
        Assert.That(gate.RequiresOwner(ApiRoutes.AudioLabels, "GET"), Is.False);
        Assert.That(gate.RequiresOwner("/mcp", "POST"), Is.False);
    }

    [Test]
    public void EventHub_OwnerEnvelope_OnlyReachesMatchingOwnerAndSystem()
    {
        using ServerLogService log = new();
        using EventHub hub = new(log);
        (Guid subA, System.Threading.Channels.ChannelReader<string> readerA) = hub.Subscribe("owner-a");
        (Guid subB, System.Threading.Channels.ChannelReader<string> readerB) = hub.Subscribe("owner-b");
        (Guid subSys, System.Threading.Channels.ChannelReader<string> readerSys) = hub.Subscribe();
        try
        {
            ServerSnapshotDto sample = new(null!, null!, null!, null!, null!, null!, new LeaseListDto([]), new AudioStateDto(false));
            hub.PublishOwnerSnapshot("owner-a", sample);

            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            string frameA = WaitForFrameAsync(readerA, "state", cts.Token).GetAwaiter().GetResult();
            string frameSys = WaitForFrameAsync(readerSys, "state", cts.Token).GetAwaiter().GetResult();

            Assert.That(frameA, Does.Contain("owner-a"));
            Assert.That(frameSys, Does.Contain("owner-a"));
            Assert.That(readerB.TryRead(out string? leakedFrame), Is.False, $"owner-b should not receive owner-a snapshot: {leakedFrame}");

            hub.PublishSnapshot(sample);
            string frameBGlobal = WaitForFrameAsync(readerB, "state", cts.Token).GetAwaiter().GetResult();
            Assert.That(frameBGlobal, Does.Contain("state"));
        }
        finally
        {
            hub.Unsubscribe(subA);
            hub.Unsubscribe(subB);
            hub.Unsubscribe(subSys);
        }
    }

    private static async Task<string> WaitForFrameAsync(System.Threading.Channels.ChannelReader<string> reader, string kind, CancellationToken token)
    {
        while (true)
        {
            string frame = await reader.ReadAsync(token).ConfigureAwait(false);
            if (frame.Contains($"event: {kind}", StringComparison.Ordinal)) return frame;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Http_OwnerGate_CaptureStream_AndLeaseMismatchRules()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient anonymousOwner = CreateClient(host);
            string leaseA = await AcquireLeaseAsync(anonymousOwner).ConfigureAwait(false);
            string leaseB = await AcquireLeaseAsync(anonymousOwner).ConfigureAwait(false);

            using HttpClient clientA = CreateClient(host, leaseA);
            using HttpClient clientB = CreateClient(host, leaseB);
            using HttpClient ghost = CreateClient(host, "easycon-owner-ffffffffffffffffffffffffffffffff");

            using (HttpResponseMessage missingOwner = await anonymousOwner.GetAsync(ApiRoutes.McuPorts).ConfigureAwait(false))
                Assert.That((await ReadErrorAsync(missingOwner, HttpStatusCode.Conflict).ConfigureAwait(false)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing));
            using (HttpResponseMessage ghostResp = await ghost.GetAsync(ApiRoutes.McuPorts).ConfigureAwait(false))
                Assert.That((await ReadErrorAsync(ghostResp, HttpStatusCode.Conflict).ConfigureAwait(false)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerExpired));

            using (JsonDocument health = JsonDocument.Parse(await anonymousOwner.GetStringAsync(ApiRoutes.Health)))
            {
                Assert.That(health.RootElement.GetProperty("supportsOwner").GetBoolean(), Is.True);
            }
            using (JsonDocument snap = JsonDocument.Parse(await anonymousOwner.GetStringAsync(ApiRoutes.Snapshot)))
            {
                Assert.That(snap.RootElement.TryGetProperty("leases", out JsonElement leases), Is.True);
                Assert.That(leases.GetProperty("active").GetArrayLength(), Is.EqualTo(2));
                Assert.That(snap.RootElement.GetProperty("mcu").TryGetProperty("perOwner", out _), Is.False, "快照不得包含全局 PerOwner 字典");
                Assert.That(snap.RootElement.GetProperty("mcu").GetProperty("connected").GetBoolean(), Is.False, "无 owner 请求不得看到任何 MCU 连接状态");
                Assert.That(snap.RootElement.TryGetProperty("audio", out _), Is.True);
            }

            // 头推导下不存在“删他人租约”的路径：B 的 DELETE /leases/current 只释放 B 自己，A 不受影响。
            using (HttpResponseMessage deleteB = await clientB.DeleteAsync(ApiRoutes.LeasesCurrent).ConfigureAwait(false))
                Assert.That(deleteB.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(runtime.Leases.IsActive(leaseB), Is.False);
            Assert.That(runtime.Leases.IsActive(leaseA), Is.True, "B 释放自己的租约不得触及 A");

            using (HttpResponseMessage streamNoOwner = await anonymousOwner.GetAsync(ApiRoutes.CaptureStream).ConfigureAwait(false))
                Assert.That((await ReadErrorAsync(streamNoOwner, HttpStatusCode.Conflict).ConfigureAwait(false)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing));
            using (HttpResponseMessage streamNoCapture = await clientA.GetAsync(ApiRoutes.CaptureStream).ConfigureAwait(false))
                Assert.That((await ReadErrorAsync(streamNoCapture, HttpStatusCode.Conflict).ConfigureAwait(false)).Error.Code, Is.EqualTo(ApiErrorCodes.NotConnected));

            using (HttpResponseMessage deleteA = await clientA.DeleteAsync(ApiRoutes.LeasesCurrent).ConfigureAwait(false))
                Assert.That(deleteA.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(runtime.Leases.IsActive(leaseA), Is.False);
            Assert.That(runtime.Leases.IsActive(leaseB), Is.False);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task IdleShutdown_RechecksAfterReconnection_AndExpiresLastInstance()
    {
        TaskCompletionSource shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ServerRuntime runtime = new();
        await using ApiHost host = new(runtime, 0, shutdownRequested: () => shutdown.TrySetResult());
        await host.StartAsync(default);
        using HttpClient client = CreateClient(host);
        string first = await AcquireLeaseAsync(client);
        using (HttpResponseMessage refused = await client.PostAsync(ApiRoutes.Shutdown, null))
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(runtime.Leases.Release(first), Is.True);
        string second = await AcquireLeaseAsync(client);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.That(shutdown.Task.IsCompleted, Is.False);
        Assert.That(runtime.Leases.IsActive(second), Is.True);
        Assert.That(runtime.Leases.SweepExpired(DateTimeOffset.UtcNow + runtime.Leases.Ttl), Is.EqualTo(1));
        await shutdown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(runtime.Leases.TryAcquire(null, out _, out _), Is.False, "关服判定后不能再签发租约");
    }

    [Test]
    [NonParallelizable]
    public async Task Http_RunOwnership_RunBusy_StopMismatch_AndLeaseReleaseStopsScript()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient bootstrap = CreateClient(host);
            string ownerA = await AcquireLeaseAsync(bootstrap).ConfigureAwait(false);
            string ownerB = await AcquireLeaseAsync(bootstrap).ConfigureAwait(false);
            using HttpClient clientA = CreateClient(host, ownerA);
            using HttpClient clientB = CreateClient(host, ownerB);
            var scripts = runtime.ScriptsForOwner(ownerA);

            using (HttpResponseMessage mock = await clientA.PostAsJsonAsync(ApiRoutes.McuConnect, new ConnectMcuRequest("mock")))
                Assert.That(mock.StatusCode, Is.EqualTo(HttpStatusCode.OK), await mock.Content.ReadAsStringAsync());

            string scriptId = "";
            try
            {
                using HttpResponseMessage start = await clientA.PostAsJsonAsync(ApiRoutes.Runs,
                    new ScriptRunRequestDto("content", null, null, "long.ecs", "WHILE true\nWAIT 200\nEND", null));
                RunAcceptedDto accepted = await ReadJsonAsync<RunAcceptedDto>(start, HttpStatusCode.Accepted).ConfigureAwait(false);
                scriptId = accepted.RunId;

                ScriptStateDto script = await ReadJsonAsync<ScriptStateDto>(await clientA.GetAsync(ApiRoutes.RunsCurrent), HttpStatusCode.OK);
                Assert.That(script.OwnerId, Is.EqualTo(ownerA));

                using (HttpResponseMessage busy = await clientA.PostAsJsonAsync(ApiRoutes.Runs,
                    new ScriptRunRequestDto("content", null, null, "second.ecs", "WAIT 100", null)))
                {
                    ApiErrorEnvelope err = await ReadErrorAsync(busy, HttpStatusCode.Conflict).ConfigureAwait(false);
                    Assert.That(err.Error.Code, Is.EqualTo(ApiErrorCodes.RunBusy));
                    Assert.That(err.Error.Details, Is.Not.Null);
                    Assert.That(err.Error.Details!.ContainsKey("heldBy"), Is.True);
                }

                DateTime runDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < runDeadline && scripts.Snapshot.State != "running")
                    await Task.Delay(50).ConfigureAwait(false);

                using (HttpResponseMessage foreign = await clientB.GetAsync($"{ApiRoutes.Runs}/{scriptId}"))
                    Assert.That(foreign.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

                // 头推导下他 owner 的 stop 是幂等空操作：B 停不掉 A 的运行。
                using (HttpResponseMessage wrongStop = await clientB.PostAsync(ApiRoutes.RunsCurrentStop, null))
                    Assert.That(wrongStop.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(scripts.Snapshot.State, Is.EqualTo("running"), "B 的 stop 不得停掉 A 的脚本");
                Assert.That(scripts.Snapshot.OwnerId, Is.EqualTo(ownerA));

                using (HttpResponseMessage release = await clientA.DeleteAsync(ApiRoutes.LeasesCurrent))
                    Assert.That(release.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < deadline && scripts.Snapshot.State == "running")
                    await Task.Delay(50).ConfigureAwait(false);
                Assert.That(scripts.Snapshot.State, Is.EqualTo("idle"), "退出租约后该租约名下的运行中脚本必须立即放弃执行");
                Assert.That(scripts.Snapshot.LastResult?.Outcome, Is.EqualTo("cancelled"));
                Assert.That(runtime.Snapshot(ownerA).Mcu.Connected, Is.False, "租约释放后其持有的 MCU 会话应一并回收");
            }
            finally
            {
                scripts.Stop(scriptId.Length > 0 ? scriptId : null);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Http_StopAndLeaseRelease_WithoutOwnerHeader_AreRejected()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient bootstrap = CreateClient(host);
            string ownerA = await AcquireLeaseAsync(bootstrap).ConfigureAwait(false);
            using HttpClient clientA = CreateClient(host, ownerA);
            using HttpClient anonymous = CreateClient(host);
            var scripts = runtime.ScriptsForOwner(ownerA);

            using (HttpResponseMessage mock = await clientA.PostAsJsonAsync(ApiRoutes.McuConnect, new ConnectMcuRequest("mock")))
                Assert.That(mock.StatusCode, Is.EqualTo(HttpStatusCode.OK), await mock.Content.ReadAsStringAsync());

            string scriptId = "";
            try
            {
                using HttpResponseMessage start = await clientA.PostAsJsonAsync(ApiRoutes.Runs,
                    new ScriptRunRequestDto("content", null, null, "long.ecs", "WHILE true\nWAIT 200\nEND", null));
                RunAcceptedDto accepted = await ReadJsonAsync<RunAcceptedDto>(start, HttpStatusCode.Accepted).ConfigureAwait(false);
                scriptId = accepted.RunId;
                DateTime runningDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < runningDeadline && scripts.Snapshot.State != "running")
                    await Task.Delay(50).ConfigureAwait(false);
                Assert.That(scripts.Snapshot.State, Is.EqualTo("running"));

                // 无 owner 头不得停止他人脚本（旧实现会直接放行并停掉脚本）。
                using (HttpResponseMessage anonymousStop = await anonymous.PostAsync(ApiRoutes.RunsCurrentStop, null))
                    Assert.That((await ReadErrorAsync(anonymousStop, HttpStatusCode.Conflict).ConfigureAwait(false)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing));
                Assert.That(scripts.Snapshot.State, Is.EqualTo("running"), "匿名 stop 被拒后脚本必须仍在运行");

                // 无 owner 头不得释放他人租约（旧实现会直接释放并连带取消脚本、回收 MCU）。
                using (HttpResponseMessage anonymousRelease = await anonymous.DeleteAsync(ApiRoutes.LeasesCurrent))
                    Assert.That((await ReadErrorAsync(anonymousRelease, HttpStatusCode.Conflict).ConfigureAwait(false)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing));
                Assert.That(runtime.Leases.IsActive(ownerA), Is.True, "匿名释放被拒后租约必须仍活跃");
                Assert.That(scripts.Snapshot.State, Is.EqualTo("running"));

                // 合法 owner 停止自己的脚本仍然成功。
                using HttpResponseMessage ownStop = await clientA.PostAsync(ApiRoutes.RunsCurrentStop, null);
                Assert.That(ownStop.StatusCode, Is.EqualTo(HttpStatusCode.OK), await ownStop.Content.ReadAsStringAsync());
                DateTime idleDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < idleDeadline && scripts.Snapshot.State == "running")
                    await Task.Delay(50).ConfigureAwait(false);
                Assert.That(scripts.Snapshot.State, Is.EqualTo("idle"));
            }
            finally
            {
                scripts.Stop(scriptId.Length > 0 ? scriptId : null);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    [NonParallelizable]
    public async Task AlertsStream_WsChecksOwner_AndReleaseClosesSocket()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(CancellationToken.None);
            using HttpClient bootstrap = CreateClient(host);
            string ownerA = await AcquireLeaseAsync(bootstrap).ConfigureAwait(false);
            string ownerB = await AcquireLeaseAsync(bootstrap).ConfigureAwait(false);
            using HttpClient clientA = CreateClient(host, ownerA);

            using (HttpResponseMessage noOwner = await bootstrap.PostAsync(ApiRoutes.AlertsStream, new StringContent("{}", Encoding.UTF8, "application/json")))
                Assert.That((await ReadErrorAsync(noOwner, HttpStatusCode.Conflict)).Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing));

            AlertsStreamDto stream;
            using (HttpResponseMessage created = await clientA.PostAsync(ApiRoutes.AlertsStream, new StringContent("{}", Encoding.UTF8, "application/json")))
                stream = await ReadJsonAsync<AlertsStreamDto>(created, HttpStatusCode.OK);

            using (ClientWebSocket badOwner = new())
            {
                badOwner.Options.SetRequestHeader("Authorization", ApiAuth.BuildHeaderValue(ApiAuth.DefaultToken));
                badOwner.Options.SetRequestHeader(ApiAuth.OwnerHeaderName, ownerB);
                await Assert.ThrowsAsync<WebSocketException>(async () =>
                    await badOwner.ConnectAsync(new Uri(stream.WsUrl), CancellationToken.None)).ConfigureAwait(false);
            }

            using ClientWebSocket ws = new();
            ws.Options.SetRequestHeader("Authorization", ApiAuth.BuildHeaderValue(ApiAuth.DefaultToken));
            ws.Options.SetRequestHeader(ApiAuth.OwnerHeaderName, ownerA);
            await ws.ConnectAsync(new Uri(stream.WsUrl), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(ws.State, Is.EqualTo(WebSocketState.Open));

            runtime.Leases.Release(ownerA);
            byte[] buffer = new byte[256];
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            try
            {
                WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                Assert.That(result.MessageType == WebSocketMessageType.Close || ws.State != WebSocketState.Open, Is.True);
            }
            catch (WebSocketException) { }
            catch (OperationCanceledException) { Assert.Fail("lease release should close alerts WS socket promptly"); }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}