#nullable enable

namespace EasyCon.Python;

/// <summary>Python 脚本诊断项（语法错误或运行时异常摘要）。</summary>
public sealed record PythonDiagnostic(
    string Severity,
    string Message,
    string FileName,
    int Line,
    int Column)
{
    public bool IsError => Severity == "error";

    public override string ToString() => $"{FileName}({Line},{Column}): {Severity} {Message}";
}