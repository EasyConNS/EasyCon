namespace EasyCon2.Avalonia.Services;

/// <summary>MCU 导出字节码格式：原始 10B 定长 ECX 指令流，或 ECX1 容器（VM2 寄存器计划）。</summary>
public enum EcxFormat
{
    Ecx10B,
    Ecx1,
}

/// <summary>双格式导出可行性探测结果（不可生成者置灰，Reason 为首条错误）。</summary>
public sealed record ExportFormatProbe(bool Can10B, string? Reason10B, bool CanEcx1, string? ReasonEcx1);

/// <summary>UI 本地脚本编译器端口：编译、格式化、ECX 烧录字节导出与运行需求分析。</summary>
public interface IScriptCompilerService
{
    bool HasKeyAction { get; }
    Task<bool> CompileAsync(string scriptText, string? fileName);
    string GetFormattedCode();
    /// <summary>按 ECX 限制检查当前编译快照并导出原始 10B 定长指令流（供 .ecx 烧录）。stripDebug 保留兼容，纯指令流无调试段。</summary>
    Task<byte[]> BuildAsync(bool stripDebug);
    /// <summary>编译指定源码并导出原始 10B 定长 ECX 指令流（后缀 .ecx）。编译失败或不满足 ECX 导出限制时返回空字节。</summary>
    Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, bool stripDebug);
    /// <summary>探测当前脚本对两种 MCU 格式的可导出性（各自内置能力检查；不生成产物）。</summary>
    Task<ExportFormatProbe> ProbeFormatsAsync(string scriptText, string? fileName);
    /// <summary>编译指定源码并按选定格式导出 MCU 字节码。编译失败或不满足该格式限制时返回空字节。</summary>
    Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, EcxFormat format);

    /// <summary>
    /// 获取脚本运行需求（需先编译）。
    /// </summary>
    ScriptRequirements GetRequirements();
}

public interface IScriptService : IScriptCompilerService
{
    bool IsRunning { get; }
    event Action<bool> IsRunningChanged;
    void Run(string scriptPath, string[]? args = null);
    void RunFromContent(string content, string[]? args = null, string? fileName = null);
    void Stop();
}