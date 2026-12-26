namespace EasyCon2.Avalonia.Services;

/// <summary>UI 本地脚本编译器端口：编译、格式化、ECX 导出与运行需求分析。</summary>
public interface IScriptCompilerService
{
    bool HasKeyAction { get; }
    Task<bool> CompileAsync(string scriptText, string? fileName);
    string GetFormattedCode();
    /// <summary>检查当前编译会话的离线能力并导出 ECX。stripDebug 控制是否省略调试段。</summary>
    Task<byte[]> BuildAsync(bool stripDebug);
    /// <summary>编译指定源码并从本次结果导出 ECX。编译或导出失败时返回空字节。</summary>
    Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, bool stripDebug);

    /// <summary>
    /// 获取脚本运行需求（需先编译）。
    /// </summary>
    ScriptRequirements GetRequirements();
}

public interface IScriptService : IScriptCompilerService
{
    bool IsRunning { get; }
    bool HighResolutionTiming { get; set; }
    event Action<bool> IsRunningChanged;
    void Run(string scriptPath, string[]? args = null);
    void RunFromContent(string content, string[]? args = null, string? fileName = null);
    void Stop();
}