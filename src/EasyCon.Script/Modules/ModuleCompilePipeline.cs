using EasyCon.Script.Binding;
using EasyCon.Script.Bytecode;
using EasyCon.Script.Resolution;
using EasyCon.Script.Ssa;
using EasyCon.Script.Symbols;
using EasyCon.Script.Syntax;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;

namespace EasyCon.Script.Modules;

/// <summary>
/// 逐模块编译管线（恒现编，无编译缓存）：接口先行预提取 → 按确定性序逐模块
/// EnsureParsed → CompileModuleNode（接口合成 → 急切绑定 → SSA → 优化 → 编码）。
/// 失败（parse/绑定/编码错误）时诊断写入 result 并返回 false；成功返回 true。
/// 依赖模块失败 → 级联诊断拦截，无关模块照常编译（一次收集全部诊断）。
/// </summary>
internal sealed class ModuleCompilePipeline
{
    readonly Dictionary<string, ModuleNode> _nodes;
    readonly CompileOptions _options;
    readonly ModuleProjectResult _result;
    readonly HashSet<FunctionSymbol> _nativeSymbols = new();

    public ModuleCompilePipeline(Dictionary<string, ModuleNode> nodes, CompileOptions options, ModuleProjectResult result)
    {
        _nodes = nodes;
        _options = options;
        _result = result;
    }

    /// <summary>全项目 extern 符号并集（FFI 原生按名分发的类型来源）。</summary>
    public HashSet<FunctionSymbol> NativeSymbols => _nativeSymbols;

    /// <summary>编译全部模块：先做接口先行预提取（同目录互见产生接口级依赖环，
    /// 编译序不再保证依赖接口就绪——docs/ModuleImportRules.md §2），再按确定性序逐模块编译。</summary>
    public bool CompileAll(List<ModuleNode> compileOrder)
    {
        var failedModules = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        // ---- 接口先行预提取：每个用户模块的接口在编译前就绪 ----
        foreach (var node in compileOrder)
        {
            if (node.Tree == null)
            {
                var swParse = Stopwatch.StartNew();
                var tree = SyntaxTree.Parse(node.Text, node.ImportBase);
                lock (_stateLock)
                    _result.Timing.LexingAndParsing += swParse.Elapsed;
                if (tree.Diagnostics.Where(d => d.IsError).ToList() is { Count: > 0 } treeErrors)
                {
                    var sink = new DiagnosticBag();
                    sink.AddRange(treeErrors);
                    MergeDiagnostics(sink);
                    failedModules.TryAdd(node.Name, 0);
                    continue;
                }
                node.Tree = tree;
            }
            try
            {
                node.Interface = ModuleInterfaceBuilder.FromSyntaxTree(node.Tree!, node.Name);
            }
            catch (InvalidOperationException)
            {
                // 接口收集失败 = 源码含语义错误（重复声明等）：留空接口，
                // 真实诊断由绑定阶段报告；兄弟模块经 ImportedList 的 null 过滤跳过
            }
        }

        foreach (var node in compileOrder)
            CompileOne(node, failedModules);

        return failedModules.IsEmpty;
    }

    /// <summary>编译单个模块（parse → 编码）。返回 false = 本模块失败（诊断进 result，
    /// 失败标记进 <paramref name="failedModules"/> 供依赖者级联拦截）。</summary>
    bool CompileOne(ModuleNode node, ConcurrentDictionary<string, byte> failedModules)
    {
        if (failedModules.ContainsKey(node.Name))
            return false;

        var failedDeps = node.Dependencies.Where(failedModules.ContainsKey).ToList();
        if (failedDeps.Count > 0)
        {
            var cascade = new DiagnosticBag();
            cascade.Add(Diagnostic.Error(
                ModuleLocations.Default(node.Tree), $"[{node.Name}] 依赖模块编译失败，已跳过: {string.Join(", ", failedDeps)}",
                DiagnosticCodes.DependencyFailed));
            MergeDiagnostics(cascade);
            failedModules.TryAdd(node.Name, 0);
            return false;
        }

        var sink = new DiagnosticBag();
        if (node.Tree == null && !EnsureParsed(node, sink))
        {
            MergeDiagnostics(sink);
            failedModules.TryAdd(node.Name, 0);
            return false;
        }

        var imports = ImportedList(node);
        var artifact = CompileModuleNode(node, imports, sink, isMain: node.Name == ProjectCompiler.MainModule);
        if (artifact == null)
        {
            MergeDiagnostics(sink);
            failedModules.TryAdd(node.Name, 0);
            return false;
        }
        node.Artifact = artifact;
        node.Interface = artifact.Interface!;
        MergeDiagnostics(sink);
        return true;
    }

    /// <summary>并行聚合锁：诊断 / 计时 / extern 并集。</summary>
    readonly object _stateLock = new();

    void MergeDiagnostics(DiagnosticBag sink)
    {
        lock (_stateLock)
            _result.Diagnostics.AddRange(sink);
    }

    /// <summary>依赖接口列表（别名随 IMPORT 语句；已 parse 走 AST，未 parse 补 parse 提取语句）。</summary>
    List<ImportedInterface> ImportedList(ModuleNode node)
    {
        var tree = node.Tree ?? SyntaxTree.Parse(node.Text, node.ImportBase);
        // 同一模块可被重复 IMPORT（R3 重复导入忽略后语句仍在 AST）：按路径首条语句取别名
        var importStmts = new Dictionary<string, ImportStmt>(StringComparer.OrdinalIgnoreCase);
        foreach (var stmt in tree.Root.Members.OfType<ImportStmt>())
        {
            var key = Path.GetFullPath(stmt.FullFileName);
            if (!importStmts.ContainsKey(key))
                importStmts[key] = stmt;
        }
        var list = new List<ImportedInterface>();
        foreach (var depName in node.Dependencies)
        {
            var dep = _nodes[depName];
            if (dep.Interface == null)
                continue;   // 接口提取失败（源码语义错误）：绑定阶段该依赖自身会失败并级联
            importStmts.TryGetValue(dep.Path, out var stmt);
            list.Add(new ImportedInterface(dep.Interface, stmt?.Alias?.Value));
        }
        return list;
    }

    /// <summary>全量 parse；语法错误写入 sink 并返回 false（模块失败）。</summary>
    bool EnsureParsed(ModuleNode node, DiagnosticBag sink)
    {
        var swParse = Stopwatch.StartNew();
        var tree = SyntaxTree.Parse(node.Text, node.ImportBase);
        lock (_stateLock)
            _result.Timing.LexingAndParsing += swParse.Elapsed;
        node.Tree = tree;
        if (tree.Diagnostics.Where(d => d.IsError).ToList() is { Count: > 0 } treeErrors)
        {
            sink.AddRange(treeErrors);
            return false;
        }
        return true;
    }

    /// <summary>编译单个模块：接口合成 → 急切绑定 → SSA → 优化 → 编码。失败时诊断写入 sink。</summary>
    ModuleArtifact? CompileModuleNode(ModuleNode node, List<ImportedInterface> importedIfaces,
        DiagnosticBag sink, bool isMain)
    {
        var timing = _result.Timing;
        var moduleTree = node.Tree ?? SyntaxTree.Parse(node.Text, node.ImportBase);
        node.Tree = moduleTree;
        try
        {
            var sw = Stopwatch.StartNew();
            var (resolution, externalFunctions) = InterfaceScopeSynthesizer.Synthesize(
                moduleTree, importedIfaces.ToImmutableArray(),
                includeCaptureHoles: !isMain);
            var bound = Binder.BindProgram(resolution, _options.ExtVars, eagerBindMainFunctions: true,
                labelFormatCheck: _options.LabelFormatCheck);
            lock (_stateLock)
                timing.Binding += sw.Elapsed;

            if (bound.Diagnostics.HasErrors())
            {
                sink.AddRange(bound.Diagnostics);
                return null;
            }
            lock (_stateLock)
                foreach (var ext in bound.ExternFunctions)
                    _nativeSymbols.Add(ext);

            sw.Restart();
            var ssa = SsaProgramBuilder.Build(bound);
            lock (_stateLock)
                timing.SsaBuild += sw.Elapsed;

            sw.Restart();
            if (_options.Optimize)
                SsaOptimizer.Optimize(ssa, moduleRoots: ssa.Functions.Keys);
            lock (_stateLock)
                timing.SsaOptimize += sw.Elapsed;

            SsaUseDefValidator.ValidateProgram(ssa);

            if (isMain)
                _result.Program = ssa;

            bool hasInit = isMain || (node.Interface?.HasInit ?? false);
            var artifact = EcxModuleEncoder.CompileWholeProgramAsModule(ssa, node.Name, externalFunctions,
                hasInit: hasInit, isMain: isMain);
            artifact.Ssa = _options.KeepSsa ? ssa : null;

            var deps = importedIfaces.Select(i => new ModuleDependency
            {
                Name = i.Iface.Name,
                InterfaceHash = i.Iface.InterfaceHash,
            }).ToList();
            artifact.Interface = ModuleInterfaceBuilder.FromSyntaxTree(moduleTree, node.Name, deps);
            return artifact;
        }
        catch (Exception ex)
        {
            sink.Add(DiagnosticBag.FromMessage(node.Tree, node.Name, ex.Message));
            return null;
        }
    }
}