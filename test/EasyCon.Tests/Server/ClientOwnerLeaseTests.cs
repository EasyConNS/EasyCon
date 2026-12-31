#nullable enable
using EasyCon.Client;
using EasyCon.Protocol;
using EasyCon.Server;
using System.Collections.Concurrent;
using System.Net.Http.Json;

namespace EasyCon.Tests.Server;

/// <summary>
/// EasyCon.Client 与真实租约服务端集成测试：临时 owner 自动申请/内存复用/过期重签、
/// 请求头自动注入、PadConnection 真实 WS cmd 与 keepalive、Dispose 释放租约不影响外部 server。
/// </summary>
[TestFixture]
public sealed class ClientOwnerLeaseTests
{
    private static string TempDir() => Directory.CreateTempSubdirectory("easycon-client-owner-tests-").FullName;

    private static ConnectedServer CreateConnectedServer(ApiHost host)
    {
        ConnectedServer server = new(new ServerConnectionOptions
        {
            BaseUri = new Uri(host.BaseUrl),
            AutoLaunch = false,
        });
        server.Start();
        return server;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> description)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(100);
        }
        Assert.That(condition(), Is.True, $"超时：{description()}");
    }

    private static string DescribeClient(ConnectedServer client) =>
        $"state={client.State}, lastError={client.LastError}, owner={client.OwnerId}";

    private static async Task<LeaseListDto> GetLeaseListAsync(ApiHost host)
    {
        using HttpClient client = new() { BaseAddress = new Uri(host.BaseUrl) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", ApiAuth.BuildHeaderValue(ApiAuth.DefaultToken));
        using HttpResponseMessage response = await client.GetAsync(ApiRoutes.Leases);
        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<LeaseListDto>())!;
    }

    [Test]
    public async Task TwoClients_AcquireDistinctLeases_AndDisposeReleasesOnlyOwnLease()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);

            ConnectedServer first = CreateConnectedServer(host);
            ConnectedServer second = CreateConnectedServer(host);
            try
            {
                await WaitUntilAsync(() => first.State == ServerConnectionState.Connected && first.OwnerId != null, TimeSpan.FromSeconds(15),
                    () => "first: " + DescribeClient(first));
                await WaitUntilAsync(() => second.State == ServerConnectionState.Connected && second.OwnerId != null, TimeSpan.FromSeconds(15),
                    () => "second: " + DescribeClient(second));

                Assert.That(first.OwnerId, Is.Not.EqualTo(second.OwnerId), "两个 GUI 实例首次必须各拿独立临时租约");

                PortsDto ports1 = await first.GetMcuPortsAsync();
                PortsDto ports2 = await second.GetMcuPortsAsync();
                Assert.That(ports1, Is.Not.Null);
                Assert.That(ports2, Is.Not.Null);

                PadSessionDto pad1 = await first.CreatePadSessionAsync("ui");
                PadSessionDto pad2 = await second.CreatePadSessionAsync("ui");
                Assert.That(pad1.SessionId, Is.Not.EqualTo(pad2.SessionId));

                string firstOwner = first.OwnerId!;
                await first.DisposeAsync();

                await WaitUntilAsync(() => Task.Run(() => GetLeaseListAsync(host)).Result.Active.All(l => l.OwnerId != firstOwner),
                    TimeSpan.FromSeconds(8), () => "first Dispose 后应释放自己的租约");

                LeaseListDto remaining = await GetLeaseListAsync(host);
                Assert.That(remaining.Active.Any(l => l.OwnerId == second.OwnerId), Is.True, "second 租约不应被 first 关闭连带释放");
                ServerSnapshotDto snap = await second.GetSnapshotAsync();
                Assert.That(snap.Server.Id, Is.Not.Empty, "外部启动的 server 不应因客户端 Dispose 而关闭");

                await second.DeletePadSessionAsync();
            }
            finally
            {
                await first.DisposeAsync();
                await second.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task TwoWindows_LogsAndRunsArePrivate_AndLastReleaseRequestsShutdown()
    {
        string dir = TempDir();
        try
        {
            TaskCompletionSource shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"), alertConfigPath: Path.Combine(dir, "alert.json"));
            await using ApiHost host = new(runtime, 0, shutdownRequested: () => shutdown.TrySetResult());
            await host.StartAsync(default);
            await using ConnectedServer first = CreateConnectedServer(host);
            await using ConnectedServer second = CreateConnectedServer(host);
            ConcurrentQueue<string> logA = new();
            ConcurrentQueue<string> logB = new();
            first.LogReceived += line => logA.Enqueue(line.Text);
            second.LogReceived += line => logB.Enqueue(line.Text);
            TimeSpan timeout = TimeSpan.FromSeconds(8);
            await WaitUntilAsync(() => first.IsConnected && second.IsConnected && runtime.Events.SubscriberCount == 2,
                timeout, () => $"{DescribeClient(first)} / {DescribeClient(second)}");
            await first.ConnectMcuAsync("mock");
            RunAcceptedDto a = await first.StartRunAsync(new("content", null, null, "window-a.ecs", "PRINT 1234567\nWHILE true\nWAIT 50\nEND", null));
            await WaitUntilAsync(() => logA.Any(s => s.Contains("1234567")), timeout, () => string.Join('\n', logA));
            Assert.That((await second.GetCurrentRunAsync()).State, Is.EqualTo("idle"));
            RunAcceptedDto b = await second.StartRunAsync(new("content", null, null, "window-b.ecs", "PRINT 7654321\nWHILE true\nWAIT 50\nEND", null));
            await WaitUntilAsync(() => logB.Any(s => s.Contains("7654321")), timeout, () => string.Join('\n', logB));
            Assert.That(logA, Has.Some.Contains("Mock"));
            Assert.That(logB, Has.None.Contains("Mock"));
            Assert.That(logB, Has.None.Contains("1234567"));
            Assert.That(logA, Has.None.Contains("7654321"));
            Assert.That((await first.ListRunsAsync()).Runs.Select(r => r.RunId), Is.EqualTo(new[] { a.RunId }));
            Assert.That((await second.ListRunsAsync()).Runs.Select(r => r.RunId), Is.EqualTo(new[] { b.RunId }));

            await first.ShutdownAsync();
            Assert.That(shutdown.Task.IsCompleted, Is.False);
            Assert.That((await second.GetCurrentRunAsync()).RunId, Is.EqualTo(b.RunId));
            await second.ShutdownAsync();
            await shutdown.Task.WaitAsync(timeout);
            Assert.That(runtime.Leases.Active(), Is.Empty);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Test]
    public async Task OwnerLogs_AreFilteredForLiveAndReplay()
    {
        await using ServerRuntime runtime = new();
        Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto a, out _), Is.True);
        Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto b, out _), Is.True);
        SseSubscription liveA = runtime.Events.OpenSse(null, a.OwnerId);
        SseSubscription liveB = runtime.Events.OpenSse(null, b.OwnerId);
        runtime.ConnectMcuForOwner(a.OwnerId, new ConnectMcuRequest("mock"));
        runtime.Events.FlushLogs();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!(await liveA.Reader.ReadAsync(timeout.Token)).Contains("Mock")) { }
        while (liveB.Reader.TryRead(out string? frame))
            Assert.That(frame, Does.Not.Contain("Mock"));
        Assert.That(runtime.Events.OpenSse(0, a.OwnerId).Replay, Has.Some.Contains("Mock"));
        Assert.That(runtime.Events.OpenSse(0, b.OwnerId).Replay, Has.None.Contains("Mock"));
    }

    [Test]
    public async Task ExpiredLease_RequestReacquiresFreshTokenAndRetriesSuccessfully()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);

            ConnectedServer client = CreateConnectedServer(host);
            try
            {
                await WaitUntilAsync(() => client.State == ServerConnectionState.Connected && client.OwnerId != null, TimeSpan.FromSeconds(15),
                    () => "client: " + DescribeClient(client));
                string oldOwner = client.OwnerId!;
                List<string?> notified = new();
                client.OwnerIdChanged += id => { lock (notified) { notified.Add(id); } };

                Assert.That(runtime.Leases.Release(oldOwner), Is.True, "测试预置：服务端释放该 owner");

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(12));
                PadSessionDto pad = await client.CreatePadSessionAsync("ui", cts.Token);
                Assert.That(pad.SessionId, Is.Not.Empty);
                Assert.That(client.OwnerId, Is.Not.Null.And.Not.EqualTo(oldOwner), "owner 过期后应申请全新临时 token");
                Assert.That(runtime.Leases.IsActive(client.OwnerId!), Is.True);
                lock (notified)
                {
                    Assert.That(notified, Does.Contain(client.OwnerId));
                }

                await client.DeletePadSessionAsync();
            }
            finally
            {
                await client.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task CaptureSources_WithBackendQuery_EnumeratesAndReacquiresAfterExpiry()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);

            ConnectedServer client = CreateConnectedServer(host);
            try
            {
                await WaitUntilAsync(() => client.State == ServerConnectionState.Connected && client.OwnerId != null, TimeSpan.FromSeconds(15),
                    () => "client: " + DescribeClient(client));

                // 带 ?backend= 查询串的枚举必须携带 owner 头：Unix 上相对路径曾被 Uri 误判为 file://
                // 绝对 URI（query 转义进路径）导致端点矩阵失配，漏带头且 409 后不重签。
                CaptureSourcesDto sources = await client.GetCaptureSourcesAsync("ANY");
                Assert.That(sources.Sources, Is.Not.Null);

                string oldOwner = client.OwnerId!;
                Assert.That(runtime.Leases.Release(oldOwner), Is.True, "测试预置：服务端释放该 owner");

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(12));
                CaptureSourcesDto again = await client.GetCaptureSourcesAsync("ANY", cts.Token);
                Assert.That(again.Sources, Is.Not.Null);
                Assert.That(client.OwnerId, Is.Not.Null.And.Not.EqualTo(oldOwner), "带查询串的受闸门请求被拒后应自动重签租约");
                Assert.That(runtime.Leases.IsActive(client.OwnerId!), Is.True);
            }
            finally
            {
                await client.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task PadConnection_OverOwnerBoundSession_SendsCmdFramesAndKeepAlive()
    {
        string dir = TempDir();
        try
        {
            await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
                alertConfigPath: Path.Combine(dir, "alert.json"), ownerTtl: TimeSpan.FromMinutes(30));
            await using ApiHost host = new(runtime, 0);
            await host.StartAsync(default);

            ConnectedServer client = CreateConnectedServer(host);
            try
            {
                await WaitUntilAsync(() => client.State == ServerConnectionState.Connected && client.OwnerId != null, TimeSpan.FromSeconds(15),
                    () => "client: " + DescribeClient(client));

                ServerSnapshotDto connected = await client.ConnectMcuAsync("mock");
                Assert.That(connected.Mcu.Connected, Is.True);
                ServerSnapshotDto fetched = await client.GetSnapshotAsync();
                Assert.That(fetched.Mcu.Connected, Is.True, "GET /snapshot 携带 owner 头时必须返回该 owner 自己的 MCU 状态，不得被全局空态覆盖");

                await using PadConnection pad = new(client, "ui");
                await pad.OpenAsync();
                Assert.That(pad.IsOpen, Is.True);
                Assert.That(pad.OwnerId, Is.EqualTo(client.OwnerId));

                TaskCompletionSource<PadCommandResultDto> beginAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pad.CommandResultReceived += result =>
                {
                    if (result.Cmd == "input-begin")
                        beginAck.TrySetResult(result);
                };

                string inputSession = Guid.NewGuid().ToString("N");
                await pad.SendCommandAsync("input-begin", sessionId: inputSession);
                PadCommandResultDto ack = await beginAck.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.That(ack.Ok, Is.True);
                Assert.That(ack.Type, Is.EqualTo("result"));

                TaskCompletionSource<PadCommandResultDto> resetAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<PadCommandResultDto> clearFlashAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pad.CommandResultReceived += result =>
                {
                    if (result.Cmd == "reset")
                        resetAck.TrySetResult(result);
                    else if (result.Cmd == "clear-flash")
                        clearFlashAck.TrySetResult(result);
                };

                await pad.SendCommandAsync("reset");
                PadCommandResultDto resetResult = await resetAck.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.That(resetResult.Ok, Is.True);
                Assert.That(resetResult.Type, Is.EqualTo("result"));

                await pad.SendCommandAsync("clear-flash");
                PadCommandResultDto clearFlashResult = await clearFlashAck.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.That(clearFlashResult.Ok, Is.True);
                Assert.That(clearFlashResult.Type, Is.EqualTo("result"));

                LeaseDto? before = runtime.ActiveLeases().FirstOrDefault(l => l.OwnerId == client.OwnerId);
                await Task.Delay(80);
                await pad.SendKeepAliveAsync();
                await Task.Delay(250);
                LeaseDto? after = runtime.ActiveLeases().FirstOrDefault(l => l.OwnerId == client.OwnerId);
                Assert.That(after, Is.Not.Null, "pad keepalive 后租约仍应活跃");
                Assert.That(after!.LastSeenAt, Is.GreaterThanOrEqualTo(before?.LastSeenAt ?? DateTimeOffset.MinValue));

                await pad.SendCommandAsync("input-end", sessionId: inputSession);
                Assert.That(pad.IsOpen, Is.True);
                await pad.CloseAsync();
            }
            finally
            {
                await client.DisconnectMcuAsync().ConfigureAwait(false);
                await client.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}