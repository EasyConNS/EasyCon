#nullable enable

using Python.Runtime;

namespace EasyCon.Python.Plugins;

/// <summary>
/// 插件生命周期宿主：约定 <c>register()</c> / <c>unregister()</c>，事务式加载（失败回滚），
/// 卸载按后入先出顺序执行。所有方法必须由持有 GIL 的脚本线程调用。
/// </summary>
public sealed class PythonPluginHost : IDisposable
{
    private sealed record LoadedPlugin(
        PythonPluginManifest Manifest,
        string ModuleName,
        PyObject Module,
        bool InsertedSysPath);

    private readonly List<LoadedPlugin> _loaded = new();
    private readonly Action<string>? _log;
    private readonly string? _baseDirectory;
    private int _counter;
    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);

    public PythonPluginHost(Action<string>? log = null, string? baseDirectory = null)
    {
        _log = log;
        _baseDirectory = baseDirectory;
    }

    private string ResolveInputPath(string directoryOrManifestPath)
    {
        string trimmed = Environment.ExpandEnvironmentVariables(directoryOrManifestPath.Trim());
        if (Path.IsPathRooted(trimmed))
            return Path.GetFullPath(trimmed);

        if (!string.IsNullOrWhiteSpace(_baseDirectory))
        {
            string relativeToBase = Path.GetFullPath(Path.Combine(_baseDirectory, trimmed));
            if (File.Exists(relativeToBase) || File.Exists(Path.Combine(relativeToBase, PythonPluginManifest.ManifestFileName)))
                return relativeToBase;
        }

        return Path.GetFullPath(trimmed);
    }

    public IReadOnlyList<string> LoadedIds => _loaded.Select(p => p.Manifest.Id).ToList();

    /// <summary>发现目录下所有 <c>*/ezcon_plugin.toml</c>（按目录名字典序）。</summary>
    public static IReadOnlyList<string> Discover(string? pluginsRoot)
    {
        if (string.IsNullOrWhiteSpace(pluginsRoot) || !Directory.Exists(pluginsRoot))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateDirectories(pluginsRoot)
            .Select(dir => Path.Combine(dir, PythonPluginManifest.ManifestFileName))
            .Where(File.Exists)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
    }

    public PythonPluginManifest Load(string directoryOrManifestPath, bool reload = false)
    {
        PythonPluginManifest manifest = PythonPluginManifest.Load(ResolveInputPath(directoryOrManifestPath));
        LoadedPlugin? existing = _loaded.FirstOrDefault(p => string.Equals(p.Manifest.Id, manifest.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (!string.Equals(existing.Manifest.ManifestPath, manifest.ManifestPath, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"插件 id '{manifest.Id}' 冲突：来自不同目录 {existing.Manifest.DirectoryPath} 与 {manifest.DirectoryPath}");
            }

            if (!reload)
            {
                return existing.Manifest;
            }

            // 先 unregister 再重新加载，避免 importlib.reload 残留已注册状态
            Unload(manifest.Id);
        }

        if (!_loading.Add(manifest.Id))
        {
            throw new InvalidOperationException($"插件依赖存在循环：{string.Join(" -> ", _loading)} -> {manifest.Id}");
        }

        try
        {
            EnsureDependenciesLoaded(manifest);
            return LoadCore(manifest);
        }
        finally
        {
            _loading.Remove(manifest.Id);
        }
    }

    private void EnsureDependenciesLoaded(PythonPluginManifest manifest)
    {
        foreach (string dep in manifest.Dependencies)
        {
            if (string.IsNullOrWhiteSpace(dep) || _loaded.Any(p => string.Equals(p.Manifest.Id, dep, StringComparison.Ordinal)))
            {
                continue;
            }

            string sibling = Path.GetFullPath(Path.Combine(manifest.DirectoryPath, "..", dep));
            string manifestPath = Path.Combine(sibling, PythonPluginManifest.ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                throw new InvalidOperationException($"插件 '{manifest.Id}' 依赖的插件 '{dep}' 未加载，且在 {sibling} 找不到其清单");
            }

            PythonPluginManifest depManifest = PythonPluginManifest.Load(manifestPath);
            if (!string.Equals(depManifest.Id, dep, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"插件 '{manifest.Id}' 声明依赖 '{dep}'，但 {manifestPath} 的 id 为 '{depManifest.Id}'");
            }

            Load(sibling);
        }
    }

    private PythonPluginManifest LoadCore(PythonPluginManifest manifest)
    {
        string moduleName = $"_ezcon_plugin_{Sanitize(manifest.Id)}_{++_counter}";
        string entryPath = manifest.EntryPath;
        using PyObject sys = Py.Import("sys");
        using PyObject sysModules = sys.GetAttr("modules");
        using PyObject sysPath = sys.GetAttr("path");
        using PyObject pyModName = new PyString(moduleName);

        bool insertedPath = !ContainsString(sysPath, manifest.DirectoryPath);
        PyObject? module = null;
        try
        {
            Py.Import("importlib").InvokeMethod("invalidate_caches", System.Array.Empty<PyObject>()).Dispose();
            if (insertedPath)
            {
                sysPath.InvokeMethod("insert", new PyObject[] { new PyInt(0), new PyString(manifest.DirectoryPath) });
            }

            using PyObject importlibUtil = Py.Import("importlib.util");
            using PyObject spec = importlibUtil.InvokeMethod("spec_from_file_location", new PyObject[] { pyModName, new PyString(entryPath) });
            if (spec.GetAttr("loader").IsNone())
            {
                throw new InvalidOperationException($"插件 '{manifest.Id}' 入口无法被 Python 加载：{entryPath}");
            }

            module = importlibUtil.InvokeMethod("module_from_spec", new PyObject[] { spec });
            sysModules.SetItem(pyModName, module);
            using PyObject loader = spec.GetAttr("loader");
            loader.InvokeMethod("exec_module", new PyObject[] { module });

            if (!module.HasAttr("register"))
            {
                throw new InvalidOperationException($"插件 '{manifest.Id}' 缺少可调用的 register() 入口函数");
            }

            using PyObject registerFn = module.GetAttr("register");
            registerFn.Invoke();

            var loaded = new LoadedPlugin(manifest, moduleName, module, insertedPath);
            _loaded.Add(loaded);
            module = null; // ownership moved to _loaded
            _log?.Invoke($"[plugin] loaded {manifest.Id} ({manifest.Version})");
            return manifest;
        }
        catch (PythonException pyEx)
        {
            TryPartialUnregister(module);
            SafeDispose(module);
            RemoveLoadedOrPartial(manifest.Id, moduleName, sysModules, sysPath, manifest.DirectoryPath, insertedPath, tryUnregister: false);
            throw new InvalidOperationException($"插件 '{manifest.Id}' 加载/register 失败：\n{pyEx.Format()}", pyEx);
        }
        catch
        {
            SafeDispose(module);
            RemoveLoadedOrPartial(manifest.Id, moduleName, sysModules, sysPath, manifest.DirectoryPath, insertedPath, tryUnregister: false);
            throw;
        }
    }

    public void Unload(string pluginId)
    {
        int index = _loaded.FindLastIndex(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal));
        if (index < 0)
        {
            return;
        }

        UnloadAt(index);
    }

    public void UnloadAll()
    {
        for (int i = _loaded.Count - 1; i >= 0; i--)
        {
            UnloadAt(i);
        }
    }

    private void UnloadAt(int index)
    {
        LoadedPlugin item = _loaded[index];
        _loaded.RemoveAt(index);

        using PyObject sys = Py.Import("sys");
        using PyObject sysModules = sys.GetAttr("modules");
        using PyObject sysPath = sys.GetAttr("path");

        try
        {
            if (item.Module.HasAttr("unregister"))
            {
                try
                {
                    using PyObject unregisterFn = item.Module.GetAttr("unregister");
                    unregisterFn.Invoke();
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[plugin] unregister failed for {item.Manifest.Id}: {PythonPortCatalog.FirstLine(ex.Message)}");
                }
            }

            RemoveModule(sysModules, item.ModuleName);
            if (item.InsertedSysPath)
            {
                RemoveFromSysPath(sysPath, item.Manifest.DirectoryPath);
            }

            _log?.Invoke($"[plugin] unloaded {item.Manifest.Id}");
        }
        finally
        {
            item.Module.Dispose();
        }
    }

    private void RemoveLoadedOrPartial(
        string pluginId,
        string moduleName,
        PyObject sysModules,
        PyObject sysPath,
        string pluginDir,
        bool insertedPath,
        bool tryUnregister)
    {
        int idx = _loaded.FindLastIndex(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal));
        if (idx >= 0)
        {
            // Roll back a module that partially registered before failing.
            UnloadAt(idx);
            return;
        }

        try
        {
            RemoveModule(sysModules, moduleName);
        }
        catch
        {
        }

        if (insertedPath)
        {
            RemoveFromSysPath(sysPath, pluginDir);
        }
    }

    private static void RemoveModule(PyObject sysModules, string moduleName)
    {
        try
        {
            sysModules.InvokeMethod("pop", new PyObject[] { new PyString(moduleName), MakeNone() });
        }
        catch
        {
        }
    }

    private static PyObject MakeNone()
    {
        using PyObject builtins = Py.Import("builtins");
        return builtins.GetAttr("None");
    }

    private static bool ContainsString(PyObject sysPath, string value)
    {
        using PyObject result = Py.Import("operator").GetAttr("contains").Invoke(new PyObject[] { sysPath, new PyString(value) });
        return result.As<bool>();
    }

    private static void RemoveFromSysPath(PyObject sysPath, string path)
    {
        try
        {
            if (ContainsString(sysPath, path))
            {
                sysPath.InvokeMethod("remove", new PyObject[] { new PyString(path) });
            }
        }
        catch
        {
        }
    }

    private static string Sanitize(string id)
        => string.Concat(id.Select(c => char.IsLetterOrDigit(c) ? c : '_'));

    private static void TryPartialUnregister(PyObject? module)
    {
        if (module is null) return;
        try
        {
            if (module.HasAttr("unregister"))
            {
                using PyObject fn = module.GetAttr("unregister");
                fn.Invoke();
            }
        }
        catch
        {
        }
    }

    private static void SafeDispose(PyObject? obj) => obj?.Dispose();

    public void Dispose() => UnloadAll();
}