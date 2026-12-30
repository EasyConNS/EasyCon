#nullable enable
using EasyCon.Core.Hosting;
using EasyCon.Script;
using EasyCon.Script.Binding;
using EasyCon.Script.Bytecode;
using EasyCon.Script.Bytecode.Vmn;
using EasyCon.Script.Modules;
using EasyCon.Script.Syntax;
using EasyCon.Script.Text;
using System.Collections.Immutable;

namespace EasyCon.Core.Script;

/// <summary>VMN1 镜像导出结果；CLI 使用同一编译/导出路径。</summary>
public sealed class VmnExportResult
{
    internal VmnExportResult(CompileResult compilation, byte[]? bytes, IReadOnlyList<Diagnostic> diagnostics)
    {
        Compilation = compilation;
        Bytes = bytes;
        Diagnostics = diagnostics;
    }

    public CompileResult Compilation { get; }
    public byte[]? Bytes { get; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; }
    public bool Success => Bytes is not null && !Diagnostics.HasErrors();
}

/// <summary>
/// 检查链接计划的离线能力需求，再由主脚本语法树编码为 VMN1 镜像（与 Rust compile_vmn 逐字节一致）。
/// </summary>
public static class VmnExportService
{
    public static VmnExportResult Export(
        string source,
        string? sourcePath,
        IEnumerable<string>? externalLabels = null,
        Func<string, string?>? labelFormatCheck = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        CompileOptions options = ScriptCompileProfiles.Interactive(externalLabels, labelFormatCheck: labelFormatCheck);
        CompileResult compilation = string.IsNullOrWhiteSpace(sourcePath)
            ? Compilation.CompileSource(source, options)
            : Compilation.CompileSource(source, Path.GetFullPath(sourcePath), options);
        return Export(compilation);
    }

    public static VmnExportResult Export(CompileResult compilation)
    {
        List<Diagnostic> diagnostics = compilation.Diagnostics.DistinctStable().ToList();
        if (compilation.Image is not { } image || diagnostics.HasErrors())
            return new VmnExportResult(compilation, null, diagnostics);

        Diagnostic? offline = OfflineDiagnostic(compilation, image);
        if (offline is not null)
        {
            diagnostics.Add(offline);
            return new VmnExportResult(compilation, null, diagnostics);
        }

        try
        {
            byte[] bytes = compilation.MainTree is { } tree
                ? Vmn1AstEmitter.Emit(tree)
                : throw new InvalidOperationException("缺少主脚本语法树");
            return new VmnExportResult(compilation, bytes, diagnostics);
        }
        catch (BytecodeException ex)
        {
            foreach (BytecodeDiagnostic error in ex.Diagnostics)
            {
                EcsFunction? function = error.FunctionContext;
                string message = function is null || error.Instruction < 0
                    ? error.Message
                    : $"模块 '{function.Module}' 的函数 '{function.Name}'：{error.Message}";
                TextLocation location = (error.StructName is { } name ? LocateStruct(compilation, name) : null)
                    ?? LocationFor(compilation, function, error.Instruction);
                diagnostics.Add(Diagnostic.Error(location, message, DiagnosticCodes.VmnImage));
            }
        }
        catch (Exception ex)
        {
            diagnostics.Add(Diagnostic.Error(LocationFor(compilation, null, -1), ex.Message, DiagnosticCodes.VmnImage));
        }
        return new VmnExportResult(compilation, null, diagnostics.DistinctStable().ToList());
    }

    static TextLocation? LocateStruct(CompileResult compilation, string name)
    {
        foreach (ModuleArtifact module in compilation.Artifacts)
        {
            if (module.Interface?.Structs.Any(declaration => declaration.Name == name) != true
                || !compilation.ModuleSources.TryGetValue(module.Name, out SourceText? source))
                continue;

            ImmutableArray<Token> tokens = SyntaxTree.ParseTokens(source.ToString());
            for (int i = 1; i < tokens.Length; i++)
                if (tokens[i - 1].Type == TokenType.STRUCT && tokens[i].Type == TokenType.IDENT && tokens[i].Value == name)
                    return new TextLocation(source, tokens[i].Span);
        }
        return null;
    }

    static TextLocation LocationFor(CompileResult compilation, EcsFunction? function, int instruction)
    {
        if (function is null || !compilation.ModuleSources.TryGetValue(function.Module, out SourceText? source))
            return new TextLocation(compilation.MainTree?.Text ?? SourceText.From(""), new SourceSpan(0, 0));

        int line = function.LineAt(instruction);
        if (line == 0 && function.LineTable.Count >= 2)
            line = function.LineTable[1];
        SourceSpan span = line > 0 && line <= source.Lines.Length
            ? source.Lines[line - 1].Span
            : new SourceSpan(0, 0);
        return new TextLocation(source, span);
    }

    static Diagnostic? OfflineDiagnostic(CompileResult compilation, EcxImage image)
    {
        (TextLocation Location, EcsFunction Function, string Name)[] dependencies = DesktopDependencies(compilation, image)
            .Distinct()
            .OrderBy(d => d.Location.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Location.Span.Start)
            .ToArray();
        if (dependencies.Length == 0)
            return null;

        (TextLocation location, EcsFunction function, _) = dependencies[0];
        string names = string.Join("、", dependencies.Select(d => d.Name).Distinct(StringComparer.Ordinal));
        Diagnostic diagnostic = Diagnostic.Error(location,
            $"脚本依赖 PC 宿主能力（{names}），无法生成 VMN1 离线镜像。首处依赖位于模块 '{function.Module}' 的函数 '{function.Name}'",
            DiagnosticCodes.OfflineCapability);
        return diagnostic.WithNotes([.. dependencies.Where(d => d.Location != location).GroupBy(d => d.Location)
            .Select(group => new DiagnosticNote(group.Key, string.Join("；", group.Select(d =>
                $"模块 '{d.Function.Module}' 的函数 '{d.Function.Name}' 依赖 {d.Name}"))))]);
    }

    static IEnumerable<(TextLocation Location, EcsFunction Function, string Name)> DesktopDependencies(
        CompileResult compilation, EcxImage image)
    {
        ILookup<EcsFunction, (EcsFunction Function, int Instruction)>? callers = null;
        foreach (EcsFunction function in image.Functions)
        {
            for (int i = 0; i < function.Instructions.Count; i++)
            {
                EcsInstruction instruction = function.Instructions[i];
                string? dependency = instruction.Op switch
                {
                    EcsOpcode.Img => "识图、图像采集或 OCR",
                    EcsOpcode.CallN => UnavailableHostCall(image, instruction.Ext),
                    _ => null,
                };
                if (dependency is null)
                    continue;

                IEnumerable<(EcsFunction Function, int Instruction)> origins = [(function, i)];
                if (IsEmbedded(function))
                {
                    // Call.Ext 已由链接器重映射为镜像函数表下标。
                    callers ??= (from caller in image.Functions
                                 from index in Enumerable.Range(0, caller.Instructions.Count)
                                 let call = caller.Instructions[index]
                                 where call.Op == EcsOpcode.Call && call.Ext < image.Functions.Count
                                 select (Target: image.Functions[(int)call.Ext], Function: caller, Instruction: index))
                        .ToLookup(call => call.Target, call => (call.Function, call.Instruction));
                    origins = FindUserCallers(function, callers).DefaultIfEmpty((function, i));
                }
                foreach ((EcsFunction origin, int sourceInstruction) in origins)
                    yield return (LocationFor(compilation, origin, sourceInstruction), origin, dependency);
            }
        }
    }

    static string? UnavailableHostCall(EcxImage image, uint target)
    {
        if ((target & EcsSyscall.CallFlag) != 0)
        {
            uint id = target & ~EcsSyscall.CallFlag;
            if (id == 0 || id >= EcsSyscall.Names.Length || string.IsNullOrEmpty(EcsSyscall.Names[id]))
                return $"未知系统调用 {id}";
            string name = EcsSyscall.Names[id];
            return BuiltinFunctions.IsMcuSyscallAvailable(name) ? null : name;
        }

        if (target >= image.Natives.Count || string.IsNullOrEmpty(image.Natives[(int)target].Name))
            return $"无效原生函数索引 {target}";
        string native = image.Natives[(int)target].Name;
        return BuiltinFunctions.IsMcuNativeAvailable(native) ? null : native;
    }

    static bool IsEmbedded(EcsFunction function) => function.Module is ProjectCompiler.StdModule or ProjectCompiler.VisionModule;

    static IEnumerable<(EcsFunction Function, int Instruction)> FindUserCallers(EcsFunction function,
        ILookup<EcsFunction, (EcsFunction Function, int Instruction)> callers)
    {
        HashSet<EcsFunction> visited = [function];
        Queue<EcsFunction> search = new();
        search.Enqueue(function);
        while (search.TryDequeue(out EcsFunction? target))
        {
            foreach ((EcsFunction Function, int Instruction) caller in callers[target])
            {
                if (!IsEmbedded(caller.Function))
                    yield return caller;
                else if (visited.Add(caller.Function))
                    search.Enqueue(caller.Function);
            }
        }
    }
}