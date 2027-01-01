using EasyCon.Script.Binding;
using EasyCon.Script.Resolution;
using EasyCon.Script.Symbols;
using EasyCon.Script.Syntax;
using EasyCon.Script.Text;
using EasyScript;
using System.Collections.Immutable;
using System.Reflection;
using System.Text;

namespace EasyCon.Script.Bytecode.Ecx;

public sealed record EcxBytecodeGenerateOptions
{
    public const int MaxVariables = 48;
    public const int MaxListItems = 63;

    public ImmutableHashSet<string>? ExternalVariables { get; init; }
    public IReadOnlyList<string>? ExternalLabels { get; init; }
    /// <summary>编译期标签格式校验（标签名 → 错误消息，null = 合格）。</summary>
    public Func<string, string?>? LabelFormatCheck { get; init; }
}

public sealed record EcxBytecodeGenerateResult(byte[] Bytes, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Success => Diagnostics.All(d => !d.IsError);
}

internal sealed record EcxBytecodeInstruction(byte Type, byte Cmd, uint Left, uint Right)
{
    public void WriteTo(Stream stream)
    {
        stream.WriteByte(Type);
        stream.WriteByte(Cmd);
        WriteBE32(stream, Left);
        WriteBE32(stream, Right);
    }

    private static void WriteBE32(Stream stream, uint v)
    {
        stream.WriteByte((byte)(v >> 24));
        stream.WriteByte((byte)(v >> 16));
        stream.WriteByte((byte)(v >> 8));
        stream.WriteByte((byte)v);
    }
}

/// <summary>
/// ECS 绑定树 → SCS（10B 大端定长 ECX 指令）直接代码生成器。
/// 不经 VM2 栈式 IR / ECX1，直接映射 ECX 控制流原语：
/// 下划线常量直接内联其值、FUNC 定义与 CALL、IF/ELIF/ELSE/ENDIF、FOR/NEXT/BREAK、
/// VAR/CALCULATE、RANDOM、PRINT、AMIIBO_LOAD 等。不符合导出限制的构造报 ECX0304 诊断。
/// </summary>
public sealed class EcxBytecodeGenerator
{
    public const string DiagnosticCode = DiagnosticCodes.OfflineCapability;

    private const uint VarSpace = 0xFFFFFFC0u;
    private const uint LeftTempAddr = 0xFFFFFF7Eu;
    private const uint FirstMemAddr = 0xFFFFFF7Cu;
    private const uint LastVarAddr = 0xFFFFFFEFu;

    private sealed record OpenLoop(BoundLabel BreakLabel, BoundLabel ContinueLabel, uint BreakFlagSlot, uint ContinueFlagSlot);

    private readonly List<EcxBytecodeInstruction> _code = [];
    private readonly List<Diagnostic> _diagnostics = [];
    private readonly Dictionary<VariableSymbol, uint> _varSlots = [];
    private readonly HashSet<VariableSymbol> _loopVariables = [];
    private readonly Dictionary<BoundLabel, uint> _breakFlagSlots = [];
    private readonly Dictionary<BoundLabel, uint> _continueFlagSlots = [];
    private readonly Dictionary<FunctionSymbol, uint> _functionIds = [];
    private readonly List<FunctionSymbol> _emittedFunctions = [];
    private readonly List<OpenLoop> _openLoops = [];
    private List<uint> _scratchSlots = [];

    private int _tempCursor;
    private SourceText _sourceText = SourceText.From("");

    public EcxBytecodeGenerateResult Generate(string source, string fileName, EcxBytecodeGenerateOptions? options = null)
    {
        options ??= new EcxBytecodeGenerateOptions();
        _sourceText = SourceText.From(source, fileName);

        SyntaxTree tree = SyntaxTree.Parse(_sourceText);
        if (tree.Diagnostics.Any(d => d.IsError))
            return new EcxBytecodeGenerateResult([], tree.Diagnostics.DistinctStable().ToList());

        if (tree.Root.Members.Any(m => m is ImportStmt))
        {
            Report(new TextLocation(_sourceText, new SourceSpan(0, 0)), "ECX 导出暂不支持 IMPORT 外部模块，请将依赖内联到单脚本中");
            return Fail();
        }

        var (resolution, _) = InterfaceScopeSynthesizer.Synthesize(
            tree, ImmutableArray<ImportedInterface>.Empty, includeCaptureHoles: false);
        BoundProgram program = EasyCon.Script.Binding.Binder.BindProgram(resolution, options.ExternalVariables, eagerBindMainFunctions: true,
            labelFormatCheck: options.LabelFormatCheck);
        List<Diagnostic> bindErrors = program.Diagnostics.Where(d => d.IsError).ToList();
        if (bindErrors.Count > 0)
        {
            List<Diagnostic> filtered = [];
            HashSet<string> visionSeen = new(StringComparer.Ordinal);
            HashSet<string> fileSeen = new(StringComparer.Ordinal);
            foreach (Diagnostic d in bindErrors)
            {
                if (TryGetUnresolvedVisionName(d.Message, out string visionName))
                {
                    if (visionSeen.Add(visionName))
                        filtered.Add(Diagnostic.Error(d.Location, $"ECX 限制：不支持识图、OCR 等命令（{visionName} 属于视觉/识图功能）", DiagnosticCode));
                    continue;
                }
                if (TryGetUnresolvedFileFunctionName(d.Message, out string fileFunctionName))
                {
                    if (fileSeen.Add(fileFunctionName))
                        filtered.Add(Diagnostic.Error(d.Location, $"ECX 限制：不支持文件操作函数 {fileFunctionName}（文件读写禁止烧录）", DiagnosticCode));
                    continue;
                }
                filtered.Add(d);
            }
            return new EcxBytecodeGenerateResult([], filtered.DistinctStable().ToList());
        }

        if (!program.Functions.TryGetValue(program.MainFunction, out BoundBlockStatement? mainBody))
        {
            Report(new TextLocation(_sourceText, new SourceSpan(0, 0)), "无法绑定主程序语句块");
            return Fail();
        }

        // 可达性先行：不可达函数不生成字节码，限制检查也只覆盖可达函数（与发射范围一致）
        HashSet<FunctionSymbol> reachable = ReachableFunctions(program);
        ValidateEcxLimits(program, mainBody, reachable);
        PrepareFunctions(program, reachable);
        PrepareVariables(mainBody, program);
        if (_diagnostics.Count > 0)
            return Fail();

        try
        {
            EmitFunctionDefinitions(program);
            _tempCursor = 0;
            EmitStatements(mainBody.Statements, null);
            Emit(4, 55); // CONTROL STOP：脚本正常结束

            if (_diagnostics.Any(d => d.IsError))
                return Fail();
            using var ms = new MemoryStream();
            foreach (EcxBytecodeInstruction ins in _code)
                ins.WriteTo(ms);
            return new EcxBytecodeGenerateResult(ms.ToArray(), _diagnostics.DistinctStable().ToList());
        }
        catch (EcxBytecodeTempOverflowException ex)
        {
            Report(ex.Location, ex.Message);
            return Fail();
        }
    }

    private EcxBytecodeGenerateResult Fail() =>
        new([], _diagnostics.Count > 0 ? _diagnostics.DistinctStable().ToList() : []);

    #region Binding graph traversal helpers

    private static IEnumerable<BoundNode> ChildBoundNodes(BoundNode node)
    {
        foreach (FieldInfo f in node.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            foreach (BoundNode child in ExtractChildren(f.GetValue(node)))
                yield return child;
        foreach (PropertyInfo p in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length == 0)
                foreach (BoundNode child in ExtractChildren(p.GetValue(node)))
                    yield return child;
        }
    }

    private static IEnumerable<BoundNode> ExtractChildren(object? value)
    {
        switch (value)
        {
            case null or string:
                yield break;
            case BoundNode bn:
                yield return bn;
                yield break;
            case System.Collections.IEnumerable seq when value.GetType().IsGenericType &&
                (value.GetType().GetGenericTypeDefinition() == typeof(ImmutableArray<>) || value is System.Collections.IList):
                foreach (object? item in seq)
                {
                    if (item is BoundNode ibn)
                        yield return ibn;
                    else if (item != null && item.GetType().IsValueType && item.GetType().Name.StartsWith("ValueTuple", StringComparison.Ordinal))
                    {
                        foreach (FieldInfo tf in item.GetType().GetFields())
                            if (tf.GetValue(item) is BoundNode tbn)
                                yield return tbn;
                    }
                }
                yield break;
            default:
                if (value.GetType().IsValueType && value.GetType().Name.StartsWith("ValueTuple", StringComparison.Ordinal))
                {
                    foreach (FieldInfo tf in value.GetType().GetFields())
                        if (tf.GetValue(value) is BoundNode tbn)
                            yield return tbn;
                }
                yield break;
        }
    }

    private static IEnumerable<BoundNode> Walk(BoundNode root)
    {
        var stack = new Stack<BoundNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            BoundNode cur = stack.Pop();
            yield return cur;
            foreach (BoundNode child in ChildBoundNodes(cur).Reverse())
                stack.Push(child);
        }
    }

    #endregion

    #region Planning

    /// <summary>从 main 出发按调用边 BFS 收集可达用户函数（含 main）；不可达函数不发射、不检查限制。</summary>
    private static HashSet<FunctionSymbol> ReachableFunctions(BoundProgram program)
    {
        var reachable = new HashSet<FunctionSymbol> { program.MainFunction };
        var queue = new Queue<FunctionSymbol>();
        queue.Enqueue(program.MainFunction);
        while (queue.Count > 0)
        {
            FunctionSymbol fn = queue.Dequeue();
            if (!program.Functions.TryGetValue(fn, out BoundBlockStatement? body))
                continue;
            foreach (BoundNode n in Walk(body))
            {
                if (n is BoundCallExpression call && !BuiltinFunctions.IsBuiltin(call.Function) &&
                    program.Functions.ContainsKey(call.Function) && reachable.Add(call.Function))
                    queue.Enqueue(call.Function);
            }
        }
        return reachable;
    }

    private void PrepareFunctions(BoundProgram program, HashSet<FunctionSymbol> reachable)
    {
        List<FunctionSymbol> funcs = reachable
            .Where(f => f != program.MainFunction)
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToList();

        foreach (FunctionSymbol fn in funcs)
        {
            if (HasCallCycle(program, fn, fn, new HashSet<FunctionSymbol>()))
            {
                BoundBlockStatement body = program.Functions[fn];
                BoundCallExpression? bad = Walk(body).OfType<BoundCallExpression>().FirstOrDefault(c => c.Function == fn);
                Report(LocOf(bad != null ? bad : body), $"ECX 不支持递归函数调用：{fn.Name}");
            }
        }

        uint id = 1;
        foreach (FunctionSymbol fn in funcs)
        {
            _functionIds[fn] = id++;
            _emittedFunctions.Add(fn);
        }
    }

    /// <summary>
    /// 用户拍板的三条 SCS（10B ECX）格式硬限制（任何一条不满足都禁止导出烧录）：
    /// 1. 函数不能有参数和返回值；
    /// 2. 所有变量必须都是全局变量（函数体内不得声明局部变量或局部循环变量）；
    /// 3. 不能有识图、OCR 等命令（标签引用与非白名单内置函数一律拒绝）。
    /// 只检查可达函数（不可达函数不生成字节码，与 PrepareFunctions 的发射范围一致）。
    /// </summary>
    private void ValidateEcxLimits(BoundProgram program, BoundBlockStatement mainBody, HashSet<FunctionSymbol> reachable)
    {
        if (program.ILNames.Length > 0)
        {
            Report(LocOf(mainBody), $"ECX 限制：不支持识图、OCR 等命令（检测到图像标签引用：{string.Join("、", program.ILNames.Take(3))}）");
        }

        foreach ((FunctionSymbol fn, BoundBlockStatement body) in program.Functions)
        {
            if (fn == program.MainFunction || !reachable.Contains(fn) || BuiltinFunctions.IsBuiltin(fn) || fn.LibraryName != "internal")
                continue;

            if (fn.Parameters.Length > 0)
            {
                Report(LocOf(body), $"ECX 限制：函数 {fn.Name} 不能有参数（检测到 {fn.Parameters.Length} 个参数）");
            }
            if (fn.ReturnType != ScriptType.Void)
            {
                Report(LocOf(body), $"ECX 限制：函数 {fn.Name} 不能有返回值（当前返回类型为 {fn.ReturnType}）");
            }

            HashSet<VariableSymbol> reportedVars = [];
            foreach (BoundNode n in Walk(body))
            {
                if (n is BoundVariableDeclaration vd && vd.Variable is LocalVariableSymbol)
                {
                    if (reportedVars.Add(vd.Variable))
                        Report(LocOf(vd), $"ECX 限制：函数 {fn.Name} 内的变量 {vd.Variable.Name} 是局部变量，所有变量必须都是全局变量");
                }
                else if (n is BoundForStatement { Kind2: ForKind.Full, Variable: LocalVariableSymbol } f)
                {
                    if (reportedVars.Add(f.Variable))
                        Report(LocOf(f), $"ECX 限制：函数 {fn.Name} 内的循环变量 {f.Variable.Name} 属于函数局部变量，所有变量必须都是全局变量（请将循环移到函数外）");
                }
                else if (n is BoundReturnStatement { Expression: not null } r)
                {
                    Report(LocOf(r), $"ECX 限制：函数 {fn.Name} 内的 RETURN 不能携带返回值");
                }
            }
        }

        foreach (BoundNode n in Walk(mainBody))
        {
            if (n is BoundVariableDeclaration vd && vd.Variable is LocalVariableSymbol)
            {
                // 顶层显式声明由 Binder 生成为 GlobalVariableSymbol；兜底拒绝非常规局部声明
                Report(LocOf(vd), $"ECX 限制：变量 {vd.Variable.Name} 不是全局变量，所有变量必须都是全局变量");
            }
        }

        IEnumerable<BoundBlockStatement> allBodies = new[] { mainBody }
            .Concat(program.Functions
                .Where(kv => kv.Key != program.MainFunction && reachable.Contains(kv.Key)
                    && !BuiltinFunctions.IsBuiltin(kv.Key) && kv.Key.LibraryName == "internal")
                .Select(kv => kv.Value));
        foreach (BoundNode n in allBodies.SelectMany(Walk))
        {
            if (n is BoundCallExpression call && IsFileOperationName(call.Function.Name))
                Report(LocOf(call), $"ECX 限制：不支持文件操作函数 {call.Function.Name}（文件读写禁止烧录）");
        }
    }

    private static bool HasCallCycle(BoundProgram program, FunctionSymbol start, FunctionSymbol current, HashSet<FunctionSymbol> visiting)
    {
        if (!visiting.Add(current))
            return false;
        if (program.Functions.TryGetValue(current, out BoundBlockStatement? body))
        {
            foreach (BoundNode n in Walk(body))
            {
                if (n is not BoundCallExpression call || BuiltinFunctions.IsBuiltin(call.Function))
                    continue;
                if (call.Function == start)
                    return true;
                if (program.Functions.ContainsKey(call.Function) && HasCallCycle(program, start, call.Function, visiting))
                    return true;
            }
        }
        visiting.Remove(current);
        return false;
    }

    private void PrepareVariables(BoundBlockStatement mainBody, BoundProgram program)
    {
        // 收集所有循环变量（只读但非编译期常量）
        foreach (BoundNode n in Walk(mainBody).Concat(_emittedFunctions.SelectMany(f => Walk(program.Functions[f]))))
        {
            if (n is BoundForStatement { Kind2: ForKind.Full, Variable: not null } f)
                _loopVariables.Add(f.Variable);
        }

        var used = new List<VariableSymbol>();
        var seen = new HashSet<VariableSymbol>();

        void UseVar(VariableSymbol v, BoundNode where)
        {
            if (!seen.Add(v) || IsFoldableConstant(v))
                return;
            if (!IsSupportedScalarType(v.Type))
            {
                Report(LocOf(where), $"ECX 仅支持整数标量变量，不支持 {v.Type} 类型变量 ${v.Name}");
                return;
            }
            used.Add(v);
        }

        foreach (BoundNode n in Walk(mainBody).Concat(_emittedFunctions.SelectMany(f => Walk(program.Functions[f]))))
        {
            if (n is BoundVariableDeclaration vd)
                UseVar(vd.Variable, vd);
            else if (n is BoundVariableExpression ve)
                UseVar(ve.Variable, ve);
        }
        foreach (FunctionSymbol fn in _emittedFunctions)
        {
            foreach (ParamSymbol p in fn.Parameters)
                UseVar(p, program.Functions[fn]);
        }

        int slot = 0;
        foreach (VariableSymbol v in used)
        {
            if (slot >= EcxBytecodeGenerateOptions.MaxVariables - 4)
            {
                Report(LocOf(mainBody), $"ECX 变量槽位不足（上限 {EcxBytecodeGenerateOptions.MaxVariables}，含全局变量与循环变量）");
                break;
            }
            _varSlots[v] = VarSpace + (uint)slot++;
        }

        // 循环跨层 BREAK / CONTINUE 标记槽：仅对实际存在对应跳转的循环分配
        var loops = Walk(mainBody).Concat(_emittedFunctions.SelectMany(f => Walk(program.Functions[f])))
            .OfType<BoundNode>().ToList();
        foreach (BoundNode loopNode in loops)
        {
            BoundLabel breakLabel = null!;
            BoundLabel contLabel = null!;
            BoundBlockStatement? body = null;
            if (loopNode is BoundForStatement f) { breakLabel = f.BreakLabel; contLabel = f.ContinueLabel; body = f.Body; }
            else if (loopNode is BoundWhileStatement w) { breakLabel = w.BreakLabel; contLabel = w.ContinueLabel; body = w.Body; }
            else if (loopNode is BoundUntilStatement u) { breakLabel = u.BreakLabel; contLabel = u.ContinueLabel; body = u.Body; }
            if (body == null)
                continue;

            List<BoundNode> contGotos = FindGotosToLabel(body, contLabel);
            List<BoundNode> breakGotosInNestedLoops = FindBreakGotosInNestedLoops(body, breakLabel);

            uint contFlag = contGotos.Count > 0 ? AllocOptionalSlot(ref slot, mainBody) : 0;
            uint breakFlag = breakGotosInNestedLoops.Count > 0 ? AllocOptionalSlot(ref slot, mainBody) : 0;
            if (contFlag != 0)
                _continueFlagSlots[contLabel] = contFlag;
            if (breakFlag != 0)
                _breakFlagSlots[breakLabel] = breakFlag;
        }

        // 剩余预算作为临时槽池（上限 16 个；语句结束时游标归零复用）
        int poolSize = Math.Min(16, Math.Max(0, EcxBytecodeGenerateOptions.MaxVariables - slot));
        _scratchSlots = Enumerable.Range(0, poolSize).Select(i => VarSpace + (uint)(slot + i)).ToList();
    }

    private uint AllocOptionalSlot(ref int slot, BoundNode where)
    {
        // 预留至少 4 个临时槽
        if (slot >= EcxBytecodeGenerateOptions.MaxVariables - 4)
        {
            Report(LocOf(where), $"ECX 变量槽位不足（上限 {EcxBytecodeGenerateOptions.MaxVariables}），无法分配跨层跳转标记");
            return 0;
        }
        return VarSpace + (uint)slot++;
    }

    private static List<BoundNode> FindGotosToLabel(BoundNode body, BoundLabel label) =>
        Walk(body).Where(n => (n is BoundGotoStatement g && g.Label == label) ||
                              (n is BoundConditionalGotoStatement cg && cg.Label == label)).ToList();

    private static List<BoundNode> FindBreakGotosInNestedLoops(BoundBlockStatement loopBody, BoundLabel breakLabel)
    {
        var result = new List<BoundNode>();
        foreach (BoundStmt s in loopBody.Statements)
        {
            if (s is BoundForStatement or BoundWhileStatement or BoundUntilStatement)
            {
                foreach (BoundNode g in FindGotosToLabel(s, breakLabel))
                    result.Add(g);
            }
            else
            {
                // 非循环语句块（如 IF 分支）：递归查找其中嵌套循环内对本循环 BREAK 的跳转
                result.AddRange(FindBreakGotosInNestedLoopsHelper(s, breakLabel));
            }
        }
        return result;
    }

    private static List<BoundNode> FindBreakGotosInNestedLoopsHelper(BoundNode node, BoundLabel breakLabel)
    {
        var result = new List<BoundNode>();
        if (node is BoundForStatement or BoundWhileStatement or BoundUntilStatement)
            return FindGotosToLabel(node, breakLabel);
        foreach (BoundNode child in ChildBoundNodes(node))
            result.AddRange(FindBreakGotosInNestedLoopsHelper(child, breakLabel));
        return result;
    }

    private static bool IsSupportedScalarType(ScriptType type) =>
        type == ScriptType.Int || type == ScriptType.Bool || type == ScriptType.Void;

    private bool IsFoldableConstant(VariableSymbol v) =>
        v.IsReadOnly && v.Value != null && !_loopVariables.Contains(v) && IsSupportedScalarType(v.Type);

    #endregion

    #region Expression emission

    private uint RentTemp()
    {
        if (_tempCursor >= _scratchSlots.Count)
        {
            throw new EcxBytecodeTempOverflowException(new TextLocation(_sourceText, new SourceSpan(0, 0)),
                $"ECX 表达式临时槽不足（可用 {_scratchSlots.Count} 个临时槽，用户变量过多）；请拆分复杂表达式或减少变量数");
        }
        uint slot = _scratchSlots[_tempCursor++];
        return slot;
    }

    private sealed class EcxBytecodeTempOverflowException(TextLocation location, string message) : Exception(message)
    {
        public TextLocation Location = location;
    }

    private void EmitExpr(BoundExpr expr, out uint operand)
    {
        operand = 0;

        if (expr.Type == ScriptType.String)
        {
            Report(LocOf(expr), "ECX 不支持字符串类型表达式（字符串仅允许出现在 PRINT 文本与 AMIIBO 常量标签中）");
            return;
        }

        if (expr is BoundVariableExpression bv)
        {
            if (IsFoldableConstant(bv.Variable) && bv.Variable.Value != null)
                operand = ImmOf(ToInt32(bv.Variable.Value));
            else if (_varSlots.TryGetValue(bv.Variable, out uint vaddr))
                operand = vaddr;
            else
                operand = 0;
            return;
        }

        if (expr.ConstantValue != null && IsLiteralValue(expr.ConstantValue))
        {
            operand = ImmOf(ToInt32(expr.ConstantValue));
            return;
        }

        switch (expr)
        {
            case BoundLiteralExpression:
                operand = 0;
                return;

            case BoundVariableExpression ve:
                if (IsFoldableConstant(ve.Variable) && ve.Variable.Value != null)
                    operand = ImmOf(ToInt32(ve.Variable.Value));
                else if (_varSlots.TryGetValue(ve.Variable, out uint addr))
                    operand = addr;
                else
                    operand = 0;
                return;

            case BoundConversionExpression conv:
                EmitExpr(conv.Expression, out operand);
                return;

            case BoundUnaryExpression un:
                {
                    EmitExpr(un.Operand, out uint op);
                    switch (un.Op.Kind)
                    {
                        case BoundUnaryOperatorKind.Subtraction:
                            operand = CalcBin(42, ImmOf(0), op);
                            return;
                        case BoundUnaryOperatorKind.LogicNot:
                        case BoundUnaryOperatorKind.BitwiseNot:
                            operand = CompareResult(46, op, ImmOf(0)); // x == 0
                            return;
                        default:
                            operand = op;
                            return;
                    }
                }

            case BoundBinaryExpression bin:
                {
                    switch (bin.Op.Kind)
                    {
                        case BoundBinaryOperatorKind.Addition:
                        case BoundBinaryOperatorKind.Subtraction:
                        case BoundBinaryOperatorKind.Multiplication:
                        case BoundBinaryOperatorKind.Division:
                        case BoundBinaryOperatorKind.Mod:
                        case BoundBinaryOperatorKind.RoundDiv:
                            {
                                byte cmd = bin.Op.Kind switch
                                {
                                    BoundBinaryOperatorKind.Addition => (byte)41,
                                    BoundBinaryOperatorKind.Subtraction => (byte)42,
                                    BoundBinaryOperatorKind.Multiplication => (byte)43,
                                    BoundBinaryOperatorKind.Mod => (byte)45,
                                    _ => (byte)44,
                                };
                                EmitExpr(bin.Left, out uint l);
                                EmitExpr(bin.Right, out uint r);
                                operand = CalcBin(cmd, l, r);
                                return;
                            }
                        case BoundBinaryOperatorKind.LogicalAnd:
                        case BoundBinaryOperatorKind.LogicalOr:
                            {
                                EmitExpr(bin.Left, out uint l);
                                EmitExpr(bin.Right, out uint r);
                                uint lb = CompareResult(47, l, ImmOf(0)); // l != 0 → 0/1
                                uint rb = CompareResult(47, r, ImmOf(0));
                                if (bin.Op.Kind == BoundBinaryOperatorKind.LogicalAnd)
                                    operand = CalcBin(43, lb, rb);
                                else
                                {
                                    uint sum = CalcBin(41, lb, rb);
                                    operand = CompareResult(48, sum, ImmOf(0)); // sum > 0
                                }
                                return;
                            }
                        case BoundBinaryOperatorKind.Equals:
                        case BoundBinaryOperatorKind.NotEquals:
                        case BoundBinaryOperatorKind.Less:
                        case BoundBinaryOperatorKind.LessOrEquals:
                        case BoundBinaryOperatorKind.Greater:
                        case BoundBinaryOperatorKind.GreaterOrEquals:
                            {
                                EmitExpr(bin.Left, out uint l);
                                EmitExpr(bin.Right, out uint r);
                                operand = CompareResult(CmpCmdOf(bin.Op.Kind), l, r);
                                return;
                            }
                        default:
                            Report(LocOf(expr), $"ECX 不支持运算符 {bin.Op.Kind}（位运算、移位或字符串运算在 ECX 中不可用）");
                            return;
                    }
                }

            case BoundCallExpression call:
                EmitCall(call, out operand);
                return;

            case BoundRuntimeValueExpression rv:
                Report(LocOf(expr), $"ECX 不支持运行时值 {rv.Name}");
                return;

            default:
                Report(LocOf(expr), $"ECX 不支持的表达式 {expr.GetType().Name}（识图/OCR、数组或字符串等能力不可烧录到 ECX）");
                return;
        }
    }

    private uint CalcBin(byte cmd, uint l, uint r)
    {
        uint dst = RentTemp();
        Emit(6, cmd, l, r);
        Emit(7, 40, dst, LeftTempAddr);
        return dst;
    }

    private uint CompareResult(byte cmpCmd, uint l, uint r)
    {
        uint dst = RentTemp();
        Emit(9, cmpCmd, l, r);
        Emit(7, 40, dst, 1);
        Emit(9, 57);
        Emit(7, 40, dst, 0);
        Emit(9, 54);
        return dst;
    }

    private uint ImmOf(int value)
    {
        uint u = unchecked((uint)value);
        if (!IsMemAddr(u))
            return u;
        // -132..-17 与 ECX 变量/常量地址空间重叠，须用算术指令物化为值
        uint dst = RentTemp();
        Emit(6, 42, 0, unchecked((uint)(-value)));
        Emit(7, 40, dst, LeftTempAddr);
        return dst;
    }

    private static bool IsMemAddr(uint w) => w is >= FirstMemAddr and <= LastVarAddr;

    private static bool IsLiteralValue(object v) => v is int or long or bool or short or byte or uint;

    private static int ToInt32(object v) => v switch
    {
        int i => i,
        long l => unchecked((int)l),
        bool b => b ? 1 : 0,
        short s => s,
        byte b => b,
        uint u => unchecked((int)u),
        _ => 0,
    };

    private static byte CmpCmdOf(BoundBinaryOperatorKind kind) => kind switch
    {
        BoundBinaryOperatorKind.Equals => 46,
        BoundBinaryOperatorKind.NotEquals => 47,
        BoundBinaryOperatorKind.Greater => 48,
        BoundBinaryOperatorKind.Less => 49,
        BoundBinaryOperatorKind.GreaterOrEquals => 50,
        BoundBinaryOperatorKind.LessOrEquals => 51,
        _ => 46,
    };

    private static byte InvertCmpCmd(byte cmd) => cmd switch
    {
        46 => 47,
        47 => 46,
        48 => 51,
        49 => 50,
        50 => 49,
        51 => 48,
        _ => 47,
    };

    #endregion

    #region Calls, PRINT, AMIIBO

    private void EmitCall(BoundCallExpression call, out uint operand)
    {
        operand = 0;
        FunctionSymbol fn = call.Function;
        if (BuiltinFunctions.IsBuiltin(fn))
        {
            EmitBuiltinCall(call, out operand);
            return;
        }
        if (!_functionIds.TryGetValue(fn, out uint funcId))
        {
            Report(LocOf(call), $"ECX 不支持的函数调用 {fn.Name}");
            return;
        }

        if (fn.Parameters.Length > 0 || fn.ReturnType != ScriptType.Void)
        {
            Report(LocOf(call), $"ECX 限制：函数 {fn.Name} 不能有参数和返回值");
            return;
        }
        Emit(5, 52, funcId); // CALL
    }

    private void EmitBuiltinCall(BoundCallExpression call, out uint operand)
    {
        operand = 0;
        FunctionSymbol fn = call.Function;
        if (fn.Name == "WAIT" || fn == BuiltinFunctions.Wait)
        {
            if (call.Arguments.Length > 0)
            {
                EmitExpr(call.Arguments[0], out uint dur);
                Emit(0, 0, dur, 0);
            }
            else
            {
                Emit(0, 0, 50, 0);
            }
            return;
        }
        if (fn.Name == "RAND" || fn == BuiltinFunctions.Rand)
        {
            if (call.Arguments.Length == 0)
            {
                Emit(67, 67, 0, 99); // 默认上限 100 → [0, 99]
            }
            else if (call.Arguments[0].ConstantValue != null)
            {
                int max = ToInt32(call.Arguments[0].ConstantValue!);
                if (max <= 1)
                {
                    operand = ImmOf(0);
                    return;
                }
                Emit(67, 67, 0, (uint)(max - 1)); // ECS RAND(max) ∈ [0, max) → ECX 闭区间 [0, max-1]
            }
            else
            {
                EmitExpr(call.Arguments[0], out uint maxOp);
                uint maxMinus1 = CalcBin(42, maxOp, ImmOf(1));
                Emit(67, 67, 0, maxMinus1);
            }
            uint dst = RentTemp();
            Emit(7, 40, dst, LeftTempAddr);
            operand = dst;
            return;
        }
        if (fn.Name == "AMIIBO" || fn == BuiltinFunctions.Amiibo)
        {
            EmitAmiibo(call);
            return;
        }
        if (fn.Name == "PRINT" || fn == BuiltinFunctions.Print)
        {
            EmitPrint(call);
            return;
        }
        if (fn.Name == "REBOOT" || fn == BuiltinFunctions.Reboot)
        {
            Emit(4, 68);
            return;
        }
        if (fn.Name == "TIME" || fn == BuiltinFunctions.Time)
        {
            // ECX 指令集没有时间查询；按 MCU 参考桩语义降级为常量 0
            operand = ImmOf(0);
            return;
        }
        if (fn.Name == "ALERT" || fn == BuiltinFunctions.Alert)
            return; // 桌面向导通知在 ECX/MCU 上为空操作
        if (fn.Name == "BEEP" || fn == BuiltinFunctions.Beep)
            return; // 桌面蜂鸣在 ECX/MCU 上为空操作
        if (IsFileOperationName(fn.Name))
        {
            Report(LocOf(call), $"ECX 限制：不支持文件操作函数 {fn.Name}（文件读写禁止烧录）");
            return;
        }
        Report(LocOf(call), $"ECX 不支持内置函数 {fn.Name}（支持：WAIT、RAND、AMIIBO、PRINT、REBOOT、TIME；ALERT、BEEP 为空操作；文件操作与识图、OCR 等命令禁止烧录）");
    }

    private void EmitAmiibo(BoundCallExpression call)
    {
        string tag = "";
        if (call.Arguments.Length > 0)
        {
            BoundExpr arg = call.Arguments[0];
            if (arg is BoundConversionExpression { Expression: BoundLiteralExpression { ConstantValue: string s } })
                tag = s;
            else if (arg is BoundLiteralExpression { ConstantValue: string s2 })
                tag = s2;
            else if (arg.ConstantValue != null && IsLiteralValue(arg.ConstantValue))
                tag = ToInt32(arg.ConstantValue).ToString();
            else
            {
                Report(LocOf(call), "ECX 的 AMIIBO 参数须为编译期常量（整数或字符串）");
                return;
            }
        }
        Emit(11, 53); // AMIIBO_LOAD
        List<uint> words = PackWords(Encoding.UTF8.GetBytes(tag));
        EmitWords(11, words);
    }

    private void EmitPrint(BoundCallExpression call)
    {
        var words = new List<uint>();
        int mark = _tempCursor;
        foreach (BoundExpr arg in call.Arguments)
            CollectPrintWords(arg, words);
        EmitPrintWords(words);
        _tempCursor = mark;
    }

    private void CollectPrintWords(BoundExpr expr, List<uint> words)
    {
        if (expr is BoundConversionExpression conv && conv.Type == ScriptType.String)
        {
            CollectPrintWords(conv.Expression, words);
            return;
        }
        if (expr is BoundLiteralExpression { ConstantValue: string s })
        {
            words.AddRange(PackWords(Encoding.UTF8.GetBytes(s)));
            return;
        }
        if (expr is BoundBinaryExpression bin && bin.Type == ScriptType.String)
        {
            CollectPrintWords(bin.Left, words);
            CollectPrintWords(bin.Right, words);
            return;
        }
        if (expr.Type == ScriptType.String)
        {
            Report(LocOf(expr), "ECX 的 PRINT 仅支持字符串字面量与整型表达式的拼接");
            return;
        }

        EmitExpr(expr, out uint op);
        // 将结果拷到独立临时槽，且在本条 PRINT 全部片段生成前保持存活（由 EmitPrint 统一回收游标）
        uint keep = RentTemp();
        Emit(7, 40, keep, op);
        words.Add(keep);
    }

    private void EmitPrintWords(List<uint> words)
    {
        if (words.Count == 0)
        {
            Emit(4, 64, 0, 0);
            return;
        }
        for (int i = 0; i < words.Count; i += 2)
        {
            uint w0 = words[i];
            uint w1 = i + 1 < words.Count ? words[i + 1] : 0;
            Emit(4, 64, w0, w1);
        }
        if (words.Count % 2 == 0)
            Emit(4, 64, 0, 0);
    }

    private void EmitWords(byte type, List<uint> words)
    {
        for (int i = 0; i < words.Count; i += 2)
        {
            uint l = words[i];
            uint r = i + 1 < words.Count ? words[i + 1] : 0;
            Emit(type, 59, l, r);
        }
        Emit(type, 59, 0, 0); // 显式 0 终止字，供 read_words / read_tag 跳过
    }

    private static List<uint> PackWords(byte[] utf8)
    {
        var result = new List<uint>();
        for (int i = 0; i < utf8.Length; i += 4)
        {
            uint w = 0;
            for (int j = 0; j < 4 && i + j < utf8.Length; ++j)
                w |= (uint)utf8[i + j] << (24 - j * 8);
            if (w != 0)
                result.Add(w);
        }
        return result;
    }

    #endregion

    #region Statement & control-flow emission

    private void EmitFunctionDefinitions(BoundProgram program)
    {
        foreach (FunctionSymbol fn in _emittedFunctions)
        {
            BoundBlockStatement body = program.Functions[fn];
            _tempCursor = 0;
            Emit(5, 53, _functionIds[fn], 0); // FUNC START
            bool terminated = EmitStatements(body.Statements, fn);
            _ = terminated;
            // 始终写出 FUNC END：既供 find_func_end 匹配跳过定义，又作为隐式 fall-through 返回（弹 FK_FCALL）
            Emit(5, 54, 0, 0);
        }
    }

    private bool EmitStatements(ImmutableArray<BoundStmt> statements, FunctionSymbol? function)
    {
        foreach (BoundStmt stmt in statements)
        {
            if (EmitStmt(stmt, function))
                return true;
        }
        return false;
    }

    private bool EmitStmt(BoundStmt stmt, FunctionSymbol? function)
    {
        int mark = _tempCursor;
        bool terminated = false;

        switch (stmt)
        {
            case BoundNop:
                break;

            case BoundVariableDeclaration vd:
                {
                    if (vd.Variable.Type == ScriptType.String)
                    {
                        Report(LocOf(vd), $"ECX 不支持字符串变量 ${vd.Variable.Name}");
                        break;
                    }
                    if (!_varSlots.TryGetValue(vd.Variable, out uint addr))
                        break;
                    EmitExpr(vd.Initializer, out uint valOp);
                    Emit(7, 40, addr, valOp);
                    break;
                }

            case BoundExprStatement es:
                {
                    EmitExpr(es.Expression, out _);
                    break;
                }

            case BoundReturnStatement ret:
                if (function == null)
                {
                    Emit(4, 55); // 主程序 RETURN → 停止脚本
                }
                else
                {
                    Emit(5, 56); // RETURN（弹 FK_FCALL 并返回 ret_pc）
                }
                terminated = true;
                break;

            case BoundIfStatement fi:
                EmitIf(fi, function);
                break;

            case BoundWhileStatement w:
                EmitWhileLike(w, w.Condition, isUntil: false, w.Body, w.BreakLabel, w.ContinueLabel, function);
                break;

            case BoundUntilStatement u:
                EmitWhileLike(u, u.Condition, isUntil: true, u.Body, u.BreakLabel, u.ContinueLabel, function);
                break;

            case BoundForStatement f:
                EmitFor(f, function);
                break;

            case BoundGotoStatement g:
                EmitGoto(g.Label, stmt);
                terminated = true;
                break;

            case BoundConditionalGotoStatement cg:
                EmitIfCondition(cg.Condition, invert: !cg.JumpIfTrue);
                EmitGoto(cg.Label, stmt);
                Emit(9, 54);
                break;

            case BoundKeyPressStatement kp:
                {
                    EmitExpr(kp.Duration, out uint dur);
                    if (TryMapButton(kp.Act, out byte cmd))
                        Emit(0, cmd, dur, 0);
                    else if (TryMapStickDirectionKey(kp.Act, out byte sCmd))
                        Emit(0, sCmd, dur, 0);
                    else
                        Report(LocOf(stmt), $"ECX 不支持的按键 {kp.Act}");
                    break;
                }

            case BoundKeyActStatement ka:
                {
                    if (TryMapButton(ka.Act, out byte cmd))
                        Emit(ka.Up ? (byte)2 : (byte)1, cmd);
                    else if (TryMapStickDirectionKey(ka.Act, out byte sCmd))
                        Emit(ka.Up ? (byte)2 : (byte)1, sCmd);
                    else
                        Report(LocOf(stmt), $"ECX 不支持的按键动作 {ka.Act}");
                    break;
                }

            case BoundStickPressStatement sp:
                {
                    // PSC LS=65 / RS=66：PRESS 指定 (x,y) → WAIT 时长 → RELEASE 回中 (2048,2048)
                    byte cmd = sp.Act == GamePadKey.RS ? (byte)66 : (byte)65;
                    EmitExpr(sp.Duration, out uint dur);
                    Emit(1, cmd, StickAxis12(sp.X), StickAxis12(sp.Y));
                    Emit(0, 0, dur, 0);
                    Emit(2, cmd, 2048, 2048);
                    break;
                }

            case BoundStickActStatement sa:
                {
                    // StickAct 为保持方向（直到下一次摇杆指令/RESET 改变）；X/Y 来自 Binder 的真实坐标，Degree 未回填不可用
                    byte cmd = sa.Act == GamePadKey.RS ? (byte)66 : (byte)65;
                    if (sa.X == 128 && sa.Y == 128)
                        Emit(2, cmd, 2048, 2048);
                    else
                        Emit(1, cmd, StickAxis12(sa.X), StickAxis12(sa.Y));
                    break;
                }

            case BoundIndexAssignStatement or BoundFieldAssignStatement:
                Report(LocOf(stmt), "ECX 不支持数组索引或结构体字段赋值");
                break;

            default:
                Report(LocOf(stmt), $"ECX 不支持的语句 {stmt.GetType().Name}");
                break;
        }

        _tempCursor = mark;
        return terminated;
    }

    private void EmitIf(BoundIfStatement fi, FunctionSymbol? function)
    {
        EmitIfCondition(fi.Condition, invert: false);
        EmitStatements(fi.Body.Statements, function);
        if (fi.ElseIfs.Length > 0 || fi.ElseBody != null)
        {
            Emit(9, 57); // ELSE
            if (fi.ElseIfs.Length > 0)
            {
                var tail = new BoundIfStatement(fi.Syntax, fi.ElseIfs[0].Condition, fi.ElseIfs[0].Body,
                    fi.ElseIfs.Skip(1).ToImmutableArray(), fi.ElseBody);
                EmitIf(tail, function);
            }
            else if (fi.ElseBody != null)
            {
                EmitStatements(fi.ElseBody.Statements, function);
            }
        }
        Emit(9, 54); // ENDIF
    }

    private void EmitIfCondition(BoundExpr cond, bool invert)
    {
        while (cond is BoundConversionExpression conv)
            cond = conv.Expression;

        if (cond is BoundBinaryExpression bin)
        {
            byte cmpCmd = bin.Op.Kind switch
            {
                BoundBinaryOperatorKind.Equals => (byte)46,
                BoundBinaryOperatorKind.NotEquals => (byte)47,
                BoundBinaryOperatorKind.Greater => (byte)48,
                BoundBinaryOperatorKind.Less => (byte)49,
                BoundBinaryOperatorKind.GreaterOrEquals => (byte)50,
                BoundBinaryOperatorKind.LessOrEquals => (byte)51,
                _ => (byte)0,
            };
            if (cmpCmd != 0)
            {
                int mark = _tempCursor;
                EmitExpr(bin.Left, out uint l);
                EmitExpr(bin.Right, out uint r);
                Emit(9, invert ? InvertCmpCmd(cmpCmd) : cmpCmd, l, r);
                _tempCursor = mark;
                return;
            }
        }

        int m = _tempCursor;
        EmitExpr(cond, out uint op);
        Emit(9, invert ? (byte)46 : (byte)47, op, ImmOf(0));
        _tempCursor = m;
    }

    private void EmitWhileLike(BoundStmt loopNode, BoundExpr condition, bool isUntil, BoundBlockStatement body,
        BoundLabel breakLabel, BoundLabel contLabel, FunctionSymbol? function)
    {
        _breakFlagSlots.TryGetValue(breakLabel, out uint preBreakFlag);
        if (preBreakFlag != 0)
            Emit(7, 40, preBreakFlag, 0);
        Emit(8, 53, 0, 0); // FOR 0（无限循环，条件不满足时 BREAK）

        _continueFlagSlots.TryGetValue(contLabel, out uint contFlag);
        if (contFlag != 0)
            Emit(7, 40, contFlag, 0);

        EmitIfCondition(condition, invert: !isUntil);
        Emit(8, 56); // BREAK（退出 FOR 并弹掉刚压入的 FK_IF）
        Emit(9, 54); // ENDIF

        EmitGuardedBody(body.Statements, breakLabel, contLabel, function);

        Emit(8, 54); // NEXT
        _ = loopNode;
    }

    private void EmitFor(BoundForStatement f, FunctionSymbol? function)
    {
        int mark = _tempCursor;
        bool infinite = f.Kind2 == ForKind.Infinite || f.LowerBound == null;
        bool hiddenVarUnused = f.Variable != null &&
                               !Walk(f.Body).OfType<BoundVariableExpression>().Any(v => v.Variable == f.Variable);

        // 跨层跳转标记在进入循环前清零，循环内改动不会被上次残留影响
        _breakFlagSlots.TryGetValue(f.BreakLabel, out uint preBreakFlag);
        if (preBreakFlag != 0)
            Emit(7, 40, preBreakFlag, 0);
        _continueFlagSlots.TryGetValue(f.ContinueLabel, out uint preContFlag);
        if (preContFlag != 0)
            Emit(7, 40, preContFlag, 0);

        if (infinite)
        {
            Emit(8, 53, 0, 0); // 原生无限循环 FOR 0
            EmitGuardedBody(f.Body.Statements, f.BreakLabel, f.ContinueLabel, function);
            Emit(8, 54);
            _tempCursor = mark;
            return;
        }

        // 无迭代变量或迭代变量未被引用时，直接使用 ECX 原生 FOR count 控制栈计数，不占变量槽
        if (f.Variable == null || hiddenVarUnused)
        {
            if (f.LowerBound.ConstantValue != null && f.UpperBound.ConstantValue != null)
            {
                int count = ToInt32(f.UpperBound.ConstantValue) - ToInt32(f.LowerBound.ConstantValue) + 1;
                if (count <= 0)
                {
                    _tempCursor = mark;
                    return;
                }
                Emit(8, 53, (uint)count, 0); // 原生 FOR count
                EmitGuardedBody(f.Body.Statements, f.BreakLabel, f.ContinueLabel, function);
                Emit(8, 54);
                _tempCursor = mark;
                return;
            }
        }

        uint varSlot = f.Variable != null && _varSlots.TryGetValue(f.Variable, out uint vs) ? vs : RentTemp();
        EmitExpr(f.LowerBound, out uint lowerOp);
        Emit(7, 40, varSlot, lowerOp);
        uint upperSlot = RentTemp();
        EmitExpr(f.UpperBound!, out uint upperOp);
        Emit(7, 40, upperSlot, upperOp);

        Emit(8, 53, 0, 0); // FOR 0（手动计数与上下界判断，支持动态上下界与 CONT/BREAK 守卫）
        if (preContFlag != 0)
            Emit(7, 40, preContFlag, 0); // body_pc 指向此处，每次回边清 continueFlag

        Emit(9, 48, varSlot, upperSlot); // IF var > upper
        Emit(8, 56); // BREAK
        Emit(9, 54); // ENDIF

        EmitGuardedBody(f.Body.Statements, f.BreakLabel, f.ContinueLabel, function);

        Emit(6, 41, varSlot, 1); // var = var + 1
        Emit(7, 40, varSlot, LeftTempAddr);
        Emit(8, 54); // NEXT
        _tempCursor = mark;
    }

    private void EmitGuardedBody(ImmutableArray<BoundStmt> stmts, BoundLabel breakLabel, BoundLabel contLabel, FunctionSymbol? function)
    {
        _openLoops.Add(new OpenLoop(breakLabel, contLabel,
            _breakFlagSlots.TryGetValue(breakLabel, out uint bf) ? bf : 0,
            _continueFlagSlots.TryGetValue(contLabel, out uint cf) ? cf : 0));
        try
        {
            // 跨层 BREAK 落回外层循环后：经外层 IF(breakFlag==0) 跳过剩余语句并落入尾部 NEXT，
            // NEXT 回边到 body_pc（即本方法开头）时在此命中 breakFlag!=0 检查并 BREAK 弹出本层 FK_FOR。
            uint topBreakFlag = _openLoops[^1].BreakFlagSlot;
            if (topBreakFlag != 0)
            {
                Emit(9, 47, topBreakFlag, 0); // IF breakFlag != 0
                Emit(8, 56);                       // BREAK（弹出 FK_IF 与 FK_FOR）
                Emit(9, 54);                       // ENDIF
            }
            EmitGuardedRange(stmts, 0, function);
        }
        finally
        {
            _openLoops.RemoveAt(_openLoops.Count - 1);
        }
    }

    private void EmitGuardedRange(IReadOnlyList<BoundStmt> stmts, int start, FunctionSymbol? function)
    {
        OpenLoop loop = _openLoops[^1];
        for (int i = start; i < stmts.Count; ++i)
        {
            EmitStmt(stmts[i], function);
            if (i + 1 >= stmts.Count)
                continue;

            bool mayBreak = loop.BreakFlagSlot != 0 && ContainsGotoTo(stmts[i], loop.BreakLabel);
            bool mayCont = loop.ContinueFlagSlot != 0 && ContainsGotoTo(stmts[i], loop.ContinueLabel);
            if (!mayBreak && !mayCont)
                continue;

            // 用 IF (flag == 0) 包裹后续剩余兄弟语句，实现跨 IF/内层循环的 CONTINUE/BREAK 跳过
            int guardCount = 0;
            if (mayBreak)
            {
                Emit(9, 46, loop.BreakFlagSlot, 0);
                guardCount++;
            }
            if (mayCont)
            {
                Emit(9, 46, loop.ContinueFlagSlot, 0);
                guardCount++;
            }
            EmitGuardedRange(stmts, i + 1, function);
            for (int g = 0; g < guardCount; ++g)
                Emit(9, 54);
            return;
        }
    }

    private void EmitGoto(BoundLabel target, BoundNode locNode)
    {
        if (_openLoops.Count == 0)
        {
            Report(LocOf(locNode), "BREAK/CONTINUE 不在循环体内");
            return;
        }

        OpenLoop innermost = _openLoops[^1];
        if (innermost.BreakLabel == target)
        {
            Emit(8, 56); // 原生 BREAK（自动弹掉 IF 等中间帧）
            return;
        }
        if (innermost.ContinueLabel == target)
        {
            // 置 continueFlag=1，后续兄弟语句由 EmitGuardedRange 跳过，正常落入循环尾 NEXT 执行自增与回边
            if (innermost.ContinueFlagSlot != 0)
                Emit(7, 40, innermost.ContinueFlagSlot, 1);
            return;
        }

        // 外层循环目标：置外层标记后 BREAK 出当前最内层循环，由外层循环守卫接管
        foreach (OpenLoop outer in _openLoops)
        {
            if (outer.BreakLabel == target)
            {
                if (outer.BreakFlagSlot != 0)
                    Emit(7, 40, outer.BreakFlagSlot, 1);
                Emit(8, 56); // 退出最内层循环（目标在最内层时不走此分支）
                return;
            }
            if (outer.ContinueLabel == target)
            {
                if (outer.ContinueFlagSlot != 0)
                    Emit(7, 40, outer.ContinueFlagSlot, 1);
                Emit(8, 56); // 退出内层循环，落到外层循环剩余代码的 IF(contFlag==0) 守卫中
                return;
            }
        }
        Report(LocOf(locNode), "无法解析的 BREAK/CONTINUE 跳转标签");
    }

    private static bool ContainsGotoTo(BoundNode node, BoundLabel label) =>
        Walk(node).Any(n => (n is BoundGotoStatement g && g.Label == label) ||
                            (n is BoundConditionalGotoStatement cg && cg.Label == label));

    #endregion

    private static readonly Lazy<HashSet<string>> VisionStdFunctionNames = new(() =>
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        using System.IO.Stream? stream = typeof(EcxBytecodeGenerator).Assembly.GetManifestResourceStream("lib/vision.ecs");
        if (stream == null)
            return names;
        using StreamReader reader = new(stream);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("FUNC ", StringComparison.Ordinal))
                continue;
            string rest = trimmed[5..].TrimStart();
            int paren = rest.IndexOf('(');
            if (paren > 0)
                names.Add(rest[..paren]);
        }
        return names;
    });

    private static readonly HashSet<string> FileOperationNames = new(StringComparer.Ordinal)
    {
        "FOPEN", "FREAD", "FWRITE", "FCLOSE", "FEOF", "FILE_EXISTS",
        "READFILE", "WRITEFILE", "APPENDFILE",
    };

    private static bool IsFileOperationName(string name) => FileOperationNames.Contains(name);

    private static bool TryGetUnresolvedVisionName(string message, out string name)
    {
        const string prefix = "找不到调用函数 ";
        int idx = message.IndexOf(prefix, StringComparison.Ordinal);
        if (idx >= 0)
        {
            string candidate = message[(idx + prefix.Length)..].Trim();
            if (VisionStdFunctionNames.Value.Contains(candidate))
            {
                name = candidate;
                return true;
            }
        }
        name = "";
        return false;
    }

    private static bool TryGetUnresolvedFileFunctionName(string message, out string name)
    {
        const string prefix = "找不到调用函数 ";
        int idx = message.IndexOf(prefix, StringComparison.Ordinal);
        if (idx >= 0)
        {
            string candidate = message[(idx + prefix.Length)..].Trim();
            if (IsFileOperationName(candidate))
            {
                name = candidate;
                return true;
            }
        }
        name = "";
        return false;
    }

    #region Misc helpers

    private void Emit(byte type, byte cmd, uint left = 0, uint right = 0) =>
        _code.Add(new EcxBytecodeInstruction(type, cmd, left, right));

    private TextLocation LocOf(BoundNode? node) => node switch
    {
        BoundStmt bs when bs.Syntax?.Syntax != null => bs.Syntax.Syntax.Location,
        BoundExpr be when be.Syntax?.Syntax != null => be.Syntax.Syntax.Location,
        _ => new TextLocation(_sourceText, new SourceSpan(0, 0)),
    };

    private void Report(TextLocation loc, string message) =>
        _diagnostics.Add(Diagnostic.Error(loc, message, DiagnosticCode));

    private static bool TryMapButton(GamePadKey key, out byte cmd)
    {
        cmd = key switch
        {
            GamePadKey.Y => 1,
            GamePadKey.X => 2,
            GamePadKey.B => 3,
            GamePadKey.A => 4,
            GamePadKey.R => 7,
            GamePadKey.ZR => 8,
            GamePadKey.MINUS => 9,
            GamePadKey.PLUS => 10,
            GamePadKey.RCLICK => 11,
            GamePadKey.LCLICK => 12,
            GamePadKey.HOME => 13,
            GamePadKey.CAPTURE => 14,
            GamePadKey.DOWN => 15,
            GamePadKey.TOP => 16, // ECS UP 方向键
            GamePadKey.RIGHT => 17,
            GamePadKey.LEFT => 18,
            GamePadKey.L => 21,
            GamePadKey.ZL => 22,
            _ => (byte)0,
        };
        return cmd != 0;
    }

    private static bool TryMapStickDirectionKey(GamePadKey key, out byte cmd)
    {
        cmd = key switch
        {
            GamePadKey.TOP_RIGHT => 24, // LS_UP_RIGHT
            GamePadKey.DOWN_RIGHT => 26, // LS_DOWN_RIGHT
            GamePadKey.DOWN_LEFT => 28, // LS_DOWN_LEFT
            GamePadKey.TOP_LEFT => 30, // LS_UP_LEFT
            _ => (byte)0,
        };
        return cmd != 0;
    }

    private static uint StickAxis12(byte value) => value switch
    {
        128 => 2048,
        > 128 => (uint)(2048 + (value - 128) * 2047 / 127),
        _ => (uint)(value * 2048 / 128),
    };

    #endregion
}