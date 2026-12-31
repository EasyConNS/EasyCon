#nullable enable
using EasyCon.Client;
using EasyCon.Protocol;

namespace EasyCon.Tests.Server;

/// <summary>
/// owner 请求头端点矩阵的路径归一化回归：带查询串/绝对 URL 的受闸门端点必须仍判定为需要 owner。
/// 起因：Unix 上 Uri.TryCreate(UriKind.Absolute) 把 "/api/...?x=1" 解析成 file:// 绝对 URI
/// （? 被转义为 %3F 留在路径里），旧实现据此匹配端点矩阵失败，请求漏带 X-EasyCon-Owner
/// 且 409 后不自动重签，GUI 表现为「无法枚举所选采集后端: 缺少 X-EasyCon-Owner 请求头」。
/// </summary>
[TestFixture]
public sealed class ClientOwnerHeaderTests
{
    [TestCase(ApiRoutes.CaptureSources + "?backend=ANY")]
    [TestCase(ApiRoutes.CaptureConnect + "?x=1")]
    [TestCase(ApiRoutes.Events + "?lastEventId=5")]
    [TestCase(ApiRoutes.Runs + "?limit=20")]
    [TestCase(ApiRoutes.RunsCurrent)]
    [TestCase(ApiRoutes.Runs + "/sample")]
    [TestCase(ApiRoutes.PadCurrentWs + "?x=1")]
    [TestCase(ApiRoutes.AlertsStream + "?x=1")]
    [TestCase(ApiRoutes.McuCommand + "?x=1")]
    [TestCase(ApiRoutes.Snapshot + "?x=1")]
    [TestCase("http://127.0.0.1:19391" + ApiRoutes.CaptureSources + "?backend=ANY")]
    [TestCase("https://example.test" + ApiRoutes.CaptureSources + "?backend=ANY")]
    public void GatedEndpoint_WithQuery_RequiresOwner(string path)
    {
        Assert.That(ConnectedServer.RequiresOwnerHeader(path), Is.True, path);
    }

    [TestCase(ApiRoutes.CaptureSources)]
    [TestCase(ApiRoutes.Events)]
    [TestCase(ApiRoutes.PadCurrent)]
    public void GatedEndpoint_WithoutQuery_RequiresOwner(string path)
    {
        Assert.That(ConnectedServer.RequiresOwnerHeader(path), Is.True, path);
    }

    [Test]
    public void MethodGatedEndpoints_WithQuery_RequireOwner()
    {
        Assert.That(ConnectedServer.RequiresOwnerHeader(ApiRoutes.LeasesCurrent + "?x=1", HttpMethod.Delete), Is.True);
        Assert.That(ConnectedServer.RequiresOwnerHeader(ApiRoutes.Runs + "?x=1", HttpMethod.Post), Is.True);
        Assert.That(ConnectedServer.RequiresOwnerHeader(ApiRoutes.RunsCurrentStop + "?x=1", HttpMethod.Post), Is.True);
        Assert.That(ConnectedServer.RequiresOwnerHeader(ApiRoutes.AlertsTest, HttpMethod.Post), Is.True);
        Assert.That(ConnectedServer.RequiresOwnerHeader(ApiRoutes.AlertsConfig, HttpMethod.Put), Is.True);
    }

    [TestCase(ApiRoutes.Health + "?x=1")]
    [TestCase(ApiRoutes.Leases + "?x=1")]
    public void SharedOrUngatedEndpoint_DoesNotRequireOwnerByGet(string path)
    {
        Assert.That(ConnectedServer.RequiresOwnerHeader(path), Is.False, path);
    }

    [Test]
    public void LeaseAcquire_DoesNotRequireOwner()
    {
        Assert.That(ConnectedServer.RequiresOwnerHeader(ApiRoutes.Leases, HttpMethod.Post), Is.False);
    }

    [Test]
    public void NonNetworkAbsoluteUri_IsNotTreatedAsApiPath()
    {
        // Unix 上相对路径会被 Uri.TryCreate 误解析为 file:// 绝对 URI；它不是 API 路径，不得命中矩阵。
        Assert.That(ConnectedServer.RequiresOwnerHeader("file:///api/v1/capture/sources%3Fbackend=ANY"), Is.False);
    }
}