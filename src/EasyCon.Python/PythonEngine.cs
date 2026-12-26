#nullable enable

using Python.Runtime;

namespace EasyCon.Python;

/// <summary>Python.NET 运行时引擎：单例初始化 CPython，负责创建绑定能力端口的会话。</summary>
public sealed class PythonEngine : IPythonEngine
{
    private bool _disposed;

    public PythonRuntimeStatus Status
    {
        get
        {
            if (PythonRuntime.InitializedDllPath is string initializedDll)
            {
                return new PythonRuntimeStatus(true, initializedDll, PythonRuntime.Version, null);
            }

            return PythonDllLocator.TryResolve(out string? path, out string? error)
                ? new PythonRuntimeStatus(true, path, null, null)
                : new PythonRuntimeStatus(false, null, null, error ?? "Python runtime not found");
        }
    }

    public IPythonSession CreateSession(
        PythonSessionOptions options,
        IReadOnlyDictionary<string, object?> ports,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ports);

        PythonRuntime.EnsureInitialized(options.PythonDllPath, options.LibraryDirectory);
        return new PythonSession(options, ports, cancellationToken);
    }

    public void Dispose()
    {
        _disposed = true;
        // CPython cannot be cleanly re-initialized after Py_Finalize in the same process;
        // leave interpreter alive for the host lifetime and let sessions clean up per run.
    }
}