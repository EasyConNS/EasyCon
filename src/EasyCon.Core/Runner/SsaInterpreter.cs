using EasyCon.Core.Capabilities;
using EasyCon.Script;
using EasyCon.Script.Binding;
using EasyCon.Script.Runtime;
using EasyCon.Script.Ssa;
using EasyCon.Script.Symbols;
using EasyScript;
using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;

namespace EasyCon.Core.Runner;

/// <summary>
/// 扁平执行帧：统一 TaggedValue 数组（localsplus 思路），类型信息在 SSA 操作码中。
/// </summary>
internal struct EvalFrame
{
    public TaggedValue[] Locals;
    public EvalFrame(int slotCount) => Locals = slotCount > 0 ? new TaggedValue[slotCount] : Array.Empty<TaggedValue>();
}

/// <summary>
/// 抽象级脚本虚拟机执行器（PC 侧）：直接消费 SSA IR（<see cref="SsaProgram"/>），
/// 不经寄存器 lowering / ECX1。遍历基本块 + Phi，类型特化操作码在统一 TaggedValue 缓存上求值；
/// 函数调用走 .NET 调用栈（递归缓存隔离），内建/宿主能力经 <see cref="ICallable"/> + <see cref="CapabilitySet"/>。
/// 语义与寄存器解释器 <c>EcxInterpreter</c> 逐项对齐（对拍测试锁定）。
///
/// 跨模块 SSA ID 各自独立编号会冲突，故装配期把所有 SsaValue 重映射到全局唯一索引，
/// 缓存按该索引寻址（不直接用 SsaValue.Id）。
/// </summary>
public sealed class SsaInterpreter : IDisposable
{
    private readonly CapabilitySet _capabilities;
    private readonly RuntimeHeap _heap = new();
    private readonly Stack<EvalFrame> _localFrames = new();
    private readonly Dictionary<FunctionSymbol, SsaFunction> _functions = [];
    private readonly Dictionary<FunctionSymbol, ICallable> _callables = [];
    private readonly IReadOnlyList<SsaFunction> _initSequence;
    private readonly SsaFunction? _mainFunction;

    private SsaFunction? _currentFunc;
    private Value _returnValue;

    private TaggedValue[] _globals = [];
    private readonly Dictionary<VariableSymbol, int> _globalIndex = [];

    // 全局唯一值索引（装配期重映射，规避跨模块 SSA ID 冲突）
    private readonly Dictionary<SsaValue, int> _indexOf = [];
    private TaggedValue[] _cache = [];
    private TaggedValue[] _constCache = [];

    private readonly string[] _args;
    private readonly string _appDir;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private readonly Random _rand = new();
    private bool _pendingBreak;
    private CancellationToken _token;
    private int _yieldCounter;

    /// <param name="allFunctions">全部模块的全部函数（含各模块 $eval 入口）。值索引/全局收集遍历它，
    /// 避免跨模块同签名入口符号在调用字典里折叠导致漏值。</param>
    public SsaInterpreter(
        IReadOnlyList<SsaFunction> allFunctions,
        IReadOnlyList<SsaFunction> initSequence,
        SsaFunction? mainFunction,
        IEnumerable<FunctionSymbol> externFunctions,
        CapabilitySet capabilities,
        CancellationToken token,
        string[]? args = null)
    {
        _capabilities = capabilities;
        _token = token;
        // 与 EcxVm.BuildHost 一致：装配后的 Environment.Args 优先于 ScriptHostOptions.Args
        _args = capabilities.Environment?.Args ?? args ?? [];
        _appDir = capabilities.Environment?.AppDir ?? AppDomain.CurrentDomain.BaseDirectory;
        _initSequence = initSequence;
        _mainFunction = mainFunction;
        _localFrames.Push(new EvalFrame(0));

        // 调用解析字典：首匹配遮蔽（对齐链接器 MD_AMBIGUOUS_EXPORT 语义）
        foreach (var func in allFunctions)
            if (!_functions.ContainsKey(func.Symbol))
                _functions[func.Symbol] = func;

        // 全局变量收集（跨模块，遍历全部函数）
        var globalVarList = new List<VariableSymbol>();
        var seen = new HashSet<VariableSymbol>();
        foreach (var func in allFunctions)
            CollectGlobalVars(func, globalVarList, seen);
        int globalIdx = 0;
        foreach (var gv in globalVarList)
            _globalIndex[gv] = globalIdx++;
        _globals = new TaggedValue[globalIdx];

        // 全局唯一值索引 + 常量预计算（遍历全部函数，规避跨模块 SSA ID 冲突）
        int index = 0;
        foreach (var func in allFunctions)
            foreach (var block in func.Blocks)
                foreach (var val in block.Instructions.Concat(block.Phis))
                    if (!_indexOf.ContainsKey(val))
                        _indexOf[val] = index++;
        _cache = new TaggedValue[index];
        _constCache = new TaggedValue[index];
        foreach (var func in allFunctions)
            foreach (var block in func.Blocks)
                foreach (var val in block.Instructions)
                {
                    if (val.IsConstant)
                        PrecomputeConstant(val);
                    else if (val.Op == SsaOp.ArrayInit && IsAllConstantArgs(val))
                        PrecomputeArrayInit(val);
                }
        ResetCaches();

        RegisterCallables(externFunctions);
    }

    private int I(SsaValue v) => _indexOf[v];

    private void RegisterCallables(IEnumerable<FunctionSymbol> externFunctions)
    {
        foreach (var (symbol, callable) in BuiltinCallable.GetAll())
            _callables[symbol] = callable;
        foreach (var (symbol, callable) in BuiltinCallable.GetCaptureHoleCallables())
            _callables[symbol] = callable;
        RegisterSyscalls();

        foreach (var fn in _functions.Keys)
        {
            if (_callables.ContainsKey(fn)) continue;
            _callables[fn] = new DelegateCallable((args, caps, tk) => CallUserFunction(fn, args, tk));
        }

        if (!externFunctions.Any()) return;
        var loader = new NativeLoader();
        foreach (var (symbol, callable) in loader.RegisterExternFunctions(externFunctions.ToImmutableArray()))
            _callables[symbol] = callable;
    }

    /// <summary>L2 平台 syscall 的 ICallable 适配（语义对齐 EcxInterpreter.ReferenceSyscall）。</summary>
    private void RegisterSyscalls()
    {
        _callables[BuiltinFunctions.Print] = new DelegateCallable((args, caps, tk) =>
        {
            WriteOutput(args.Length > 0 ? args[0].AsString() : "");
            return Value.Void;
        });
        _callables[BuiltinFunctions.Alert] = new DelegateCallable((args, caps, tk) =>
        {
            var s = args.Length > 0 ? args[0].AsString() : "";
            caps.Console?.Alert(s.EndsWith('\\') ? s[..^1] : s);
            return Value.Void;
        });
        _callables[BuiltinFunctions.Rand] = new DelegateCallable((args, caps, tk) =>
        {
            int max = args.Length > 0 ? args[0].AsInt() : 100;
            return Value.FromInt(max == 0 ? 0 : _rand.Next(max));
        });
        _callables[BuiltinFunctions.Time] = new DelegateCallable((args, caps, tk) => Value.FromInt(TimeMs()));
        _callables[BuiltinFunctions.Arg] = new DelegateCallable((args, caps, tk) =>
        {
            int i = args.Length > 0 ? args[0].AsInt() : 0;
            return Value.FromString(i >= 0 && i < _args.Length ? _args[i] : "");
        });
        _callables[BuiltinFunctions.Env] = new DelegateCallable((args, caps, tk) =>
            Value.FromString(Environment.GetEnvironmentVariable(args.Length > 0 ? args[0].AsString() : "") ?? ""));
        _callables[BuiltinFunctions.Beep] = new DelegateCallable((args, caps, tk) =>
        {
            int f = args.Length > 0 ? args[0].AsInt() : 0;
            int d = args.Length > 1 ? args[1].AsInt() : 0;
            if (f is < 37 or > 32767)
                throw new Exception("BEEP参数freq范围不正确(37~32767)");
            caps.Console?.Beep(f, d);
            return Value.Void;
        });
        _callables[BuiltinFunctions.Amiibo] = new DelegateCallable((args, caps, tk) =>
        {
            int slot = args.Length > 0 ? args[0].AsInt() : 0;
            if (slot is >= 0 and <= 19)
                caps.Input?.ChangeAmiibo((uint)slot);
            return Value.Void;
        });
        _callables[BuiltinFunctions.Reboot] = new DelegateCallable((args, caps, tk) => Value.Void);
    }

    private void WriteOutput(string s)
    {
        var output = s.EndsWith('\\') ? s[..^1] : s;
        _capabilities.Console?.Print(output, !_pendingBreak);
        _pendingBreak = s.EndsWith('\\');
    }

    private int TimeMs() => (int)((Stopwatch.GetTimestamp() - _startTimestamp) * 1000 / Stopwatch.Frequency);

    private void WaitMs(int milliseconds)
    {
        if (milliseconds <= 0)
        {
            _token.ThrowIfCancellationRequested();
            return;
        }
        long elapsedMs = (Stopwatch.GetTimestamp() - _startTimestamp) * 1000 / Stopwatch.Frequency;
        long deadline = _startTimestamp + (elapsedMs + milliseconds) * Stopwatch.Frequency / 1000;
        CustomDelay.WaitUntil(deadline, _token);
    }

    // ============ 入口：依赖模块 init 序列 → main ============

    public Value Evaluate()
    {
        foreach (var init in _initSequence)
        {
            PushFrame(init.Symbol);
            try { EvaluateFunction(init); }
            finally { PopFrame(); }
        }
        if (_mainFunction == null) return Value.Void;
        PushFrame(_mainFunction.Symbol);
        try
        {
            EvaluateFunction(_mainFunction);
            return GetReturnValue();
        }
        finally { PopFrame(); }
    }

    // ============ 主执行循环 ============

    private void EvaluateFunction(SsaFunction func)
    {
        var prevFunc = _currentFunc;
        _currentFunc = func;
        try
        {
            var frame = _localFrames.Peek();
            SsaBlock current = func.Entry;
            SsaBlock? lastBlock = null;

            while (!_token.IsCancellationRequested)
            {
                foreach (var phi in current.Phis)
                {
                    int armIdx = FindPredecessorIndex(current, lastBlock);
                    int srcIdx = I(phi.ExtraArgs![armIdx]);
                    _cache[I(phi)] = _cache[srcIdx];
                }

                int instCount = current.Instructions.Count;
                for (int i = 0; i < instCount; i++)
                    ExecuteInstruction(current.Instructions[i], frame);

                lastBlock = current;
                if (current.IsReturn)
                    return;

                if (current.BranchCondition is { Op: SsaOp.ForStep } forStep)
                {
                    // FOR 快速路径：tmp = src + 1；tmp > limit → 出口（FalseSuccessor），否则落入循环体
                    int next = _cache[I(forStep.Arg0!)].I32 + 1;
                    _cache[I(forStep)] = TaggedValue.FromInt(next);
                    current = next > _cache[I(forStep.Arg1!)].I32 ? current.FalseSuccessor! : current.TrueSuccessor!;
                }
                else if (current.BranchCondition != null)
                {
                    current = _cache[I(current.BranchCondition)].AsBool()
                        ? current.TrueSuccessor!
                        : current.FalseSuccessor!;
                }
                else if (current.JumpTarget != null)
                {
                    current = current.JumpTarget;
                }
                else
                {
                    throw new ScriptException("块无终止指令", current.Id);
                }

                YieldIfDue();
            }
            throw new OperationCanceledException(_token);
        }
        finally
        {
            _currentFunc = prevFunc;
        }
    }

    private static int FindPredecessorIndex(SsaBlock block, SsaBlock? last)
    {
        if (last == null) return 0;
        for (int i = 0; i < block.Predecessors.Count; i++)
            if (block.Predecessors[i] == last) return i;
        return 0;
    }

    private void YieldIfDue()
    {
        if (++_yieldCounter >= 10000)
        {
            _yieldCounter = 0;
            Thread.Yield();
        }
    }

    // ============ 指令执行 ============

    private void ExecuteInstruction(SsaValue val, EvalFrame frame)
    {
        int dst = I(val);
        switch (val.Op)
        {
            case SsaOp.ConstBool:
            case SsaOp.ConstByte:
            case SsaOp.ConstInt:
            case SsaOp.ConstUInt:
            case SsaOp.ConstUInt64:
            case SsaOp.ConstDouble:
            case SsaOp.ConstString:
            case SsaOp.ConstPtr:
                break; // 常量已预计算

            case SsaOp.LoadLocal:
                _cache[dst] = frame.Locals[((LocalVariableSymbol)val.Aux!).Slot.Index];
                break;
            case SsaOp.StoreLocal:
                StoreLocalSlot(((LocalVariableSymbol)val.Aux!).Slot.Index, val.Type, val.Arg0!);
                break;
            case SsaOp.LoadGlobal:
                _cache[dst] = _globals[_globalIndex[(VariableSymbol)val.Aux!]];
                break;
            case SsaOp.StoreGlobal:
                StoreGlobalSlot(_globalIndex[(VariableSymbol)val.Aux!], val.Type, val.Arg0!);
                break;

            case SsaOp.AddInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 + _cache[I(val.Arg1!)].I32); break;
            case SsaOp.SubInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 - _cache[I(val.Arg1!)].I32); break;
            case SsaOp.MulInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 * _cache[I(val.Arg1!)].I32); break;
            case SsaOp.DivInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 / _cache[I(val.Arg1!)].I32); break;
            case SsaOp.ModInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 % _cache[I(val.Arg1!)].I32); break;
            case SsaOp.RoundDivInt: _cache[dst] = TaggedValue.FromInt(RoundDiv(_cache[I(val.Arg0!)].I32, _cache[I(val.Arg1!)].I32)); break;

            case SsaOp.AddUInt: _cache[dst] = TaggedValue.FromUInt((uint)_cache[I(val.Arg0!)].I32 + (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.SubUInt: _cache[dst] = TaggedValue.FromUInt((uint)_cache[I(val.Arg0!)].I32 - (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.MulUInt: _cache[dst] = TaggedValue.FromUInt((uint)_cache[I(val.Arg0!)].I32 * (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.DivUInt: _cache[dst] = TaggedValue.FromUInt((uint)_cache[I(val.Arg0!)].I32 / (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.ModUInt: _cache[dst] = TaggedValue.FromUInt((uint)_cache[I(val.Arg0!)].I32 % (uint)_cache[I(val.Arg1!)].I32); break;

            case SsaOp.AddDouble: _cache[dst] = TaggedValue.FromDouble(_cache[I(val.Arg0!)].F64 + _cache[I(val.Arg1!)].F64); break;
            case SsaOp.SubDouble: _cache[dst] = TaggedValue.FromDouble(_cache[I(val.Arg0!)].F64 - _cache[I(val.Arg1!)].F64); break;
            case SsaOp.MulDouble: _cache[dst] = TaggedValue.FromDouble(_cache[I(val.Arg0!)].F64 * _cache[I(val.Arg1!)].F64); break;
            case SsaOp.DivDouble: _cache[dst] = TaggedValue.FromDouble(_cache[I(val.Arg0!)].F64 / _cache[I(val.Arg1!)].F64); break;

            case SsaOp.AddUInt64: _cache[dst] = TaggedValue.FromUInt64(_cache[I(val.Arg0!)].AsUInt64() + _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.SubUInt64: _cache[dst] = TaggedValue.FromUInt64(_cache[I(val.Arg0!)].AsUInt64() - _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.MulUInt64: _cache[dst] = TaggedValue.FromUInt64(_cache[I(val.Arg0!)].AsUInt64() * _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.DivUInt64: _cache[dst] = TaggedValue.FromUInt64(_cache[I(val.Arg0!)].AsUInt64() / _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.ModUInt64: _cache[dst] = TaggedValue.FromUInt64(_cache[I(val.Arg0!)].AsUInt64() % _cache[I(val.Arg1!)].AsUInt64()); break;

            case SsaOp.AndInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 & _cache[I(val.Arg1!)].I32); break;
            case SsaOp.OrInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 | _cache[I(val.Arg1!)].I32); break;
            case SsaOp.XorInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 ^ _cache[I(val.Arg1!)].I32); break;
            case SsaOp.ShlInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 << _cache[I(val.Arg1!)].I32); break;
            case SsaOp.ShrInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32 >> _cache[I(val.Arg1!)].I32); break;
            case SsaOp.NotInt: _cache[dst] = TaggedValue.FromInt(~_cache[I(val.Arg0!)].I32); break;

            case SsaOp.EqInt: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 == _cache[I(val.Arg1!)].I32); break;
            case SsaOp.NeqInt: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 != _cache[I(val.Arg1!)].I32); break;
            case SsaOp.LtInt: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 < _cache[I(val.Arg1!)].I32); break;
            case SsaOp.LeqInt: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 <= _cache[I(val.Arg1!)].I32); break;
            case SsaOp.GtInt: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 > _cache[I(val.Arg1!)].I32); break;
            case SsaOp.GeqInt: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 >= _cache[I(val.Arg1!)].I32); break;

            case SsaOp.EqUInt: _cache[dst] = TaggedValue.FromBool((uint)_cache[I(val.Arg0!)].I32 == (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.NeqUInt: _cache[dst] = TaggedValue.FromBool((uint)_cache[I(val.Arg0!)].I32 != (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.LtUInt: _cache[dst] = TaggedValue.FromBool((uint)_cache[I(val.Arg0!)].I32 < (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.LeqUInt: _cache[dst] = TaggedValue.FromBool((uint)_cache[I(val.Arg0!)].I32 <= (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.GtUInt: _cache[dst] = TaggedValue.FromBool((uint)_cache[I(val.Arg0!)].I32 > (uint)_cache[I(val.Arg1!)].I32); break;
            case SsaOp.GeqUInt: _cache[dst] = TaggedValue.FromBool((uint)_cache[I(val.Arg0!)].I32 >= (uint)_cache[I(val.Arg1!)].I32); break;

            case SsaOp.EqDouble: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].F64 == _cache[I(val.Arg1!)].F64); break;
            case SsaOp.NeqDouble: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].F64 != _cache[I(val.Arg1!)].F64); break;
            case SsaOp.LtDouble: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].F64 < _cache[I(val.Arg1!)].F64); break;
            case SsaOp.LeqDouble: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].F64 <= _cache[I(val.Arg1!)].F64); break;
            case SsaOp.GtDouble: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].F64 > _cache[I(val.Arg1!)].F64); break;
            case SsaOp.GeqDouble: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].F64 >= _cache[I(val.Arg1!)].F64); break;

            case SsaOp.EqUInt64: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].AsUInt64() == _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.NeqUInt64: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].AsUInt64() != _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.LtUInt64: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].AsUInt64() < _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.LeqUInt64: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].AsUInt64() <= _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.GtUInt64: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].AsUInt64() > _cache[I(val.Arg1!)].AsUInt64()); break;
            case SsaOp.GeqUInt64: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].AsUInt64() >= _cache[I(val.Arg1!)].AsUInt64()); break;

            case SsaOp.EqBool: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 == _cache[I(val.Arg1!)].I32); break;
            case SsaOp.NeqBool: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 != _cache[I(val.Arg1!)].I32); break;
            case SsaOp.EqString: _cache[dst] = TaggedValue.FromBool(string.Equals(CoerceString(I(val.Arg0!)), CoerceString(I(val.Arg1!)), StringComparison.Ordinal)); break;
            case SsaOp.NeqString: _cache[dst] = TaggedValue.FromBool(!string.Equals(CoerceString(I(val.Arg0!)), CoerceString(I(val.Arg1!)), StringComparison.Ordinal)); break;
            case SsaOp.EqPtr: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I64 == _cache[I(val.Arg1!)].I64); break;
            case SsaOp.NeqPtr: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I64 != _cache[I(val.Arg1!)].I64); break;
            case SsaOp.EqByte: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 == _cache[I(val.Arg1!)].I32); break;
            case SsaOp.NeqByte: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 != _cache[I(val.Arg1!)].I32); break;
            case SsaOp.LtByte: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 < _cache[I(val.Arg1!)].I32); break;
            case SsaOp.LeqByte: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 <= _cache[I(val.Arg1!)].I32); break;
            case SsaOp.GtByte: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 > _cache[I(val.Arg1!)].I32); break;
            case SsaOp.GeqByte: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 >= _cache[I(val.Arg1!)].I32); break;

            case SsaOp.LogicNot: _cache[dst] = TaggedValue.FromBool(_cache[I(val.Arg0!)].I32 == 0); break;
            case SsaOp.NegInt: _cache[dst] = TaggedValue.FromInt(-_cache[I(val.Arg0!)].I32); break;
            case SsaOp.NegDouble: _cache[dst] = TaggedValue.FromDouble(-_cache[I(val.Arg0!)].F64); break;

            case SsaOp.ConvBoolToInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32); break;
            case SsaOp.ConvByteToInt: _cache[dst] = TaggedValue.FromInt(_cache[I(val.Arg0!)].I32); break;
            case SsaOp.ConvIntToUInt: _cache[dst] = TaggedValue.FromUInt(unchecked((uint)_cache[I(val.Arg0!)].I32)); break;
            case SsaOp.ConvIntToUInt64: _cache[dst] = TaggedValue.FromUInt64((ulong)_cache[I(val.Arg0!)].I32); break;
            case SsaOp.ConvIntToDouble: _cache[dst] = TaggedValue.FromDouble(_cache[I(val.Arg0!)].I32); break;
            case SsaOp.ConvIntToByte: _cache[dst] = TaggedValue.FromByte((byte)_cache[I(val.Arg0!)].I32); break;
            case SsaOp.ConvUIntToUInt64: _cache[dst] = TaggedValue.FromUInt64((uint)_cache[I(val.Arg0!)].I32); break;
            case SsaOp.ConvUInt64ToPtr: _cache[dst] = TaggedValue.FromPtr(_cache[I(val.Arg0!)].I64); break;
            case SsaOp.ConvPtrToInt: _cache[dst] = TaggedValue.FromInt((int)_cache[I(val.Arg0!)].I64); break;
            case SsaOp.ConvIntToPtr: _cache[dst] = TaggedValue.FromPtr(_cache[I(val.Arg0!)].I32); break;
            case SsaOp.ConvDoubleToInt: _cache[dst] = TaggedValue.FromInt((int)_cache[I(val.Arg0!)].F64); break;
            case SsaOp.ConvUInt64ToInt: _cache[dst] = TaggedValue.FromInt(unchecked((int)_cache[I(val.Arg0!)].AsUInt64())); break;
            case SsaOp.ConvToString: _cache[dst] = TaggedValue.FromStringHandle(StoreString(ConvToString(val.Arg0!))); break;
            case SsaOp.ConvToInt: _cache[dst] = TaggedValue.FromInt(ConvToInt(val.Arg0!)); break;

            case SsaOp.ArrayAppend:
                {
                    var arr = CoerceArray(I(val.Arg0!));
                    _cache[dst] = TaggedValue.FromArrayHandle(StoreArray(arr.Append(CacheToValue(val.Arg1!))));
                    break;
                }

            case SsaOp.Phi:
            case SsaOp.CondBranch:
            case SsaOp.Branch:
            case SsaOp.ForStep:
                break;
            case SsaOp.Return:
                _returnValue = val.Arg0 != null ? CacheToValue(val.Arg0) : Value.Void;
                break;

            case SsaOp.Call:
            case SsaOp.StaticCall:
                ExecuteCallToCache(val);
                break;

            case SsaOp.ArrayInit: ExecuteArrayInitToCache(val); break;
            case SsaOp.LoadIndex: ExecuteLoadIndexToCache(val); break;
            case SsaOp.StoreIndex: ExecuteStoreIndexFromCache(val); break;
            case SsaOp.Slice: ExecuteSliceToCache(val); break;
            case SsaOp.ArrayLen:
                {
                    var obj = DerefHandle(val.Arg0!);
                    _cache[dst] = TaggedValue.FromInt(obj is ScriptArray arr ? arr.Length : obj is string s ? s.Length : 0);
                    break;
                }
            case SsaOp.Contains: _cache[dst] = TaggedValue.FromBool(CacheToValue(val.Arg1!).Contains(CacheToValue(val.Arg0!))); break;
            case SsaOp.Concat: ExecuteConcatToCache(val); break;
            case SsaOp.DeepCopy:
                {
                    var src = _cache[I(val.Arg0!)];
                    _cache[dst] = src.IsHandle ? CopyHandleForStore(val.Arg0!.Type, src) : src;
                    break;
                }

            case SsaOp.StructInit: _cache[dst] = TaggedValue.FromStructHandle(StoreStruct(new EcsStruct(((StructType)val.Type).Definition))); break;
            case SsaOp.LoadField: ExecuteLoadFieldToCache(val); break;
            case SsaOp.StoreField: ExecuteStoreFieldFromCache(val); break;
            case SsaOp.LoadFieldIndex: ExecuteLoadFieldIndexToCache(val); break;
            case SsaOp.StoreFieldIndex: ExecuteStoreFieldIndexFromCache(val); break;

            case SsaOp.KeyAction:
                {
                    var key = ((GamePadKeySymbol)val.Aux!).Key;
                    if (val.Const.GetBool()) _capabilities.Input?.ReleaseButtons(key);
                    else _capabilities.Input?.PressButtons(key);
                    break;
                }
            case SsaOp.KeyPress:
                _capabilities.Input?.ClickButtons(((GamePadKeySymbol)val.Aux!).Key, _cache[I(val.Arg0!)].I32, _token);
                break;
            case SsaOp.StickAction:
                {
                    var key = ((GamePadKeySymbol)val.Aux!).Key;
                    int packed = val.Const.GetInt();
                    _capabilities.Input?.SetStick(key, (byte)((packed >> 16) & 0xFF), (byte)((packed >> 8) & 0xFF));
                    break;
                }
            case SsaOp.StickPress:
                {
                    var key = ((GamePadKeySymbol)val.Aux!).Key;
                    int packed = val.Const.GetInt();
                    _capabilities.Input?.ClickStick(key, (byte)((packed >> 16) & 0xFF), (byte)((packed >> 8) & 0xFF), _cache[I(val.Arg0!)].I32, _token);
                    break;
                }
            case SsaOp.Wait:
                WaitMs(_cache[I(val.Arg0!)].I32);
                break;

            case SsaOp.RuntimeValue:
                {
                    var name = ((RuntimeValueNameSymbol)val.Aux!).Name;
                    Value v = name switch
                    {
                        "__APP__" => Value.FromString(_appDir),
                        _ => throw new Exception($"找不到运行时变量 \"{name}\""),
                    };
                    ValueToCache(dst, val.Type, v);
                    break;
                }
            case SsaOp.ImageLabel:
                {
                    var name = ((RuntimeValueNameSymbol)val.Aux!).Name;
                    var vision = _capabilities.Vision ?? throw new Exception("图像标签匹配器未初始化");
                    _cache[dst] = TaggedValue.FromInt(vision.MatchLabel(name));
                    break;
                }

            case SsaOp.Nop:
                break;

            default:
                throw new InvalidOperationException($"未实现的 SsaOp: {val.Op}");
        }
    }

    // ============ 常量预计算 ============

    private void PrecomputeConstant(SsaValue val)
    {
        int dst = I(val);
        switch (val.Op)
        {
            case SsaOp.ConstBool: _constCache[dst] = TaggedValue.FromBool(val.Const.GetBool()); break;
            case SsaOp.ConstByte: _constCache[dst] = TaggedValue.FromByte(val.Const.GetByte()); break;
            case SsaOp.ConstInt: _constCache[dst] = TaggedValue.FromInt(val.Const.GetInt()); break;
            case SsaOp.ConstUInt: _constCache[dst] = TaggedValue.FromUInt(val.Const.GetUInt()); break;
            case SsaOp.ConstUInt64: _constCache[dst] = TaggedValue.FromUInt64(val.Const.GetUInt64()); break;
            case SsaOp.ConstDouble: _constCache[dst] = TaggedValue.FromDouble(val.Const.GetDouble()); break;
            case SsaOp.ConstString: _constCache[dst] = TaggedValue.FromStringHandle(StoreString(val.ConstString ?? "")); break;
            case SsaOp.ConstPtr: _constCache[dst] = TaggedValue.FromPtr(val.Const.GetPtr()); break;
        }
    }

    private static bool IsAllConstantArgs(SsaValue val)
    {
        if (val.Arg0 != null && !val.Arg0.IsConstant) return false;
        if (val.ExtraArgs != null)
            foreach (var arg in val.ExtraArgs)
                if (!arg.IsConstant) return false;
        return true;
    }

    private void PrecomputeArrayInit(SsaValue val)
    {
        var elemType = ((ArrayType)val.Type).ElementType;
        int count = (val.Arg0 != null ? 1 : 0) + (val.ExtraArgs?.Count ?? 0);
        var items = new Value[count];
        int idx = 0;
        if (val.Arg0 != null) items[idx++] = ConstToValue(val.Arg0);
        if (val.ExtraArgs != null) foreach (var a in val.ExtraArgs) items[idx++] = ConstToValue(a);
        _constCache[I(val)] = TaggedValue.FromArrayHandle(StoreArray(ScriptArray.Create(elemType, items, _heap)));
    }

    private Value ConstToValue(SsaValue v)
    {
        var tv = _constCache[I(v)];
        if (!tv.IsHandle) return tv.ToValue();
        var obj = tv.Tag switch
        {
            TaggedValue.STRING => (object?)_heap.GetString(tv.Handle),
            TaggedValue.ARRAY => _heap.GetArray(tv.Handle),
            TaggedValue.STRUCT => _heap.GetStruct(tv.Handle),
            _ => null
        };
        if (obj is string s) return Value.FromString(s);
        if (obj is ScriptArray arr) return Value.FromArray(arr, ((ArrayType)v.Type).ElementType);
        if (obj is EcsStruct es) return Value.FromStruct(es);
        return Value.Void;
    }

    // ============ 缓存工具 ============

    private void ResetCaches() => Array.Copy(_constCache, _cache, _constCache.Length);

    private Value CacheToValue(SsaValue v)
    {
        var tv = _cache[I(v)];
        if (tv.IsHandle)
        {
            var obj = DerefHandle(v);
            if (obj is string s) return Value.FromString(s);
            if (obj is ScriptArray arr) return Value.FromArray(arr, ((ArrayType)v.Type).ElementType);
            if (obj is EcsStruct es) return Value.FromStruct(es);
            return Value.Void;
        }
        return tv.ToValue();
    }

    private void ValueToCache(int id, ScriptType type, Value value)
    {
        if (type.Equals(ScriptType.Int)) _cache[id] = TaggedValue.FromInt(value.AsInt());
        else if (type.Equals(ScriptType.Bool)) _cache[id] = TaggedValue.FromBool(value.AsBool());
        else if (type.Equals(ScriptType.Byte)) _cache[id] = TaggedValue.FromByte(value.AsByte());
        else if (type.Equals(ScriptType.UInt)) _cache[id] = TaggedValue.FromUInt(value.AsUInt());
        else if (type.Equals(ScriptType.Double)) _cache[id] = TaggedValue.FromDouble(value.AsDouble());
        else if (type.Equals(ScriptType.UInt64)) _cache[id] = TaggedValue.FromUInt64(value.AsUInt64());
        else if (type.Equals(ScriptType.Ptr)) _cache[id] = TaggedValue.FromPtr(value.AsPtr());
        else if (type.Equals(ScriptType.String)) _cache[id] = TaggedValue.FromStringHandle(StoreString(value.AsString()));
        else if (type is ArrayType) _cache[id] = TaggedValue.FromArrayHandle(StoreArray(value.AsArray().Clone()));
        else if (type is StructType) _cache[id] = TaggedValue.FromStructHandle(StoreStruct(new EcsStruct(value.AsStruct().Definition, value.AsStruct().NativePtr)));
    }

    private int ConvToInt(SsaValue v)
    {
        var tv = _cache[I(v)];
        if (tv.IsIntegerCategory) return tv.I32;
        if (tv.IsDoubleCategory) return SaturateD2I(tv.F64);
        if (tv.IsString) return EasyCon.Script.Bytecode.EcsConvText.ParseIntLiteral(_heap.GetString(tv.Handle));
        throw new InvalidCastException($"无法从 {v.Type} 转换为 int");
    }

    private static int SaturateD2I(double d)
    {
        if (double.IsNaN(d)) return 0;
        if (d >= int.MaxValue) return int.MaxValue;
        if (d <= int.MinValue) return int.MinValue;
        return (int)d;
    }

    private string ConvToString(SsaValue v)
    {
        var tv = _cache[I(v)];
        if (v.Type.Equals(ScriptType.Bool)) return tv.I32 != 0 ? "true" : "false";
        if (tv.IsIntegerCategory) return tv.I32.ToString();
        if (v.Type.Equals(ScriptType.UInt64)) return tv.AsUInt64().ToString();
        if (v.Type.Equals(ScriptType.Ptr)) return tv.I64.ToString();
        if (tv.IsDoubleCategory) return tv.F64.ToString();
        if (tv.IsHandle) return CacheToValue(v).ToString();
        return "";
    }

    private Value GetReturnValue() => _returnValue;

    private string CoerceString(int id) => _cache[id].IsString ? _heap.GetString(_cache[id].Handle) : "";
    private ScriptArray CoerceArray(int id) => _heap.GetArray(_cache[id].Handle);
    private EcsStruct CoerceStruct(int id) => _heap.GetStruct(_cache[id].Handle);

    private object? DerefHandle(SsaValue v)
    {
        var tv = _cache[I(v)];
        if (!tv.IsHandle) return null;
        return tv.Tag switch
        {
            TaggedValue.STRING => _heap.GetString(tv.Handle),
            TaggedValue.ARRAY => _heap.GetArray(tv.Handle),
            TaggedValue.STRUCT => _heap.GetStruct(tv.Handle),
            _ => null
        };
    }

    private int StoreString(string s) => _heap.StoreString(s);
    private int StoreArray(ScriptArray arr) => _heap.StoreArray(arr);
    private int StoreStruct(EcsStruct s) => _heap.StoreStruct(s);

    private void StoreLocalSlot(int slotIdx, ScriptType type, SsaValue src)
    {
        var frame = _localFrames.Peek();
        frame.Locals[slotIdx] = _cache[I(src)].IsHandle ? CopyHandleForStore(type, _cache[I(src)]) : _cache[I(src)];
    }

    private void StoreGlobalSlot(int gidx, ScriptType type, SsaValue src)
    {
        _globals[gidx] = _cache[I(src)].IsHandle ? CopyHandleForStore(type, _cache[I(src)]) : _cache[I(src)];
    }

    private TaggedValue CopyHandleForStore(ScriptType type, TaggedValue tv)
    {
        if (!tv.IsHandle) return tv;
        return tv.Tag switch
        {
            TaggedValue.STRING => TaggedValue.FromStringHandle(_heap.DeepCopyHandle(tv.Handle)),
            TaggedValue.ARRAY => TaggedValue.FromArrayHandle(_heap.DeepCopyHandle(tv.Handle)),
            TaggedValue.STRUCT => TaggedValue.FromStructHandle(_heap.DeepCopyHandle(tv.Handle)),
            _ => tv
        };
    }

    // ============ 调用 ============

    private void ExecuteCallToCache(SsaValue val)
    {
        var function = (FunctionSymbol)val.Aux!;
        var argCount = (val.Arg0 != null ? 1 : 0) + (val.ExtraArgs?.Count ?? 0);

        Value result;
        if (argCount == 0)
        {
            result = _functions.ContainsKey(function)
                ? CallUserFunction(function, ReadOnlySpan<Value>.Empty, _token)
                : _callables[function].Invoke(ReadOnlySpan<Value>.Empty, _capabilities, _token);
        }
        else
        {
            Value[]? rented = null;
            var args = argCount <= 8 ? (rented = ArrayPool<Value>.Shared.Rent(argCount)) : new Value[argCount];
            try
            {
                if (val.Arg0 != null) args[0] = CacheToValue(val.Arg0);
                if (val.ExtraArgs != null)
                    for (int i = 0; i < val.ExtraArgs.Count; i++)
                        args[i + 1] = CacheToValue(val.ExtraArgs[i]);
                var span = args.AsSpan(0, argCount);
                result = _functions.ContainsKey(function)
                    ? CallUserFunction(function, span, _token)
                    : _callables[function].Invoke(span, _capabilities, _token);
            }
            finally
            {
                if (rented != null) ArrayPool<Value>.Shared.Return(rented);
            }
        }

        if (function.ReturnType.Equals(ScriptType.Void)) return;
        ValueToCache(I(val), function.ReturnType, result);
    }

    private Value CallUserFunction(FunctionSymbol function, ReadOnlySpan<Value> args, CancellationToken token)
    {
        if (!_functions.TryGetValue(function, out var func))
            throw new InvalidOperationException($"未找到函数: {function.Name}");
        if (token.IsCancellationRequested)
            throw new OperationCanceledException(token);

        // 帧布局取被调函数定义符号（导入符号的 Layout 仅含参数窗，会越界）
        var frame = new EvalFrame(func.Symbol.Layout.SlotCount);
        for (int i = 0; i < args.Length; i++)
        {
            var param = func.Symbol.Parameters[i];
            ValueToSlot(frame, param.Slot.Index, param.Type, args[i]);
        }

        // 自递归：同一函数 SSA 值在嵌套帧中互相覆盖，需缓存隔离
        var isRecursive = _currentFunc != null && function == _currentFunc.Symbol;
        if (isRecursive)
        {
            var savedCache = _cache;
            _cache = new TaggedValue[savedCache.Length];
            ResetCaches();
            _localFrames.Push(frame);
            try { EvaluateFunction(func); }
            finally { _localFrames.Pop(); }
            _cache = savedCache;
        }
        else
        {
            _localFrames.Push(frame);
            try { EvaluateFunction(func); }
            finally { _localFrames.Pop(); }
        }
        return GetReturnValue();
    }

    private void ValueToSlot(EvalFrame frame, int slotIdx, ScriptType type, Value value)
    {
        if (type.Equals(ScriptType.Int)) frame.Locals[slotIdx] = TaggedValue.FromInt(value.AsInt());
        else if (type.Equals(ScriptType.Bool)) frame.Locals[slotIdx] = TaggedValue.FromBool(value.AsBool());
        else if (type.Equals(ScriptType.Byte)) frame.Locals[slotIdx] = TaggedValue.FromByte(value.AsByte());
        else if (type.Equals(ScriptType.UInt)) frame.Locals[slotIdx] = TaggedValue.FromUInt(value.AsUInt());
        else if (type.Equals(ScriptType.UInt64)) frame.Locals[slotIdx] = TaggedValue.FromUInt64(value.AsUInt64());
        else if (type.Equals(ScriptType.Ptr)) frame.Locals[slotIdx] = TaggedValue.FromPtr(value.AsPtr());
        else if (type.Equals(ScriptType.Double)) frame.Locals[slotIdx] = TaggedValue.FromDouble(value.AsDouble());
        else if (type.Equals(ScriptType.String)) frame.Locals[slotIdx] = TaggedValue.FromStringHandle(StoreString(value.AsString()));
        else if (type is ArrayType) frame.Locals[slotIdx] = TaggedValue.FromArrayHandle(StoreArray(value.AsArray().Clone()));
        else if (type is StructType)
        {
            var src = value.AsStruct();
            frame.Locals[slotIdx] = TaggedValue.FromStructHandle(StoreStruct(new EcsStruct(src.Definition, src.NativePtr)));
        }
    }

    private void PushFrame(FunctionSymbol function) => _localFrames.Push(new EvalFrame(function.Layout.SlotCount));

    private void PopFrame()
    {
        var frame = _localFrames.Pop();
        var locals = frame.Locals;
        for (int i = 0; i < locals.Length; i++)
            if (locals[i].IsHandle) _heap.Free(locals[i].Handle);
    }

    // ============ 复合数据 ============

    private void ExecuteArrayInitToCache(SsaValue val)
    {
        if (_cache[I(val)].Tag != 0) return; // 全常量已预计算
        var items = new List<Value>();
        if (val.Arg0 != null)
        {
            items.Add(CacheToValue(val.Arg0));
            if (val.ExtraArgs != null)
                foreach (var arg in val.ExtraArgs)
                    items.Add(CacheToValue(arg));
        }
        var elemType = ((ArrayType)val.Type).ElementType;
        _cache[I(val)] = TaggedValue.FromArrayHandle(StoreArray(ScriptArray.Create(elemType, items, _heap)));
    }

    private void ExecuteLoadIndexToCache(SsaValue val)
    {
        var obj = DerefHandle(val.Arg0!);
        int index = _cache[I(val.Arg1!)].I32;
        if (obj is string s)
        {
            if (index < 0 || index >= s.Length)
                throw new Exception($"数组下标越界: 字符串长度={s.Length}, index={index}");
            _cache[I(val)] = TaggedValue.FromStringHandle(StoreString(s[index].ToString()));
            return;
        }
        var container = (ScriptArray)obj!;
        if (index < 0 || index >= container.Length)
            throw new Exception($"数组下标越界: 数组长度={container.Length}, index={index}");
        var elemType = ((ArrayType)val.Arg0!.Type).ElementType;
        ValueToCache(I(val), elemType, container[index]);
    }

    private void ExecuteStoreIndexFromCache(SsaValue val)
    {
        var container = CoerceArray(I(val.Arg0!));
        int index = _cache[I(val.Arg1!)].I32;
        var value = CacheToValue(val.ExtraArgs![0]);
        if (val.Arg0 is { Op: SsaOp.LoadLocal, Aux: LocalVariableSymbol local })
        {
            ref var slot = ref _localFrames.Peek().Locals[local.Slot.Index];
            if (slot.IsArray) { _heap.GetArray(slot.Handle).SetItem(index, value); return; }
        }
        else if (val.Arg0 is { Op: SsaOp.LoadGlobal, Aux: GlobalVariableSymbol gv })
        {
            ref var gslot = ref _globals[_globalIndex[gv]];
            if (gslot.IsArray) { _heap.GetArray(gslot.Handle).SetItem(index, value); return; }
        }
        container.SetItem(index, value);
    }

    private void ExecuteSliceToCache(SsaValue val)
    {
        var obj = DerefHandle(val.Arg0!);
        int start = _cache[I(val.Arg1!)].I32;
        int endIdx;
        if (val.ExtraArgs != null && val.ExtraArgs[0].Type.Equals(ScriptType.Int))
            endIdx = _cache[I(val.ExtraArgs[0])].I32;
        else if (obj is ScriptArray arr) endIdx = arr.Length;
        else if (obj is string s) endIdx = s.Length;
        else endIdx = 0;

        if (obj is string str)
        {
            if (start > str.Length || endIdx > str.Length || start > endIdx)
                throw new Exception($"数组下标越界: 字符串长度={str.Length}, start={start}, end={endIdx}");
            _cache[I(val)] = TaggedValue.FromStringHandle(StoreString(str[new Range(start, endIdx)]));
        }
        else if (obj is ScriptArray container)
        {
            if (start > container.Length || endIdx > container.Length || start > endIdx)
                throw new Exception($"数组下标越界: 数组长度={container.Length}, start={start}, end={endIdx}");
            _cache[I(val)] = TaggedValue.FromArrayHandle(StoreArray(container.GetRange(start, endIdx - start)));
        }
        else throw new Exception("不支持切片的类型");
    }

    private void ExecuteConcatToCache(SsaValue val)
    {
        var leftType = val.Arg0!.Type;
        var rightType = val.Arg1!.Type;
        if (leftType.Equals(ScriptType.String) || rightType.Equals(ScriptType.String))
        {
            var left = leftType.Equals(ScriptType.String) ? CoerceString(I(val.Arg0!)) : _cache[I(val.Arg0!)].I32.ToString();
            var right = rightType.Equals(ScriptType.String) ? CoerceString(I(val.Arg1!)) : _cache[I(val.Arg1!)].I32.ToString();
            _cache[I(val)] = TaggedValue.FromStringHandle(StoreString(string.Concat(left, right)));
        }
        else
        {
            var result = CacheToValue(val.Arg0!).Concat(CacheToValue(val.Arg1!));
            if (result.Type.Equals(ScriptType.String))
                _cache[I(val)] = TaggedValue.FromStringHandle(StoreString(result.AsString()));
            else if (result.AsArray() is ScriptArray arr)
                _cache[I(val)] = TaggedValue.FromArrayHandle(StoreArray(arr));
        }
    }

    private void ExecuteLoadFieldToCache(SsaValue val)
    {
        var instance = CoerceStruct(I(val.Arg0!));
        var field = (EcsFieldDef)val.Aux!;
        if (field.FieldType is ArrayType arrType)
        {
            var items = new Value[arrType.Count];
            for (int i = 0; i < arrType.Count; i++)
                items[i] = RawToValue(instance.GetFieldElement(field, i), arrType.ElementType);
            _cache[I(val)] = TaggedValue.FromArrayHandle(StoreArray(ScriptArray.Create(arrType.ElementType, items, _heap)));
            return;
        }
        if (field.FieldType is StructType)
        {
            _cache[I(val)] = TaggedValue.FromStructHandle(StoreStruct(instance.GetNested(field)));
            return;
        }
        WriteRawToCache(I(val), field.FieldType, instance.GetField(field));
    }

    private void ExecuteStoreFieldFromCache(SsaValue val)
    {
        var instance = CoerceStruct(I(val.Arg0!));
        var field = (EcsFieldDef)val.Aux!;
        instance.SetField(field, ReadRawForType(val.Arg1!, field.FieldType));
    }

    private void ExecuteLoadFieldIndexToCache(SsaValue val)
    {
        var instance = CoerceStruct(I(val.Arg0!));
        int index = _cache[I(val.Arg1!)].I32;
        var field = (EcsFieldDef)val.Aux!;
        if (val.Type is StructType)
        {
            _cache[I(val)] = TaggedValue.FromStructHandle(StoreStruct(instance.GetNested(field, index)));
            return;
        }
        WriteRawToCache(I(val), val.Type, instance.GetFieldElement(field, index));
    }

    private void ExecuteStoreFieldIndexFromCache(SsaValue val)
    {
        var instance = CoerceStruct(I(val.Arg0!));
        int index = _cache[I(val.Arg1!)].I32;
        var field = (EcsFieldDef)val.Aux!;
        var elemType = TypeLayout.GetElementType(field.FieldType);
        instance.SetFieldElement(field, index, ReadRawForType(val.ExtraArgs![0], elemType));
    }

    private object ReadRawForType(SsaValue v, ScriptType type)
    {
        var tv = _cache[I(v)];
        if (type.Equals(ScriptType.Byte)) return (byte)tv.I32;
        if (type.Equals(ScriptType.Int)) return tv.I32;
        if (type.Equals(ScriptType.Bool)) return tv.I32 != 0;
        if (type.Equals(ScriptType.UInt)) return unchecked((uint)tv.I32);
        if (type.Equals(ScriptType.UInt64)) return tv.AsUInt64();
        if (type.Equals(ScriptType.Ptr)) return new IntPtr(tv.I64);
        if (type.Equals(ScriptType.Double)) return tv.F64;
        if (type.Equals(ScriptType.String)) return CoerceString(I(v));
        if (type is StructType) return CoerceStruct(I(v));
        return tv.I32;
    }

    private void WriteRawToCache(int id, ScriptType type, object raw)
    {
        if (type.Equals(ScriptType.Byte)) _cache[id] = TaggedValue.FromByte((byte)raw);
        else if (type.Equals(ScriptType.Int)) _cache[id] = TaggedValue.FromInt((int)raw);
        else if (type.Equals(ScriptType.Bool)) _cache[id] = TaggedValue.FromBool((bool)raw);
        else if (type.Equals(ScriptType.UInt)) _cache[id] = TaggedValue.FromUInt((uint)raw);
        else if (type.Equals(ScriptType.UInt64)) _cache[id] = TaggedValue.FromUInt64((ulong)raw);
        else if (type.Equals(ScriptType.Ptr)) _cache[id] = TaggedValue.FromPtr(((IntPtr)raw).ToInt64());
        else if (type.Equals(ScriptType.Double)) _cache[id] = TaggedValue.FromDouble((double)raw);
        else if (type.Equals(ScriptType.String)) _cache[id] = TaggedValue.FromStringHandle(StoreString((string)raw));
        else if (type is StructType) _cache[id] = TaggedValue.FromStructHandle(StoreStruct((EcsStruct)raw));
    }

    private static Value RawToValue(object raw, ScriptType type)
    {
        if (type.Equals(ScriptType.Byte)) return Value.FromByte((byte)raw);
        if (type.Equals(ScriptType.Int)) return Value.FromInt((int)raw);
        if (type.Equals(ScriptType.Bool)) return Value.FromBool((bool)raw);
        if (type.Equals(ScriptType.UInt)) return Value.FromUInt((uint)raw);
        if (type.Equals(ScriptType.UInt64)) return Value.FromUInt64((ulong)raw);
        if (type.Equals(ScriptType.Ptr)) return Value.FromPtr(((IntPtr)raw).ToInt64());
        if (type.Equals(ScriptType.Double)) return Value.FromDouble((double)raw);
        if (type.Equals(ScriptType.String)) return Value.FromString((string)raw);
        if (type is StructType) return Value.FromStruct((EcsStruct)raw);
        return Value.Void;
    }

    private static int RoundDiv(int a, int b) => (a + b / 2) / b;

    private static void CollectGlobalVars(SsaFunction func, List<VariableSymbol> list, HashSet<VariableSymbol> seen)
    {
        foreach (var block in func.Blocks)
            foreach (var inst in block.Instructions)
                if (inst.Aux is GlobalVariableSymbol gv && seen.Add(gv))
                    list.Add(gv);
    }

    public void Dispose()
    {
        for (int i = 0; i < _globals.Length; i++)
            if (_globals[i].IsHandle) _heap.Free(_globals[i].Handle);
        foreach (var frame in _localFrames)
            for (int i = 0; i < frame.Locals.Length; i++)
                if (frame.Locals[i].IsHandle) _heap.Free(frame.Locals[i].Handle);
        _localFrames.Clear();
        _heap.FreeAll();
    }
}