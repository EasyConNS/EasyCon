using EasyCon.Script.Bytecode;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace EasyCon.Script.Modules;

/// <summary>
/// 模块缓存键与 obj/ 磁盘缓存（docs/ModuleSystem.md §7）。
///
/// cacheKey = SHA256(源码内容 ⊕ 源文件路径上下文 ⊕ Σ直接依赖接口哈希 ⊕ 编译器版本 ⊕ 影响产物的编译选项)（§7.2）。
/// 进键的选项集中在 CompileOptions.ProductFingerprint()（当前：Optimize/ExtVars
/// + syscall ABI 修订 + 产物代数 M）；
/// KeepSsa 不影响序列化产物、UseDiskCache/ObjDir/GcMaxAge 与产物内容无关，均不进键。
/// 文件名 = &lt;模块名&gt;-&lt;cacheKey 前 8 位&gt;.ecm；实现体改动 → 源码变 → 新键新文件，
/// 接口未变时下游 cacheKey 不变 → 下游缓存全命中（Merkle 失效模型，§2.3）。
/// 过期文件成为垃圾，由 §7.3 GC 处理（引用闭包外 + mtime 阈值）。
/// </summary>
internal static class ModuleCacheKeys
{
    /// <summary>
    /// 文件模块的规范化路径上下文。EXTERN 相对库路径以声明文件目录为基准，
    /// 所以路径参与缓存键；内嵌模块与内存伪文件名保持空上下文以继续共享缓存。
    /// </summary>
    public static string SourceContext(string sourceFileName)
    {
        if (string.IsNullOrWhiteSpace(sourceFileName) || sourceFileName.StartsWith('<'))
            return "";
        return Path.GetFullPath(sourceFileName);
    }

    /// <summary>规范化排序后的外部变量集（ExtVars 集合序不定，进键前排序保证键稳定）。</summary>
    public static string ExtVarsKey(ImmutableHashSet<string>? extVars)
    {
        if (extVars == null || extVars.IsEmpty)
            return "";
        return string.Join("\u0001", extVars.OrderBy(v => v, StringComparer.Ordinal));
    }

    public static string Compute(string source, IReadOnlyList<string> depInterfaceHashes, string compilerVersion,
        string productFingerprint = "", string sourceContext = "")
    {
        var sb = new StringBuilder();
        AppendItem(sb, source);
        AppendItem(sb, sourceContext);
        foreach (var h in depInterfaceHashes)
            AppendItem(sb, h);
        AppendItem(sb, compilerVersion);
        AppendItem(sb, productFingerprint);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        var hex = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
            hex.Append(b.ToString("x2"));
        return hex.ToString();
    }

    public static string FileName(string moduleName, string cacheKey)
        // 层级模块名（"net/http"）的 '/' 落盘转义（N2）；不同模块转义后撞名的概率
        // 与目录分隔符语义冲突在实际项目中可忽略（键含完整 cacheKey 哈希）
        => $"{Sanitize(moduleName)}-{cacheKey[..8]}.ecm";

    internal static string Sanitize(string moduleName) => moduleName.Replace('/', '_');

    /// <summary>错误缓存 sidecar 文件名（§7.3 错误重放）：同 cacheKey 的编译失败记录。</summary>
    public static string ErrorFileName(string moduleName, string cacheKey)
        => $"{Sanitize(moduleName)}-{cacheKey[..8]}.err";

    /// <summary>根级库的预声明接口缓存键；源码变更或编译语义变更都会失效。</summary>
    public static string InterfaceKey(string moduleName, string source, string productFingerprint,
        string sourceContext = "")
        => Compute(source, [], ModuleInterface.CurrentCompilerVersion,
            $"interface|{moduleName}|{productFingerprint}", sourceContext);

    public static string InterfaceFileName(string moduleName, string cacheKey)
        => $"{Sanitize(moduleName)}-{cacheKey[..8]}.eci";

    /// <summary>长度前缀规范项（防拼接歧义）。</summary>
    static void AppendItem(StringBuilder sb, string s)
        => sb.Append(s.Length).Append(':').Append(s);
}

/// <summary>
/// 缓存完整操作数的模块计划。存入与取出均复制，避免运行或链接修改影响另一次编译。
/// </summary>
internal static class ProcessModuleCache
{
    sealed record Entry(ModuleArtifact Plan, byte[] Interface);
    static readonly ConcurrentDictionary<(string Name, string Key), Entry> Entries = new();

    public static ModuleArtifact? TryLoad(string moduleName, string cacheKey)
    {
        if (!Entries.TryGetValue((moduleName, cacheKey), out Entry? entry))
            return null;
        ModuleArtifact artifact = CopyPlan(entry.Plan);
        using BinaryReader reader = new(new MemoryStream(entry.Interface, writable: false), Encoding.UTF8);
        artifact.Interface = ModuleInterfaceFormat.Read(reader);
        return artifact;
    }

    public static bool TryStore(ModuleArtifact artifact, string cacheKey)
    {
        using MemoryStream stream = new();
        try
        {
            using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
            ModuleInterfaceFormat.Write(writer, artifact.Interface!);
        }
        catch (BytecodeException)
        {
            // 可编译的模块可能超出接口缓存的编码范围。
            return false;
        }
        Entries[(artifact.Name, cacheKey)] = new(CopyPlan(artifact), stream.ToArray());
        return true;
    }

    static ModuleArtifact CopyPlan(ModuleArtifact artifact)
    {
        ModulePool pool = new();
        foreach (EcsConst value in artifact.Pool.Consts)
            pool.Add(new EcsConst { Tag = value.Tag, Int64 = value.Int64, Float64 = value.Float64, Str = value.Str });

        return new ModuleArtifact
        {
            Name = artifact.Name,
            Functions = artifact.Functions.Select(f => new EcsFunction
            {
                Name = f.Name,
                Module = f.Module,
                NParams = f.NParams,
                NSlots = f.NSlots,
                HasReturn = f.HasReturn,
                Instructions = [.. f.Instructions],
                ImageIndex = f.ImageIndex,
                LineTable = [.. f.LineTable],
            }).ToList(),
            Pool = pool,
            Imports = artifact.Imports.Select(i => new EcsImport
            { Name = i.Name, NParams = i.NParams, HasReturn = i.HasReturn }).ToList(),
            Exports = artifact.Exports.Select(e => new EcsExport
            { Name = e.Name, LocalFid = e.LocalFid, NParams = e.NParams, HasReturn = e.HasReturn }).ToList(),
            Globals = artifact.Globals.Select(g => new EcsGlobal
            { Name = g.Name, Module = g.Module, Type = g.Type, ImageSlot = g.ImageSlot }).ToList(),
            Natives = artifact.Natives.Select(n => new EcsNative { Name = n.Name }).ToList(),
            Structs = artifact.Structs.Select(s => new EcsStructLayout
            {
                Name = s.Name,
                SlotCount = s.SlotCount,
                Fields = [.. s.Fields.Select(f => new EcsFieldLayout
                {
                    Name = f.Name,
                    Kind = f.Kind,
                    Type = f.Type,
                    ElementType = f.ElementType,
                    Count = f.Count,
                    NestedSid = f.NestedSid,
                    SlotOffset = f.SlotOffset,
                })],
            }).ToList(),
            ILNames = [.. artifact.ILNames],
            HasEval = artifact.HasEval,
            HasInit = artifact.HasInit,
            InitFid = artifact.InitFid,
            KeyAction = artifact.KeyAction,
            NeedIL = artifact.NeedIL,
        };
    }

    /// <summary>测试隔离用：清空全部条目。</summary>
    public static void Clear() => Entries.Clear();
}

/// <summary>
/// obj/ 目录的模块产物存取（§7.2/§7.3）：读时完整性校验；写走 temp+rename 原子替换；
/// 编译失败的诊断持久化为 .err sidecar（错误缓存），修复后随新 cacheKey 自然失效。
/// </summary>
internal sealed class ModuleCache
{
    readonly string _objDir;

    ModuleCache(string objDir) => _objDir = objDir;

    public static ModuleCache? TryCreate(string objDir)
    {
        try
        {
            Directory.CreateDirectory(objDir);
            return new ModuleCache(objDir);
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            return null;
        }
    }

    static bool IsUnavailable(Exception ex) => ex is IOException or UnauthorizedAccessException;

    /// <summary>按 cacheKey 加载模块产物并校验接口哈希。</summary>
    public ModuleArtifact? TryLoad(string moduleName, string cacheKey)
    {
        var path = Path.Combine(_objDir, ModuleCacheKeys.FileName(moduleName, cacheKey));
        if (!File.Exists(path))
            return null;
        try
        {
            var artifact = EcsContainer.ReadModule(File.ReadAllBytes(path));
            return artifact.IntegrityCheck() ? artifact : null;
        }
        catch (Exception ex) when (ex is BytecodeException || IsUnavailable(ex))
        {
            return null;
        }
    }

    /// <summary>加载可用作根级库预声明的接口缓存；无效/损坏条目按未命中处理。</summary>
    public ModuleInterface? TryLoadInterface(string moduleName, string source, string productFingerprint,
        string sourceContext = "")
    {
        var cacheKey = ModuleCacheKeys.InterfaceKey(moduleName, source, productFingerprint, sourceContext);
        var path = Path.Combine(_objDir, ModuleCacheKeys.InterfaceFileName(moduleName, cacheKey));
        if (!File.Exists(path))
            return null;

        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            var iface = ModuleInterfaceFormat.Read(reader);
            if (stream.Position != stream.Length
                || iface.Name != moduleName
                || iface.CompilerVersion != ModuleInterface.CurrentCompilerVersion
                || iface.InterfaceHash != InterfaceHasher.Compute(iface))
                return null;
            return iface;
        }
        catch (Exception ex) when (ex is BytecodeException or ArgumentException || IsUnavailable(ex))
        {
            return null;
        }
    }

    /// <summary>原子写入根级库预声明接口。</summary>
    public void StoreInterface(ModuleInterface iface, string source, string productFingerprint,
        string sourceContext = "")
    {
        var cacheKey = ModuleCacheKeys.InterfaceKey(iface.Name, source, productFingerprint, sourceContext);
        var finalPath = Path.Combine(_objDir, ModuleCacheKeys.InterfaceFileName(iface.Name, cacheKey));
        TryStoreAtomically(finalPath, tempPath =>
        {
            using var stream = File.Create(tempPath);
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false);
            ModuleInterfaceFormat.Write(writer, iface);
        });
    }

    /// <summary>错误缓存重放（§7.3）：同 cacheKey 的历史编译失败诊断，命中即快速失败。</summary>
    public List<string>? TryLoadErrors(string moduleName, string cacheKey)
    {
        var path = Path.Combine(_objDir, ModuleCacheKeys.ErrorFileName(moduleName, cacheKey));
        if (!File.Exists(path))
            return null;
        try
        {
            var lines = File.ReadAllLines(path).Where(l => l.Length > 0).ToList();
            return lines.Count == 0 ? null : lines;
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            return null;
        }
    }

    /// <summary>写入错误缓存（编译失败不写 .ecm，只记诊断）。</summary>
    public void StoreErrors(string moduleName, string cacheKey, IReadOnlyList<string> diagnostics)
    {
        var path = Path.Combine(_objDir, ModuleCacheKeys.ErrorFileName(moduleName, cacheKey));
        TryStoreAtomically(path, tempPath => File.WriteAllLines(tempPath, diagnostics));
    }

    /// <summary>原子写入产物；同键的历史错误 sidecar 一并清除。</summary>
    public void Store(ModuleArtifact artifact, string cacheKey)
    {
        var finalPath = Path.Combine(_objDir, ModuleCacheKeys.FileName(artifact.Name, cacheKey));
        if (TryStoreAtomically(finalPath, tempPath => File.WriteAllBytes(tempPath, EcsContainer.WriteModule(artifact))))
        {
            var errPath = Path.Combine(_objDir, ModuleCacheKeys.ErrorFileName(artifact.Name, cacheKey));
            if (File.Exists(errPath))
                TryDelete(errPath);
        }
    }

    bool TryStoreAtomically(string finalPath, Action<string> write)
    {
        var tempPath = Path.Combine(_objDir, $".{Guid.NewGuid():N}.tmp");
        try
        {
            write(tempPath);
            MoveWithRetry(tempPath, finalPath);
            return true;
        }
        catch (Exception ex) when (ex is BytecodeException || IsUnavailable(ex))
        {
            // 格式限制或缓存不可写时，保留本次编译的内存产物。
            TryDelete(tempPath);
            return false;
        }
    }

    static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            return false;
        }
    }

    static void MoveWithRetry(string tempPath, string finalPath)
    {
        // 多进程/多任务共享同一 obj/ 目录时，另一端可能正打开同一 .ecm 读取；
        // Windows 上覆盖被占用目标会抛 IOException，短暂重试即可让渡读方
        const int MaxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, finalPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < MaxAttempts)
            {
                System.Threading.Thread.Sleep(20 * attempt);
            }
        }
    }

    /// <summary>
    /// 缓存 GC（§7.3）：删除引用闭包之外且 mtime 早于 &lt;maxAge&gt; 的产物/错误文件。
    /// 返回删除的文件数。当前运行仍在引用的文件（keep）永不删除。
    /// </summary>
    public int GarbageCollect(IReadOnlySet<string> keepFileNames, TimeSpan maxAge)
    {
        int removed = 0;
        var cutoff = DateTime.UtcNow - maxAge;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_objDir))
            {
                var ext = Path.GetExtension(file);
                if (ext is not (".ecm" or ".err" or ".eci"))
                    continue;
                if (keepFileNames.Contains(Path.GetFileName(file)))
                    continue;
                if (File.GetLastWriteTimeUtc(file) > cutoff)
                    continue;
                if (TryDelete(file))
                    removed++;
            }
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            // 缓存目录可能在并行编译期间被移走或失去访问权限。
        }
        return removed;
    }
}