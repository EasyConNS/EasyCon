#nullable enable

using EasyCon.Protocol;

namespace EasyCon.Client;

/// <summary>告警/通知事件 WebSocket 流客户端抽象（供 GUI 与测试替身使用）。</summary>
public interface IFundClient : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken ct = default);

    IAsyncEnumerable<ServerEventEnvelope> StreamAsync(CancellationToken ct = default);

    bool IsOpen { get; }
}