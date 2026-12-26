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
/// UI 本地脚本编译器：只做编译、格式化、ECX 导出与需求分析（依赖 EasyCon.Script），
/// 不装配设备/采集/识别能力，也不执行脚本——运行/停止由 <see cref="RemoteScriptService"/> 交给 server。
/// </summary>
public class ScriptService : IScriptCompilerService
{
    private const int MaxExportDiagnosticNotes = 8;

    private readonly ILogService _logService;
    private readonly object _compileGate = new();
    private CompileResult? _session;
    private CompileResult? _exportCompilation;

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
        _logService.AddLog("开始编译...");

        try
        {
            // 编译大脚本可达数秒，放线程池执行，避免冻结调用方所在的 UI 线程
            CompileResult? compilation = await Task.Run(() => CompileContent(scriptText, fileName));
            lock (_compileGate)
            {
                _session = compilation;
                _exportCompilation = compilation;
            }
            return compilation;
        }
        catch (Exception ex)
        {
            lock (_compileGate)
            {
                _session = null;
                _exportCompilation = null;
            }
            _logService.AddLog($"编译异常: {ex.Message}");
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
        CompileResult? compilation;
        lock (_compileGate)
            compilation = _exportCompilation;
        return ExportAsync(compilation, stripDebug);
    }

    public async Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, bool stripDebug)
    {
        CompileResult? compilation = await CompileSessionAsync(scriptText, fileName);
        if (compilation is null)
            return (false, []);
        return (true, await ExportAsync(compilation, stripDebug));
    }

    private async Task<byte[]> ExportAsync(CompileResult? compilation, bool stripDebug)
    {
        try
        {
            if (compilation == null)
            {
                _logService.AddLog("ECX 导出失败: 没有可导出的已编译脚本");
                return [];
            }

            string? sourcePath = compilation.MainTree?.Text.FileName;
            EcxExportResult export = await Task.Run(() => EcxExportService.Export(compilation, stripDebug));
            foreach (Diagnostic diagnostic in export.Diagnostics.Where(d => d.IsError))
            {
                string location = FormatDiagnosticLocation(diagnostic.Location, sourcePath);
                _logService.AddLog($"ECX 导出失败: {location}: {diagnostic.Message}");
                foreach (DiagnosticNote note in diagnostic.Notes.Take(MaxExportDiagnosticNotes))
                    _logService.AddLog($"  {FormatDiagnosticLocation(note.Location, sourcePath)}: {note.Message}");
                int omittedNotes = diagnostic.Notes.Length - MaxExportDiagnosticNotes;
                if (omittedNotes > 0)
                    _logService.AddLog($"  另有 {omittedNotes} 处附注。保存脚本后，用 ezcon compile --diagnostic-format json <脚本路径> 查看全部。");
            }

            if (!export.Success)
            {
                if (!export.Diagnostics.Any(d => d.IsError))
                    _logService.AddLog("ECX 导出失败: 编译未生成可分发镜像");
                return [];
            }

            _logService.AddLog($"ECX 导出完成: {export.Bytes!.Length} 字节");
            return export.Bytes;
        }
        catch (Exception ex)
        {
            _logService.AddLog($"ECX 导出失败: {ex.Message}");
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
                _logService.AddLog($"{location}: {error.Message}");
            }
            return null;
        }

        if (result.Image == null)
        {
            _logService.AddLog("编译错误: 编译未生成可运行镜像");
            return null;
        }

        _logService.AddLog("编译完成");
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