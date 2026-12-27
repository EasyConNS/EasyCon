using EasyCon.Core.Capabilities;
using EasyCon.Script;
using EasyCon.Script.Bytecode;
using EasyCon.Script.Ssa;
using EasyCon.Script.Symbols;
using EasyScript;

namespace EasyCon.Core.Runner;

/// <summary>
/// 抽象级执行入口（PC 侧）：把链接序模块产物（<see cref="CompileResult.Artifacts"/>，需 KeepSsa）
/// 装配为整程序 SSA，交 <see cref="SsaInterpreter"/> 直接解释——不经寄存器 lowering / ECX1。
/// 入口装配对齐链接器：依赖模块 &lt;init&gt; 按编译序前插，再执行 main（ModuleSystem.md §5.4-4）。
/// </summary>
public static class SsaVm
{
    public static Value Run(CompileResult result, CapabilitySet capabilities, CancellationToken token,
        string[]? args = null)
    {
        var allFunctions = new List<SsaFunction>();
        var initSequence = new List<SsaFunction>();
        SsaFunction? main = null;
        var externs = new List<FunctionSymbol>();
        var seenExtern = new HashSet<FunctionSymbol>();

        foreach (ModuleArtifact art in result.Artifacts)   // 编译序：std → vision → 用户模块 → main
        {
            if (art.Ssa is not { } ssa)
                throw new ScriptException($"模块 '{art.Name}' 未保留 SSA（编译需 KeepSsa），无法抽象执行");

            allFunctions.AddRange(ssa.Functions.Values);
            foreach (var ex in ssa.ExternFunctions)
                if (seenExtern.Add(ex))
                    externs.Add(ex);

            if (art.HasEval)
                main = ssa.MainFunction;                       // main 模块的 $eval = 用户顶层
            else if (art.HasInit && ssa.MainFunction != null)
                initSequence.Add(ssa.MainFunction);            // 依赖模块顶层语句 = <init:module>
        }

        using var interpreter = new SsaInterpreter(allFunctions, initSequence, main, externs, capabilities, token, args);
        return interpreter.Evaluate();
    }
}