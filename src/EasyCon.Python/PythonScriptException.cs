#nullable enable

namespace EasyCon.Python;

/// <summary>Python 脚本语法或运行时失败的包装异常，保留干净的 Python traceback 与行号。</summary>
public sealed class PythonScriptException : Exception
{
    public PythonScriptException(
        string message,
        string pythonTraceback,
        string fileName,
        int line,
        Exception? innerException = null)
        : base(message, innerException)
    {
        PythonTraceback = pythonTraceback;
        FileName = fileName;
        Line = line;
    }

    public string PythonTraceback { get; }

    public string FileName { get; }

    public int Line { get; }

    public override string ToString() => PythonTraceback.Length > 0 ? PythonTraceback : base.ToString();
}