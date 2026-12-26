#nullable enable
using EasyCon.Core.Capabilities;
using EasyCon.Python;
using System.Runtime.ExceptionServices;

namespace EasyCon.Core.Scripting;

/// <summary>
/// Python 脚本执行入口：在 <see cref="ScriptHostAssembler"/> 装配好的 <see cref="CapabilitySet"/> 之上
/// 运行 Python 代码，负责语法预检、能力端口投影与结构化错误日志。
/// 每次运行在专用单线程上执行（Blender 线程模型约束），不创建 Python 后台线程。
/// </summary>
public static class PythonScriptRunner
{
    public static void Run(
        string code,
        string? fileName,
        PythonSessionOptions options,
        CapabilitySet capabilities,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(log);

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunCore(code, fileName, options, capabilities, log, cancellationToken);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            Name = "EasyCon.Python.Script",
            IsBackground = true,
        };
        thread.Start();
        // 取消通过传入的 token 协同传导给 PythonSession/timers/delay；这里必须等 Python 线程退出后再释放租约。
        thread.Join();

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void RunCore(string code, string? fileName, PythonSessionOptions options,
        CapabilitySet capabilities, Action<string> log, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, object?> ports = PythonPorts.FromCapabilitySet(capabilities);
        using var engine = new PythonEngine();
        using IPythonSession session = engine.CreateSession(options, ports, cancellationToken);

        IReadOnlyList<PythonDiagnostic> diagnostics = session.ValidateSyntax(fileName ?? "<script>", code);
        if (diagnostics.Count != 0)
        {
            foreach (PythonDiagnostic d in diagnostics)
                log($"{d.FileName}({d.Line},{d.Column}): error {d.Message}");
            throw new PythonScriptException($"Python 语法错误: {diagnostics[0].Message}",
                string.Join(Environment.NewLine, diagnostics.Select(d => $"{d.FileName}:{d.Line}: {d.Message}")),
                fileName ?? "<script>", diagnostics[0].Line);
        }

        log($"Python {PythonRuntime.Version} 开始执行: {fileName ?? "<script>"}");
        session.Execute(code, fileName);
    }

    /// <summary>把能力端口的 <c>.pyi</c> 存根写入目录（供编辑器补全）。</summary>
    public static IReadOnlyList<string> WriteTypings(string outputDirectory)
        => PythonStubGenerator.WriteStubsTo(outputDirectory);
}