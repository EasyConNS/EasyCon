using EasyCon.Script.Binding;
using EasyCon.Script.Bytecode;
using EasyCon.Script.Modules;
using EasyCon.Script.Ssa;
using EasyCon.Script.Symbols;
using EasyCon.Script.Syntax;
using EasyCon.Script.Text;
using EasyScript;
using System.CodeDom.Compiler;
using System.Collections.Immutable;

namespace EasyCon.Script;

public class ScriptException : Exception
{
    public ScriptException(string message, int address = 0) : base(message)
    {
        Address = address;
    }

    public ScriptException(string message, Exception innerException, int address = 0)
        : base(message, innerException)
    {
        Address = address;
    }

    public int Address { get; private set; }
}

/// <summary>
/// 编译结果（统一链路）：诊断 + main 模块 SSA + 链接后的可执行镜像。
/// 当存在编译错误时 Image 为 null。
/// </summary>
public sealed class CompileResult
{
    public ImmutableArray<Diagnostic> Diagnostics { get; }
    /// <summary>main 模块 SSA（现编路径恒有；DumpIr/IR 结构观测用）。</summary>
    public SsaProgram? Program { get; }
    public bool KeyAction { get; }
    public bool NeedIL { get; }
    public CompilationTiming? Timing { get; }
    /// <summary>链接后的内存执行计划。编译失败时为 null。</summary>
    public EcxImage? Image { get; }
    /// <summary>链接序模块产物（std → vision → 依赖拓扑序 → main）。</summary>
    public List<ModuleArtifact> Artifacts { get; }
    /// <summary>主脚本语法树（format/ToCode 用）。</summary>
    public SyntaxTree? MainTree { get; }
    /// <summary>本次编译读取的各模块源码（含缓存命中的模块），供链接计划诊断定位。</summary>
    public ImmutableDictionary<string, SourceText> ModuleSources { get; }
    /// <summary>全项目 extern 符号并集（FFI 原生分发的签名来源）。</summary>
    public ImmutableArray<FunctionSymbol> NativeSymbols { get; }

    internal CompileResult(ImmutableArray<Diagnostic> diagnostics, SsaProgram? program, bool keyAction, bool needIL, CompilationTiming? timing = null,
        EcxImage? image = null, List<ModuleArtifact>? artifacts = null, SyntaxTree? mainTree = null,
        ImmutableArray<FunctionSymbol> nativeSymbols = default, ImmutableDictionary<string, SourceText>? moduleSources = null)
    {
        Diagnostics = diagnostics;
        Program = program;
        KeyAction = keyAction;
        NeedIL = needIL;
        Timing = timing;
        Image = image;
        Artifacts = artifacts ?? [];
        MainTree = mainTree;
        ModuleSources = moduleSources ?? ImmutableDictionary<string, SourceText>.Empty;
        NativeSymbols = nativeSymbols.IsDefault ? [] : nativeSymbols;
    }

    /// <summary>格式化主脚本源码（format 命令；main 树输出）。</summary>
    public string FormatCode()
    {
        var mainTree = MainTree ?? throw new ArgumentNullException("无代码");
        using var writer = new StringWriter();
        using var printer = new IndentedTextWriter(writer, "    ");
        foreach (var statement in mainTree.Root.Members)
        {
            statement.WriteTo(printer);
        }
        return writer.ToString().Trim();
    }
}

/// <summary>统一编译链路入口选项（Compilation.CompileSource/CompileFile）。</summary>
public sealed class CompileOptions
{
    /// <summary>外部变量名集合（识图标签等）。</summary>
    public ImmutableHashSet<string>? ExtVars { get; set; }
    /// <summary>编译期标签格式校验（标签名 → 错误消息，null = 合格）；不影响编译产物，仅产生诊断。</summary>
    public Func<string, string?>? LabelFormatCheck { get; set; }
    /// <summary>false 时跳过 SSA 优化（DumpIr --raw 用）。</summary>
    public bool Optimize { get; set; } = true;
    /// <summary>保留各模块 SSA 于 Artifacts[i].Ssa。PC 抽象执行器（SsaVm）直接消费 SSA，默认开启。</summary>
    public bool KeepSsa { get; set; } = true;

    /// <summary>影响编译产物的选项指纹（编译恒现编，无缓存；指纹供产物代数标记）。</summary>
    public string ProductFingerprint()
        => $"O={(Optimize ? '1' : '0')}|E={Modules.ModuleCacheKeys.ExtVarsKey(ExtVars)}|B={Bytecode.EcsSyscall.AbiRevision}|M=11";
}

public sealed class Compilation
{
    // ============ 统一编译链路入口（docs/Pipeline.md）============

    /// <summary>
    /// 统一链路编译（内存源码）：Parser → ProjectCompiler（模块图，std/vision 隐式模块）
    /// → 逐模块独立编译 → EcxPipeline.Link → EcxImage。
    /// 单文件场景：无 lib/ 自动加载、无磁盘缓存（与 v1 现编等价）。
    /// </summary>
    public static CompileResult CompileSource(string code, CompileOptions? options = null)
    {
        options ??= new CompileOptions();
        var project = ProjectCompiler.CompileProject(SyntaxTree.Parse(code), options);
        return FromProject(project);
    }

    /// <summary>统一链路编译内存源码并保留源文件路径与同目录 lib/ 上下文。</summary>
    public static CompileResult CompileSource(string code, string fileName, CompileOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        options ??= new CompileOptions();
        string fullPath = Path.GetFullPath(fileName);
        SyntaxTree mainTree = SyntaxTree.Parse(SourceText.From(code, fullPath));
        string scriptDir = Path.GetDirectoryName(fullPath)!;
        var project = ProjectCompiler.CompileProject(mainTree, scriptDir, options);
        return FromProject(project);
    }

    /// <summary>
    /// 统一链路编译（脚本文件）：Parser → ProjectCompiler（模块图 + lib/ 自动加载）
    /// → 逐模块独立编译（恒现编）→ EcxPipeline.Link → EcxImage。
    /// </summary>
    public static CompileResult CompileFile(string path, CompileOptions? options = null)
    {
        options ??= new CompileOptions();
        var project = ProjectCompiler.CompileProject(path, options);
        return FromProject(project);
    }

    /// <summary>仅解析并格式化源码，不做绑定/编译（格式化单元测试与纯语法工具用）。</summary>
    public static string FormatSource(string code)
    {
        using var writer = new StringWriter();
        using var printer = new IndentedTextWriter(writer, "    ");
        foreach (var statement in SyntaxTree.Parse(code).Root.Members)
        {
            statement.WriteTo(printer);
        }
        return writer.ToString().Trim();
    }

    static CompileResult FromProject(ModuleProjectResult project)
    {
        var diagnostics = project.Diagnostics.ToList();
        // MD_AMBIGUOUS_EXPORT 等项目级警告并入诊断流（v1 诊断数组本就含警告）
        var noLocation = new TextLocation(SourceText.From("", ""), new SourceSpan(0, 0));
        diagnostics.AddRange(project.Warnings.Select(w => Diagnostic.Warning(noLocation, w)));
        diagnostics = diagnostics.DistinctStable().ToList();

        var image = project.Image;
        return new CompileResult(
            [.. diagnostics],
            project.Program,
            image?.KeyAction ?? false,
            image?.NeedIL ?? false,
            project.Timing,
            image,
            project.Artifacts,
            project.MainTree,
            project.NativeSymbols,
            project.ModuleSources);
    }
}