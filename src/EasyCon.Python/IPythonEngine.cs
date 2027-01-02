#nullable enable

using Python.Runtime;

namespace EasyCon.Python;

/// <summary>进程内 Python 运行时状态。</summary>
public sealed record PythonRuntimeStatus(bool IsAvailable, string? PythonDllPath, string? Version, string? UnavailableReason);

public interface IPythonEngine : IDisposable
{
    PythonRuntimeStatus Status { get; }

    IPythonSession CreateSession(
        PythonSessionOptions options,
        IReadOnlyDictionary<string, object?> ports,
        CancellationToken cancellationToken);
}