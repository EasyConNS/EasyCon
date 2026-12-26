#nullable enable

namespace EasyCon.Python;

public interface IPythonSession : IDisposable
{
    IReadOnlyList<PythonDiagnostic> ValidateSyntax(string fileName, string code);

    void Execute(string code, string? fileName = null);
}