using EasyCon.Core.Capabilities;
using EasyCon.Core.Hosting;
using EasyCon.Core.LLM.Agent.Tools;
using EasyCon.Core.LLM.Tools;
using EasyCon.Core.Runner;
using EasyCon.Core.Script;
using EasyCon.Script;
using EasyScript;

namespace EasyCon.Core.Scripting;

/// <summary>eval_ecs 的 Core 侧执行栈：编译片段、装配只读能力（无 Pad）并运行 EcxVm。</summary>
public static class EvalEcsRuntime
{
    private const int TimeoutSeconds = 15;
    private const int MaxLines = 200;

    public static Task<ToolResult> ExecuteAsync(
        string code, ICaptureSource? capture, IOcrService? ocr, CancellationToken ct)
    {
        try
        {
            var engine = new EasyScriptEngine();
            var session = engine.FromSource(code, new ScriptHostOptions
            {
                Compile = ScriptCompileProfiles.Interactive([])
            });

            if (session.Info.Image is not { } image)
            {
                var diags = string.Join("\n", session.Info.Diagnostics
                    .Where(d => d.IsError)
                    .Select(d => d.Message)
                    .Take(10));
                return Task.FromResult(ToolResult.Error($"[错误] 片段编译失败:\n{diags}"));
            }

            var lines = new List<string>();
            using CapabilityLease lease = ScriptHostAssembler.Assemble(new ScriptHostContext
            {
                Console = new ConsoleRecorder(lines),
                CaptureSource = capture,
                Ocr = ocr,
                BorrowOcr = true,
            });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            try
            {
                EcxVm.Run(image, lease.Capabilities, timeoutCts.Token, null, session.Info.NativeSymbols);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Task.FromResult(ToolResult.Error($"[错误] eval 超时（{TimeoutSeconds} 秒），请简化片段或缩小识别区域。"));
            }
            catch (ScriptException ex)
            {
                return Task.FromResult(ToolResult.Error($"[错误] 运行出错: {ex.Message}"));
            }

            if (lines.Count == 0)
                return Task.FromResult(ToolResult.Ok("(无 PRINT 输出)"));

            var shown = lines.Take(MaxLines);
            var text = string.Join("\n", shown);
            if (lines.Count > MaxLines)
                text += $"\n[输出过长已截断：共 {lines.Count} 行，仅保留前 {MaxLines} 行]";
            return Task.FromResult(ToolResult.Ok(text));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResult.Error($"[错误] eval 执行异常: {ex.Message}"));
        }
    }

    /// <summary>捕获 PRINT/ALERT 输出的轻量 IO 适配。</summary>
    sealed class ConsoleRecorder(List<string> lines) : IConsoleIo
    {
        public void Print(string message, bool newline = true)
        {
            lines.Add(message);
            if (lines.Count > MaxLines + 50)
                lines.RemoveAt(0);   // 防失控脚本撑爆内存；正式截断在结果组装处
        }

        public void Alert(string message) => lines.Add("[ALERT] " + message);

        public string ReadLine() => "";

        public bool TryReadLine(out string line)
        {
            line = "";
            return false;
        }
    }
}