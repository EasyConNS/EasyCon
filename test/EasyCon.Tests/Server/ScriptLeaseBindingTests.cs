#nullable enable
using EasyCon.Capture;
using EasyCon.Core.Maa;
using EasyCon.Core.Scripting;
using EasyCon.Protocol;
using EasyCon.Server;
using OpenCvSharp;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace EasyCon.Tests.Server;

/// <summary>
/// 脚本必须绑定在启动它的 owner 租约上：租约释放（显式或 TTL 过期）立即终止脚本，
/// 脚本取帧与按键只使用所属租约连接的采集源与单片机，绝不串用全局或其他 owner 的设备。
/// </summary>
[TestFixture]
public sealed class ScriptLeaseBindingTests
{
    private sealed class SolidFrameSource(Scalar color) : IFrameSource
    {
        public bool IsOpened => true;
        public Mat GetMatFrame() => new(1080, 1920, MatType.CV_8UC3, color);
        public void SetProperties(int width, int height) { }
        public void Dispose() { }
    }

    private static string TempDir() => Directory.CreateTempSubdirectory("easycon-script-lease-").FullName;

    private static ServerRuntime CreateRuntime(string dir, TimeSpan? ttl = null) =>
        new(optionsPath: Path.Combine(dir, "options.json"), alertConfigPath: Path.Combine(dir, "alert.json"),
            ownerTtl: ttl, mcuPorts: () => Array.Empty<string>());

    private static HttpClient CreateClient(ApiHost host, string? ownerId = null)
    {
        HttpClient client = new() { BaseAddress = new Uri(host.BaseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(ApiAuth.Scheme, ApiAuth.DefaultToken);
        if (ownerId != null)
            client.DefaultRequestHeaders.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, ownerId);
        return client;
    }

    private static async Task<LeaseDto> AcquireLeaseAsync(ApiHost host)
    {
        using HttpClient client = CreateClient(host);
        using HttpRequestMessage request = new(HttpMethod.Post, ApiRoutes.Leases)
        {
            Content = new StringContent("""{"reuse":null}""", Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        return JsonSerializer.Deserialize<LeaseDto>(text, ApiJson.Options)!;
    }

    private static async Task<HttpResponseMessage> PostRunAsync(ApiHost host, string ownerId, string code)
    {
        using HttpClient client = CreateClient(host, ownerId);
        ScriptRunRequestDto body = new("content", null, null, "script.ecs", code, null);
        using HttpRequestMessage request = new(HttpMethod.Post, ApiRoutes.Runs)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, ApiJson.Options), Encoding.UTF8, "application/json"),
        };
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> ReleaseLeaseAsync(ApiHost host, string ownerId)
    {
        using HttpClient client = CreateClient(host, ownerId);
        using HttpRequestMessage request = new(HttpMethod.Delete, ApiRoutes.LeasesCurrent);
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return condition();
    }

    private static async Task<ScriptRunResultInfo> WaitForResultAsync(ScriptRunService scripts, TimeSpan timeout)
    {
        Assert.That(await WaitUntilAsync(() => scripts.Snapshot.State == "idle" && scripts.Snapshot.LastResult != null, timeout),
            Is.True, "等待脚本结束超时");
        return scripts.Snapshot.LastResult!;
    }

    private static CaptureSession AttachFakeCapture(ServerRuntime runtime, string ownerId, string sourceId, Scalar bgr)
    {
        FrameHub hub = new();
        hub.Connect(new SolidFrameSource(bgr), sourceId);
        Assert.That(hub.CaptureConnected, Is.True, $"假采集源 {sourceId} 应已连接");
        CaptureSession session = new(hub, runtime.LogForOwner(ownerId));
        runtime.AttachOwnerCaptureForTest(ownerId, session);
        return session;
    }

    [Test]
    public void StartRun_InactiveOwnerLease_RejectedBeforeStartingScript()
    {
        string dir = TempDir();
        ServerRuntime runtime = CreateRuntime(dir);
        try
        {
            ApiException ex = Assert.Throws<ApiException>(() =>
                runtime.StartRun(new ScriptRunRequestDto("content", null, null, "a.ecs", "PRINT 1", null), "easycon-owner-" + new string('a', 32)))!;
            Assert.That(ex.StatusCode, Is.EqualTo(409));
            Assert.That(ex.ErrorCode, Is.EqualTo(ApiErrorCodes.OwnerExpired));
            Assert.That(runtime.Scripts.Snapshot.State, Is.EqualTo("idle"));
        }
        finally
        {
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public async Task ExplicitLeaseRelease_StopsRunningScriptAndReleasesOwnedDevices()
    {
        string dir = TempDir();
        await using ServerRuntime runtime = CreateRuntime(dir);
        await using ApiHost host = new(runtime, 0);
        await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            LeaseDto lease = await AcquireLeaseAsync(host).ConfigureAwait(false);
            ScriptRunService scripts = runtime.ScriptsForOwner(lease.OwnerId);
            runtime.ConnectMcuForOwner(lease.OwnerId, new ConnectMcuRequest("mock"));
            CaptureSession capture = AttachFakeCapture(runtime, lease.OwnerId, "cam-a", new Scalar(10, 20, 200));

            using HttpResponseMessage started = await PostRunAsync(host, lease.OwnerId, "WHILE true\nWAIT 50\nEND").ConfigureAwait(false);
            Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), await started.Content.ReadAsStringAsync().ConfigureAwait(false));
            Assert.That(await WaitUntilAsync(() => scripts.Snapshot.State == "running", TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.True);

            using HttpResponseMessage released = await ReleaseLeaseAsync(host, lease.OwnerId).ConfigureAwait(false);
            Assert.That(released.StatusCode, Is.EqualTo(HttpStatusCode.OK), await released.Content.ReadAsStringAsync().ConfigureAwait(false));

            ScriptRunResultInfo result = await WaitForResultAsync(scripts, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(result.Outcome, Is.EqualTo("cancelled"), $"期望租约释放终止脚本，实际: {result.ErrorCode}");
            Assert.That(runtime.Leases.IsActive(lease.OwnerId), Is.False);
            Assert.That(runtime.Snapshot(lease.OwnerId).Mcu.Connected, Is.False);
            Assert.That(capture.State().Connected, Is.False, "租约释放后其采集会话必须断开");
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Test]
    public async Task TtlExpirySweep_StopsOwnersRunningScriptAndItsCamera()
    {
        string dir = TempDir();
        await using ServerRuntime runtime = CreateRuntime(dir, ttl: TimeSpan.FromSeconds(10));
        try
        {
            Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto lease, out _), Is.True);
            ScriptRunService scripts = runtime.ScriptsForOwner(lease.OwnerId);
            CaptureSession capture = AttachFakeCapture(runtime, lease.OwnerId, "cam-ttl", new Scalar(30, 60, 90));
            RunAcceptedDto accepted = runtime.StartRun(new ScriptRunRequestDto("content", null, null, "ttl.ecs",
                "$img = FRAME()\nWHILE true\nWAIT 50\nEND", null), lease.OwnerId);
            Assert.That(accepted.RunId, Is.Not.Empty);
            Assert.That(await WaitUntilAsync(() => scripts.Snapshot.State == "running", TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.True);

            runtime.Leases.SweepExpired(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5));

            ScriptRunResultInfo result = await WaitForResultAsync(scripts, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(result.RunId, Is.EqualTo(accepted.RunId));
            Assert.That(result.Outcome, Is.EqualTo("cancelled"));
            Assert.That(runtime.Leases.IsActive(lease.OwnerId), Is.False);
            Assert.That(capture.State().Connected, Is.False);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Test]
    public async Task ScriptFrameCapture_UsesOnlyOwningLeaseCaptureSource_AndLeavesOtherOwnersCameraAlone()
    {
        string dir = TempDir();
        await using ServerRuntime runtime = CreateRuntime(dir);
        try
        {
            Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto leaseA, out _), Is.True);
            Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto leaseB, out _), Is.True);
            CaptureSession captureA = AttachFakeCapture(runtime, leaseA.OwnerId, "cam-owner-a", new Scalar(5, 10, 240));
            CaptureSession captureB = AttachFakeCapture(runtime, leaseB.OwnerId, "cam-owner-b", new Scalar(240, 10, 5));
            ScriptRunService scriptsA = runtime.ScriptsForOwner(leaseA.OwnerId);

            // A 持有自己的采集会话时启动取帧脚本：必须绑定 cam-owner-a，而非全局或 B 的采集源。
            RunAcceptedDto runA = runtime.StartRun(new ScriptRunRequestDto("content", null, null, "vision.ecs",
                "$img = FRAME()\nWHILE true\nWAIT 50\nEND", null), leaseA.OwnerId);
            Assert.That(await WaitUntilAsync(() => scriptsA.Snapshot.State == "running", TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.True);
            // 给脚本留出进入循环并持有采集租约的时间；结束后的 run 报告落盘时校验 EffectiveConfig。
            await Task.Delay(300).ConfigureAwait(false);

            // 释放 A 的租约：A 的脚本终止、A 的相机断开，B 的脚本资源和相机均不受影响。
            runtime.Leases.Release(leaseA.OwnerId);
            ScriptRunResultInfo resultA = await WaitForResultAsync(scriptsA, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(resultA.RunId, Is.EqualTo(runA.RunId));
            Assert.That(resultA.Outcome, Is.EqualTo("cancelled"));
            Assert.That(captureA.State().Connected, Is.False);
            Assert.That(captureB.State().Connected, Is.True, "释放 A 租约绝不能断开 B 的采集会话");

            Assert.That(resultA.DiagnosticPath, Is.Not.Null.And.Not.Empty);
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(resultA.DiagnosticPath!).ConfigureAwait(false));
            JsonElement effective = report.RootElement.GetProperty("effectiveConfig");
            Assert.That(effective.GetProperty("captureSource").GetString(), Is.EqualTo("cam-owner-a"),
                "脚本取帧必须绑定启动租约自己的采集源，而不是全局主采集源");

            // A 未连接采集源时，B 的采集源绝不能作为兜底：A2 的取帧脚本直接以 capture-not-connected 失败。
            Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto leaseC, out _), Is.True);
            RunAcceptedDto runC = runtime.StartRun(new ScriptRunRequestDto("content", null, null, "vision2.ecs",
                "$img = FRAME()\nPRINT $img", null), leaseC.OwnerId);
            Assert.That(runC.RunId, Is.Not.Null);
            ScriptRunResultInfo resultC = await WaitForResultAsync(runtime.ScriptsForOwner(leaseC.OwnerId), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(resultC.RunId, Is.EqualTo(runC.RunId));
            Assert.That(resultC.Outcome, Is.EqualTo("failed"));
            Assert.That(resultC.ErrorCode, Is.EqualTo("capture-not-connected"), "不得借用其他 owner 的相机来跑脚本");
            Assert.That(captureB.State().Connected, Is.True);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Test]
    public async Task ScriptKeyInput_RequiresOwningLeaseMcu_NeverUsesAnotherOwnersMcu()
    {
        string dir = TempDir();
        await using ServerRuntime runtime = CreateRuntime(dir);
        try
        {
            Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto leaseA, out _), Is.True);
            Assert.That(runtime.Leases.TryAcquire(null, out LeaseDto leaseB, out _), Is.True);

            // B 持有 mock 单片机：A 启动含按键脚本不能使用 B 的手柄，B 的 MCU 保持连接且 A 的快照不受 B 影响。
            runtime.ConnectMcuForOwner(leaseB.OwnerId, new ConnectMcuRequest("mock"));
            RunAcceptedDto rejected = runtime.StartRun(new ScriptRunRequestDto("content", null, null, "key.ecs",
                "A 50\n", null), leaseA.OwnerId);
            ScriptRunResultInfo rejectedResult = await WaitForResultAsync(runtime.ScriptsForOwner(leaseA.OwnerId), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(rejectedResult.RunId, Is.EqualTo(rejected.RunId));
            Assert.That(rejectedResult.Outcome, Is.EqualTo("failed"));
            Assert.That(rejectedResult.ErrorCode, Is.EqualTo("device-not-connected"));
            Assert.That(runtime.GetOwnerMcu(leaseB.OwnerId).IsMockConnected, Is.True, "B 的 MCU 不应被 A 的脚本断开或占用");
            Assert.That(runtime.Snapshot(leaseA.OwnerId).Mcu.Connected, Is.False, "A 的快照不得显示 B 的 MCU 连接状态");

            // A 连接自己的 mock MCU：两个 owner 的 MCU 同时独立在线，A 脚本在 A 自己的 mock 上成功执行。
            runtime.ConnectMcuForOwner(leaseA.OwnerId, new ConnectMcuRequest("mock"));
            Assert.That(runtime.Snapshot(leaseB.OwnerId).Mcu.Connected, Is.True);
            Assert.That(runtime.Snapshot(leaseA.OwnerId).Mcu.Connected, Is.True);
            RunAcceptedDto ownRun = runtime.StartRun(new ScriptRunRequestDto("content", null, null, "key.ecs",
                "A 50\n", null), leaseA.OwnerId);
            Assert.That(ownRun.RunId, Is.Not.Null);
            ScriptRunResultInfo ownResult = await WaitForResultAsync(runtime.ScriptsForOwner(leaseA.OwnerId), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(ownResult.RunId, Is.EqualTo(ownRun.RunId));
            Assert.That(ownResult.Outcome, Is.EqualTo("succeeded"), $"自己的 mock MCU 上应成功执行: {ownResult.ErrorCode}");

            // A 释放租约只回收 A 的 MCU，绝不影响 B 仍在线的 MCU。
            runtime.Leases.Release(leaseA.OwnerId);
            Assert.That(await WaitUntilAsync(() => !runtime.Snapshot(leaseA.OwnerId).Mcu.Connected, TimeSpan.FromSeconds(3)).ConfigureAwait(false), Is.True);
            Assert.That(runtime.Snapshot(leaseB.OwnerId).Mcu.Connected, Is.True, "B 的 MCU 必须与 A 的租约释放完全隔离");
            Assert.That(runtime.GetOwnerMcu(leaseB.OwnerId).IsMockConnected, Is.True);

            runtime.Leases.Release(leaseB.OwnerId);
            Assert.That(await WaitUntilAsync(() => !runtime.Snapshot(leaseB.OwnerId).Mcu.Connected, TimeSpan.FromSeconds(3)).ConfigureAwait(false), Is.True);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }
}