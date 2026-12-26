#nullable enable

namespace EasyCon.Python;

/// <summary>脚本入口与语法预检结果。</summary>
public sealed record PythonScriptInfo(
    string FileName,
    IReadOnlyList<PythonDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.IsError);
}