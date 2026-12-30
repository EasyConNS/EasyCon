using EasyCon.Server;
using System.CommandLine;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace EasyCon2.CLI;

/// <summary>
/// serve：启动 EasyCon 后台 server（HTTP + SSE + WebSocket，loopback）。
/// 前台 UI 通过它管理设备、执行脚本、接收状态事件。
/// </summary>
public static class ServeCommand
{
    public static Command Create()
    {
        var command = new Command("serve", "启动 EasyCon 后台 server（HTTP/SSE/WebSocket，loopback；前台 UI 的后端）");
        var portOption = new Option<int>("--port")
        {
            Description = "监听端口（默认 19391，0 = 自动分配）",
            DefaultValueFactory = _ => 19391,
        };
        var mcpOption = new Option<bool>("--mcp-allow-dangerous")
        {
            Description = "允许 MCP 调用需要确认的危险工具",
            DefaultValueFactory = _ => false,
        };
        var parentOption = new Option<int?>("--parent-pid")
        {
            Description = "父进程 PID；父进程退出时 server 自动退出",
        };
        var ocrOption = new Option<string?>("--ocr-profile")
        {
            Description = "OCR 配置档（Maa OCR 参数映射 JSON 路径）",
        };
        var pythonDllOption = new Option<string?>("--python-dll")
        {
            Description = "CPython 共享库路径（server 运行 .py 脚本时使用）",
        };
        Option<string?> ownerTtlOption = new Option<string?>("--owner-ttl")
        {
            Description = "owner 租约闲置超时（分钟数如 30，或 hh:mm:ss 时长；默认 30 分钟）",
        };
        command.Options.Add(portOption);
        command.Options.Add(mcpOption);
        command.Options.Add(parentOption);
        command.Options.Add(ocrOption);
        command.Options.Add(pythonDllOption);
        command.Options.Add(ownerTtlOption);
        command.SetAction((parseResult, cancellationToken) =>
            RunAsync(
                parseResult.GetValue(portOption),
                parseResult.GetValue(mcpOption),
                parseResult.GetValue(parentOption),
                parseResult.GetValue(ocrOption),
                parseResult.GetValue(pythonDllOption),
                parseResult.GetValue(ownerTtlOption),
                cancellationToken));
        return command;
    }

    private static async Task<int> RunAsync(int port, bool mcpAllowDangerous, int? parentPid, string? ocrProfile,
        string? pythonDllPath, string? ownerTtlText, CancellationToken ct)
    {
        TimeSpan? ownerTtl = ParseOwnerTtl(ownerTtlText);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        if (parentPid is > 0)
        {
            _ = WatchParentAsync(parentPid.Value, cts);
        }

        ServerRuntime runtime = new(ocrProfile, pythonDllPath: pythonDllPath, ownerTtl: ownerTtl);
        int actualPort = port;
        try
        {
            await using ApiHost host = new(runtime, actualPort, mcpAllowDangerous, () => cts.Cancel());
            await host.StartAsync(cts.Token);
            if (port == 0)
            {
                actualPort = host.Port;
            }
            Console.WriteLine($"EasyCon server 已启动: {host.BaseUrl}（MCP: {host.BaseUrl}/mcp）");
            Console.WriteLine("  GET  /                             运行状态首页");
            Console.WriteLine("  GET  /api/v1/health                健康检查");
            Console.WriteLine("  GET  /api/v1/snapshot              状态快照（设备/采集/脚本/选项/日志/告警）");
            Console.WriteLine("  GET  /api/v1/events                SSE 状态事件（Last-Event-ID 续传）");
            Console.WriteLine("  GET  /api/v1/devices/mcu/ports     单片机串口列表");
            Console.WriteLine("  POST /api/v1/devices/mcu/connect   {endpoint}（auto/null = 自动）");
            Console.WriteLine("  POST /api/v1/devices/mcu/disconnect");
            Console.WriteLine("  POST /api/v1/devices/mcu/command   原 GUI 设备维护命令（flash/reset 等）");
            Console.WriteLine("  PUT  /api/v1/devices/mcu/debug     {enabled}");
            Console.WriteLine("  GET  /api/v1/capture/sources       采集源列表");
            Console.WriteLine("  POST /api/v1/capture/connect       {sourceId, backend}");
            Console.WriteLine("  POST /api/v1/capture/disconnect");
            Console.WriteLine("  GET  /api/v1/capture/stream        MJPEG 实时帧");
            Console.WriteLine("  POST /api/v1/runs                  运行脚本（项目路径或脚本内容文本）");
            Console.WriteLine("  GET  /api/v1/runs/current          当前运行状态");
            Console.WriteLine("  GET  /api/v1/runs?limit=20         最近运行记录");
            Console.WriteLine("  GET  /api/v1/runs/{runId}          单次运行记录");
            Console.WriteLine("  POST /api/v1/runs/current/stop     停止当前 owner 的运行（按租约头推导）");
            Console.WriteLine("  PATCH /api/v1/options              {ocrProfile}");
            Console.WriteLine("  POST /api/v1/pad/current           创建/获取手动输入会话（每租约单例）");
            Console.WriteLine("  DELETE /api/v1/pad/current         结束当前 owner 的手柄会话");
            Console.WriteLine("  GET  /api/v1/pad/current/ws        手动输入 WebSocket（按租约头推导）");
            Console.WriteLine("  POST /api/v1/shutdown              优雅关闭");
            Console.WriteLine("  POST /mcp                          MCP（Streamable HTTP，与 API 同端口）");
            Console.WriteLine("  鉴权：/api/v1 下的接口（含 SSE 与 WebSocket 握手）要求请求头 Authorization: Bearer <token>");
            Console.WriteLine("        token 用协议内置的固定 token（ApiAuth.DefaultToken）；/mcp 本轮不校验");
            Console.WriteLine("按 Ctrl+C 退出。");

            try
            {
                await Task.Delay(Timeout.Infinite, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
            return 0;
        }
        catch (Exception ex) when (ex is HttpListenerException or SocketException)
        {
            Console.Error.WriteLine($"错误: server 启动失败（端口 {port}）: {ex.Message}");
            return 1;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            await runtime.DisposeAsync();
        }
    }

    private static async Task WatchParentAsync(int parentPid, CancellationTokenSource cts)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(1000, cts.Token);
                if (parent.HasExited)
                {
                    cts.Cancel();
                    return;
                }
            }
        }
        catch (ArgumentException)
        {
            cts.Cancel();
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
            cts.Cancel();
        }
    }

    private static TimeSpan? ParseOwnerTtl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double minutes))
        {
            return minutes > 0 ? TimeSpan.FromMinutes(minutes) : throw new ArgumentException("--owner-ttl 必须大于 0 分钟");
        }

        if (TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out TimeSpan span) && span > TimeSpan.Zero)
        {
            return span;
        }

        throw new ArgumentException($"无效的 --owner-ttl 值: {text}（示例: 30 或 00:30:00）");
    }
}