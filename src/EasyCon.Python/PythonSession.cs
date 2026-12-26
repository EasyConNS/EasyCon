#nullable enable

using EasyCon.Core.Capabilities;
using EasyCon.Python.Plugins;
using Python.Runtime;
using System.Reflection;
using System.Text.RegularExpressions;

namespace EasyCon.Python;

/// <summary>一次 Python 脚本运行的会话：线程安全地获取 GIL、隔离模块与 sys.path、重定向 stdout/stderr。</summary>
public sealed class PythonSession : IPythonSession
{
    private readonly PythonSessionOptions _options;
    private readonly IReadOnlyDictionary<string, object?> _ports;
    private readonly CancellationToken _token;
    private bool _disposed;

    internal PythonSession(PythonSessionOptions options, IReadOnlyDictionary<string, object?> ports, CancellationToken token)
    {
        _options = options;
        _ports = ports;
        _token = token;
    }

    public IReadOnlyList<PythonDiagnostic> ValidateSyntax(string fileName, string code)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string name = string.IsNullOrWhiteSpace(fileName) ? "<script>" : fileName;

        using (Py.GIL())
        {
            using PyObject builtins = Py.Import("builtins");
            using PyObject compileFn = builtins.GetAttr("compile");
            try
            {
                using PyObject compiled = compileFn.Invoke(new PyObject[] { new PyString(code), new PyString(name), new PyString("exec") });
                return Array.Empty<PythonDiagnostic>();
            }
            catch (PythonException pyEx)
            {
                string kind = GetExceptionTypeName(pyEx);
                string msg = pyEx.Value is { } v0 ? GetIntOrStrAttr(v0, "msg") ?? pyEx.Format().Trim() : pyEx.Format().Trim();
                int line = pyEx.Value is { } v1 ? GetIntAttr(v1, "lineno") ?? 1 : 1;
                int col = pyEx.Value is { } v2 ? GetIntAttr(v2, "offset") ?? 1 : 1;
                return new[]
                {
                    new PythonDiagnostic(kind == "SyntaxError" || kind == "IndentationError" ? "error" : "error", msg, name, line, col),
                };
            }
        }
    }

    public void Execute(string code, string? fileName = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(code);
        string scriptName = string.IsNullOrWhiteSpace(fileName) ? "<script>" : fileName;

        using (Py.GIL())
        {
            _token.ThrowIfCancellationRequested();

            var bridge = new PythonBridge(_ports, _token);
            using PyModule bridgeModule = new PyModule("_easycon_bridge_module");
            bridgeModule.Set("bridge", bridge);

            using PyObject sys = Py.Import("sys");
            using PyObject sysModules = sys.GetAttr("modules");
            using PyObject oldMain = sysModules.InvokeMethod("get", new PyObject[] { new PyString("__main__") });
            using PyObject oldPath = sys.GetAttr("path");
            using PyObject newPath = oldPath.InvokeMethod("copy", Array.Empty<PyObject>());
            if (!string.IsNullOrWhiteSpace(_options.ProjectDirectory) && Directory.Exists(_options.ProjectDirectory))
            {
                newPath.InvokeMethod("insert", new PyObject[] { new PyInt(0), new PyString(Path.GetFullPath(_options.ProjectDirectory)) });
            }
            using PyObject oldArgv = sys.GetAttr("argv");
            var argvItems = new List<PyObject> { new PyString(scriptName) };
            argvItems.AddRange(_options.Arguments.Select(a => (PyObject)new PyString(a)));
            PyObject newArgv = new PyList(argvItems.ToArray());
            foreach (PyObject item in argvItems)
                item.Dispose();
            using PyObject oldOut = sys.GetAttr("stdout");
            using PyObject oldErr = sys.GetAttr("stderr");

            using PyObject easyconPkg = Py.Import("easycon");
            using PyObject bridgePyBridge = bridgeModule.GetAttr("bridge");
            using PyObject bridgeSubmodule = Py.Import("easycon._bridge");
            using PyObject writerType = bridgeSubmodule.GetAttr("LineWriter");
            using PyObject writerOut = writerType.Invoke(new PyObject[] { bridgePyBridge, MakeBool(false) });
            using PyObject writerErr = writerType.Invoke(new PyObject[] { bridgePyBridge, MakeBool(true) });

            PyModule? mainMod = new PyModule("__main__");
            PythonPluginHost? pluginHost = null;
            bool bound = false;
            bool swappedMain = false;

            try
            {
                sys.SetAttr("path", newPath);
                sys.SetAttr("argv", newArgv);
                sys.SetAttr("stdout", writerOut);
                sys.SetAttr("stderr", writerErr);
                sysModules.SetItem(new PyString("__main__"), mainMod);
                swappedMain = true;
                mainMod.Set("__file__", scriptName);
                mainMod.Set("__name__", "__main__");

                easyconPkg.GetAttr("_bind").Invoke(new PyObject[] { bridgePyBridge });
                bound = true;

                pluginHost = new PythonPluginHost(Log, _options.ProjectDirectory ?? (Path.IsPathRooted(scriptName) ? Path.GetDirectoryName(scriptName) : Directory.GetCurrentDirectory()));
                if (_options.EnablePlugins)
                {
                    string? pluginsDir = ResolvePluginsDirectory(scriptName);
                    foreach (string manifest in PythonPluginHost.Discover(pluginsDir))
                    {
                        pluginHost.Load(manifest);
                    }
                }

                foreach (string explicitPlugin in _options.PreloadPlugins)
                {
                    pluginHost.Load(explicitPlugin);
                }

                using PyObject builtins = Py.Import("builtins");
                PyObject? compiled = null;
                try
                {
                    compiled = builtins.GetAttr("compile").Invoke(new PyObject[] { new PyString(code), new PyString(scriptName), new PyString("exec") });
                }
                catch (PythonException pyEx) when (GetExceptionTypeName(pyEx) is "SyntaxError" or "IndentationError")
                {
                    throw ToScriptException(pyEx, scriptName);
                }

                using (compiled)
                {
                    using PyObject execFn = builtins.GetAttr("exec");
                    using PyObject globalsDict = mainMod.GetAttr("__dict__");
                    execFn.Invoke(new PyObject[] { compiled, globalsDict });
                }

                if (_options.DrainTimers)
                {
                    DrainRemainingTimers(bridgePyBridge);
                }
            }
            catch (PythonException pyEx)
            {
                if (GetExceptionTypeName(pyEx) == "_ScriptQuit")
                {
                    Log("Python 脚本已通过 easycon.quit() 提前结束");
                    return;
                }

                if (GetExceptionTypeName(pyEx) == "CancelledError" || _token.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Python script was cancelled.", _token);
                }

                throw ToScriptException(pyEx, scriptName);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not PythonScriptException)
            {
                // Bridge validation / capability errors surface directly with clean messages.
                throw new PythonScriptException($"{scriptName}: {PythonPortCatalog.FirstLine(ex.Message)}", ex.ToString(), scriptName, 0, ex);
            }
            finally
            {
                if (pluginHost is not null)
                {
                    try { pluginHost.UnloadAll(); } catch (Exception ex) { Log($"[plugin] unload error: {PythonPortCatalog.FirstLine(ex.Message)}"); }
                    pluginHost.Dispose();
                }

                if (bound)
                {
                    try { easyconPkg.GetAttr("_unbind").Invoke(); } catch { }
                }

                bridge.Invalidate();

                if (swappedMain)
                {
                    try
                    {
                        if (PythonPortCatalog.GetTypeName(oldMain) == "NoneType")
                        {
                            sysModules.InvokeMethod("pop", new PyObject[] { new PyString("__main__"), MakeNone() });
                        }
                        else
                        {
                            sysModules.SetItem(new PyString("__main__"), oldMain);
                        }
                    }
                    catch
                    {
                    }
                }

                try { sys.SetAttr("stdout", oldOut); } catch { }
                try { sys.SetAttr("stderr", oldErr); } catch { }
                try { sys.SetAttr("argv", oldArgv); } catch { }
                try { sys.SetAttr("path", oldPath); } catch { }

                mainMod?.Dispose();
            }
        }
    }

    private void DrainRemainingTimers(PyObject bridgeRef)
    {
        _ = bridgeRef;
        if (_token.IsCancellationRequested) return;
        using PyObject easyconPkg = Py.Import("easycon");
        using PyObject timersMod = easyconPkg.GetAttr("timers");
        timersMod.GetAttr("_drain").Invoke().Dispose();
    }

    private string? ResolvePluginsDirectory(string scriptName)
    {
        if (!string.IsNullOrWhiteSpace(_options.PluginsDirectory)) return _options.PluginsDirectory;
        if (!string.IsNullOrWhiteSpace(_options.ProjectDirectory)) return Path.Combine(_options.ProjectDirectory, "plugins");
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(scriptName)) ?? Directory.GetCurrentDirectory(), "plugins");
    }

    private static string GetExceptionTypeName(PythonException pyEx)
    {
        try
        {
            using PyObject name = pyEx.Type.GetAttr("__name__");
            return name.As<string>();
        }
        catch
        {
            return pyEx.GetType().Name;
        }
    }

    private static int? GetIntAttr(PyObject obj, string name)
    {
        try
        {
            using PyObject val = obj.GetAttr(name);
            if (PythonPortCatalog.GetTypeName(val) != "int") return null;
            return val.As<int>();
        }
        catch
        {
            return null;
        }
    }

    private static string? GetIntOrStrAttr(PyObject obj, string name)
    {
        try
        {
            using PyObject val = obj.GetAttr(name);
            return val.As<string>();
        }
        catch
        {
            return null;
        }
    }

    private static PythonScriptException ToScriptException(PythonException pyEx, string scriptName)
    {
        string typeName = GetExceptionTypeName(pyEx);
        string traceback = pyEx.Format();
        string? msg = pyEx.Value is { } v3 ? GetIntOrStrAttr(v3, "msg") : null;
        int? line = pyEx.Value is { } v4 ? GetIntAttr(v4, "lineno") ?? ExtractLastFrameLine(v4) : null;
        string message;
        if (typeName is "SyntaxError" or "IndentationError")
        {
            message = $"{scriptName}:{line ?? 1}: {typeName}: {msg ?? FirstLineOfTraceback(traceback)}";
        }
        else
        {
            message = $"{scriptName}:{line?.ToString() ?? "?"}: {LastLineOfTraceback(traceback)}";
        }

        return new PythonScriptException(message, traceback, scriptName, line ?? 0, pyEx);
    }

    private static int? ExtractLastFrameLine(PyObject excValue)
    {
        try
        {
            using PyObject tb = excValue.GetAttr("__traceback__");
            PyObject? current = tb;
            int? line = null;
            while (current is not null && PythonPortCatalog.GetTypeName(current) != "NoneType")
            {
                line = GetIntAttr(current, "tb_lineno") ?? line;
                PyObject next = current.GetAttr("tb_next");
                if (!ReferenceEquals(current, tb)) current.Dispose();
                current = next;
            }

            return line;
        }
        catch
        {
            return null;
        }
    }

    private static string LastLineOfTraceback(string tb)
    {
        string[] lines = tb.TrimEnd('\r', '\n').Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string s = lines[i].Trim();
            if (s.Length > 0) return s;
        }

        return tb.Trim();
    }

    private static string FirstLineOfTraceback(string tb) => PythonPortCatalog.FirstLine(tb);

    private static PyObject MakeBool(bool value)
    {
        using PyObject builtins = Py.Import("builtins");
        return builtins.GetAttr(value ? "True" : "False");
    }

    private static PyObject MakeNone()
    {
        using PyObject builtins = Py.Import("builtins");
        return builtins.GetAttr("None");
    }

    private void Log(string message)
    {
        try
        {
            if (_options.Log is not null)
            {
                _options.Log(message);
                return;
            }

            if (_ports.TryGetValue("console", out object? consoleObj) && consoleObj is IConsoleIo console)
            {
                console.Print(message, true);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }
}