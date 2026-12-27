namespace EasyCon2.Avalonia.Services;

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