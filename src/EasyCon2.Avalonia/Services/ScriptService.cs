using EasyCon.Capture;
using EasyCon.Core.Config;
using EasyCon.Core.Hosting;
using EasyCon.Core.Script;
using EasyCon.Core.Services;
using EasyCon.Script;
using EasyCon.Script.Text;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using ILogService = EasyCon.Core.Services.ILogService;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// UI 本地脚本编译器：只做编译、格式化、ECX/SCS 离线字节导出与需求分析（依赖 EasyCon.Script），
/// 不装配设备/采集/识别能力，也不执行脚本——运行/停止由 <see cref="RemoteScriptService"/> 交给 server。
/// </summary>
public class ScriptService : IScriptCompilerService
{
    private readonly ILogService _logService;
    private static readonly AsyncLocal<bool> _suppressLog = new();
    private readonly object _compileGate = new();
    private CompileResult? _session;
    private (string Source, string? FileName)? _exportSource;

    public bool HasKeyAction => _session?.KeyAction ?? false;

    /// <summary>当前编辑器编译产物的按键需求（供运行需求分析）。</summary>
    public CompileResult? CurrentCompilation
    {
        get { lock (_compileGate) return _session; }
    }

    public ScriptService(ILogService logService)
    {
        _logService = logService;
    }

    /// <summary>
    /// 在当前异步调用链内屏蔽编译日志（供功能中心页面把结果显示在页面状态文本而不刷日志窗口）。
    /// </summary>
    public static IDisposable SuppressLogging()
    {
        bool previous = _suppressLog.Value;
        _suppressLog.Value = true;
        return new SuppressLogScope(previous);
    }

    private sealed class SuppressLogScope(bool previous) : IDisposable
    {
        public void Dispose() => _suppressLog.Value = previous;
    }

    private void Log(string message)
    {
        if (!_suppressLog.Value)
            _logService.AddLog(message);
    }

    /// <summary>
    /// 获取脚本运行需求（需先编译）。设备/采集连接状态由调用方（RemoteScriptService）补充。
    /// </summary>
    public ScriptRequirements GetRequirements() => GetRequirements(false, false);

    public ScriptRequirements GetRequirements(bool deviceConnected, bool captureConnected)
    {
        CompileResult? compilation = CurrentCompilation;
        return new ScriptRequirements(
            HasKeyAction: compilation?.KeyAction ?? false,
            NeedImageRecognition: ScriptHardwareRequirements.RequiresLiveCapture(compilation),
            DeviceConnected: deviceConnected,
            CaptureConnected: captureConnected
        );
    }

    public async Task<bool> CompileAsync(string scriptText, string? fileName) =>
        await CompileSessionAsync(scriptText, fileName) is not null;

    private async Task<CompileResult?> CompileSessionAsync(string scriptText, string? fileName)
    {
        Log("开始编译...");

        try
        {
            // 编译大脚本可达数秒，放线程池执行，避免冻结调用方所在的 UI 线程
            CompileResult? compilation = await Task.Run(() => CompileContent(scriptText, fileName));
            lock (_compileGate)
            {
                _session = compilation;
                _exportSource = compilation != null ? (scriptText, fileName) : null;
            }
            return compilation;
        }
        catch (Exception ex)
        {
            lock (_compileGate)
            {
                _session = null;
                _exportSource = null;
            }
            Log($"编译异常: {ex.Message}");
            return null;
        }
    }

    public string GetFormattedCode()
    {
        CompileResult? compilation = CurrentCompilation;
        string formattedCode;
        try
        {
            formattedCode = (compilation?.FormatCode() ?? "").Trim();
        }
        catch (ArgumentNullException)
        {
            formattedCode = "";
        }
        formattedCode = Regex.Replace(formattedCode, ",(?! )", ", ");
        return formattedCode;
    }

    public Task<byte[]> BuildAsync(bool stripDebug)
    {
        (string Source, string? FileName)? snapshot;
        lock (_compileGate)
            snapshot = _exportSource;
        _ = stripDebug; // SCS 为纯 10B ECX 指令流，无调试段
        return ExportAsync(snapshot, stripDebug);
    }

    public async Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, bool stripDebug)
    {
        CompileResult? compilation = await CompileSessionAsync(scriptText, fileName);
        if (compilation is null)
            return (false, []);
        return (true, await ExportAsync((scriptText, fileName), stripDebug));
    }

    public async Task<ExportFormatProbe> ProbeFormatsAsync(string scriptText, string? fileName)
    {
        IEnumerable<string>? labels = string.IsNullOrWhiteSpace(fileName) ? null : LoadLabelNames(fileName);
        EcxBytecodeExportResult probe10B = await Task.Run(() => EcxBytecodeExportService.Export(scriptText, fileName, labels));
        VmnExportResult probeVmn1 = await Task.Run(() => VmnExportService.Export(scriptText, fileName, labels));
        return new ExportFormatProbe(
            probe10B.Success, FirstError(probe10B.Diagnostics),
            probeVmn1.Success, FirstError(probeVmn1.Diagnostics));
    }

    public async Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, EcxFormat format)
    {
        CompileResult? compilation = await CompileSessionAsync(scriptText, fileName);
        if (compilation is null)
            return (false, []);
        byte[] bytes = format == EcxFormat.Vmn1
            ? await ExportVmn1Async(scriptText, fileName)
            : await ExportAsync((scriptText, fileName), stripDebug: true);
        return (true, bytes);
    }

    private static string? FirstError(IEnumerable<Diagnostic> diagnostics)
        => diagnostics.FirstOrDefault(d => d.IsError)?.Message;

    private async Task<byte[]> ExportVmn1Async(string source, string? fileName)
    {
        try
        {
            IEnumerable<string>? labels = string.IsNullOrWhiteSpace(fileName) ? null : LoadLabelNames(fileName);
            VmnExportResult export = await Task.Run(() => VmnExportService.Export(source, fileName, labels));
            foreach (Diagnostic diagnostic in export.Diagnostics.Where(d => d.IsError))
                Log($"ECX（VMN1）导出失败: {FormatDiagnosticLocation(diagnostic.Location, fileName)}: {diagnostic.Message}");
            if (!export.Success)
                return [];
            Log($"ECX（VMN1）导出完成: {export.Bytes!.Length} 字节");
            return export.Bytes;
        }
        catch (Exception ex)
        {
            Log($"ECX（VMN1）导出失败: {ex.Message}");
            return [];
        }
    }

    private async Task<byte[]> ExportAsync((string Source, string? FileName)? snapshot, bool stripDebug)
    {
        _ = stripDebug;
        try
        {
            if (snapshot is not { } snap)
            {
                Log("SCS 导出失败: 没有可导出的已编译脚本");
                return [];
            }

            string? sourcePath = snap.FileName;
            IEnumerable<string>? labels = string.IsNullOrWhiteSpace(sourcePath) ? null : LoadLabelNames(sourcePath);
            EcxBytecodeExportResult export = await Task.Run(() => EcxBytecodeExportService.Export(snap.Source, sourcePath, labels));
            foreach (Diagnostic diagnostic in export.Diagnostics.Where(d => d.IsError))
            {
                string location = FormatDiagnosticLocation(diagnostic.Location, sourcePath);
                Log($"SCS 导出失败: {location}: {diagnostic.Message}");
            }

            if (!export.Success)
            {
                if (!export.Diagnostics.Any(d => d.IsError))
                    Log("SCS 导出失败: 脚本不满足 SCS 导出限制");
                return [];
            }

            Log($"SCS 导出完成: {export.Bytes!.Length} 字节");
            return export.Bytes;
        }
        catch (Exception ex)
        {
            Log($"SCS 导出失败: {ex.Message}");
            return [];
        }
    }

    // ── 私有方法 ────────────────────────────────

    // 编译选项与能力装配都走 EasyCon.Script：宿主不手写 CompileOptions 字面量，避免与 CLI 漂移。
    static CompileOptions Options(ImmutableHashSet<string>? extVars) => ScriptCompileProfiles.Interactive(extVars);

    /// <summary>编译并落诊断日志；出错返回 null。</summary>
    CompileResult? CompileCore(Func<CompileResult> compile, string? sourcePath = null)
    {
        CompileResult result = compile();
        ImmutableArray<Diagnostic> diag = result.Diagnostics;
        if (diag.HasErrors())
        {
            var errors = diag.Where(d => d.IsError).DistinctStable();
            foreach (Diagnostic error in errors)
            {
                string location = FormatDiagnosticLocation(error.Location, sourcePath);
                Log($"{location}: {error.Message}");
            }
            return null;
        }

        if (result.Image == null)
        {
            Log("编译错误: 编译未生成可运行镜像");
            return null;
        }

        Log("编译完成");
        return result;
    }

    CompileResult? CompileContent(string content, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return CompileCore(() => Compilation.CompileSource(content, Options(null)));
        }

        string fullPath = Path.GetFullPath(fileName);
        ImmutableHashSet<string> labels = LoadLabelNames(fullPath);
        return CompileCore(() => Compilation.CompileSource(content, fullPath, Options(labels)), fullPath);
    }

    /// <summary>
    /// 发现脚本目录与默认标签根下的标签名（ImgLabel 目录中的 *.IL），供编译器设置 ExtVars。
    /// 仅做纯名称发现，不装配 Maa/转换器。
    /// </summary>
    static ImmutableHashSet<string> LoadLabelNames(string scriptPath)
    {
        string scriptBasePath = Path.GetDirectoryName(Path.GetFullPath(scriptPath)) ?? "";
        string[] directories =
        [
            Path.Combine(scriptBasePath, "ImgLabel"),
            Path.Combine(AppPaths.DataDir, "ImgLabel"),
        ];
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (string directory in directories)
        {
            if (!Directory.Exists(directory)) continue;
            foreach (string file in Directory.GetFiles(directory, "*.IL").Order(StringComparer.Ordinal))
            {
                try
                {
                    ImgLabel label = ImgLabel.Load(file);
                    names.Add(label.name);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
                {
                    // 与运行侧一致：损坏标签跳过，运行时由 server 诊断。
                }
            }
        }
        return [.. names];
    }

    static string FormatDiagnosticLocation(TextLocation location, string? sourcePath)
    {
        int line = location.StartLine + 1;
        if (string.IsNullOrWhiteSpace(location.FileName))
            return $"行 {line}";

        string fileName = location.FileName;
        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? "";
            if (Path.IsPathRooted(fileName))
                fileName = Path.GetRelativePath(baseDirectory, Path.GetFullPath(fileName));
        }
        return $"{fileName.Replace('\\', '/')}:{line}";
    }
}