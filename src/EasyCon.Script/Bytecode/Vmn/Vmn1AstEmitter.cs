using EasyCon.Script.Syntax;
using EasyCon.Script.Text;
using EasyScript;
using System.Collections.Immutable;
using System.Reflection;

namespace EasyCon.Script.Bytecode.Vmn;

/// <summary>
/// Scalar AST → ECX lowering, line-for-line equivalent to nextgen/ecs-run/src/vmn.rs.
/// Both .NET and Rust emit ECX directly from their source AST with the same constant pool,
/// slot allocation, branch layout, dead-code elimination and stack-budget rules.
/// </summary>
internal sealed class Vmn1AstEmitter
{
    private const int XZero = 0, XRa = 1, XSp = 2, XT0 = 5, XT1 = 6, XT2 = 7, XS0 = 8, XA0 = 10;

    private const uint PadKeyTap = 0, PadKeyDown = 1, PadKeyUp = 2, PadWait = 3, PadStickTap = 4, PadStickSet = 5, PadStickReset = 6;
    private const uint PadRKeyTap = 0, PadRWait = 1, PadRStickTap = 2, PadRStickSet = 3;
    private const uint SysRand = 1, SysTime = 2, SysAmiibo = 4;

    private const int MaxSlots = 500, MaxBranchBytes = 4094, MaxJalBytes = (1 << 20) - 2;
    private const int DefaultKeyMs = 50, StackDepthBudget = 1024;

    private static readonly FieldInfo StickDirectionField =
        typeof(StickActionStmt).GetField("Direction", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly List<uint> code = [];
    private readonly Dictionary<string, int> labels = new(StringComparer.Ordinal);
    private int nextLabel;
    private readonly List<FuncFixup> fixups = [];
    private readonly List<uint> calls = [];

    private readonly Dictionary<string, int> slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> globalSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> consts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ushort> funcNames = new(StringComparer.Ordinal);
    private readonly List<FuncEntry> funcs = [];
    private readonly List<string> unitNames = [];

    private int numFixed, tempPtr, numSlots, nextGlobalSlot;
    private int?[] slotConsts = new int?[MaxSlots];
    private string? currentFunc;
    private readonly List<int> epilogueStarts = [];
    private readonly List<LoopContext> loops = [];

    private sealed record FuncUnit(string Name, ImmutableArray<ParameterSyntax> Params, ImmutableArray<Statement> Body);

    private sealed class FuncEntry
    {
        public string? Name;
        public ushort Arity;
        public List<uint> Code = new();
        public Dictionary<string, int> Labels = new(StringComparer.Ordinal);
        public List<FuncFixup> Fixups = new();
        public List<uint> Calls = new();
        public int NumSlots;
        public List<int> EpilogueStarts = new();
    }

    private enum FuncFixupKind { Branch, Jump, Call, Frame, InitSp }

    private sealed record FuncFixup(FuncFixupKind Kind, int At, string? Label, int Callee, int Argc, bool Restore);


    private sealed class LoopContext
    {
        public List<int> Breaks = new();
        public List<int> Continues = new();
    }

    private enum VBinOp { Add, Sub, Mul, Div, IntDiv, Rem, BitAnd, BitOr, Xor, Shl, Shr, Eq, Ne, Lt, Le, Gt, Ge, LogicAnd, LogicOr }

    public static byte[] Emit(SyntaxTree tree) => new Vmn1AstEmitter().Run(tree);

    private byte[] Run(SyntaxTree tree)
    {
        ImmutableArray<Statement> top = tree.Root.Members;
        GateStatements(top);

        List<FuncUnit> userFuncs = new();
        foreach (Statement st in top)
        {
            if (st is ConstantDeclStmt c)
            {
                if (TryConstEval(c.Expression, out int v))
                    consts[c.Constant.Tag] = v;
            }
            else if (st is FuncDeclBlock fd)
            {
                string name = fd.Declare.Identifier.Value;
                funcNames[name] = (ushort)(funcs.Count + 1); // slot 0 is entry; index assigned below
                userFuncs.Add(new FuncUnit(name, fd.Declare.Paramters, fd.Statements));
            }
        }
        // Reassign function indices sequentially matching Rust (funcs vector order of declarations).
        funcNames.Clear();
        for (int i = 0; i < userFuncs.Count; i++)
            funcNames[userFuncs[i].Name] = (ushort)(i + 1);

        List<(ImmutableArray<ParameterSyntax>? Params, ImmutableArray<Statement> Statements)> units = new()
        {
            (null, top)
        };
        foreach (FuncUnit f in userFuncs)
            units.Add((f.Params, f.Body));

        CollectAssigned(top);
        for (int i = 0; i < units.Count; i++)
        {
            BeginFunction(i == 0 ? null : userFuncs[i - 1].Name);
            if (i == 0)
            {
                EmitInitSp();
                EmitFrameSp(0, false);
                Emit(Sw(XS0, XSp, 0));
                Emit(Addi(XS0, XSp, 8));
                Block(units[i].Statements);
                Emit(Halt());
            }
            else
            {
                FuncUnit uf = userFuncs[i - 1];
                foreach (ParameterSyntax p in uf.Params)
                {
                    CheckType(p.Type, p.Identifier.Syntax.Location);
                    int k = AllocFixed();
                    slots[p.Identifier.Tag] = k;
                }
                List<string> locals = new();
                CollectNames(uf.Body, locals);
                foreach (string n in locals)
                {
                    if (!slots.ContainsKey(n) && !globalSlots.ContainsKey(n))
                    {
                        int k = AllocFixed();
                        slots[n] = k;
                    }
                }
                Emit(Sw(XS0, XSp, 0));
                Emit(Sw(XRa, XSp, 4));
                Emit(Addi(XS0, XSp, 8));
                Block(uf.Body);
                EmitEpilogue();
            }
            EndFunction(i == 0 ? (ushort)0 : (ushort)userFuncs[i - 1].Params.Length);
        }

        return Finish();
    }

    // ── Encoders (identical bit layout to Rust vmn.rs) ─────────────────────

    private static uint R(uint opcode, uint rd, uint f3, uint rs1, uint rs2, uint f7) =>
        (f7 << 25) | (rs2 << 20) | (rs1 << 15) | (f3 << 12) | (rd << 7) | opcode;

    private static uint I(uint opcode, uint rd, uint f3, uint rs1, int imm) =>
        (((uint)imm & 0xfff) << 20) | (rs1 << 15) | (f3 << 12) | (rd << 7) | opcode;

    private static uint S(uint opcode, uint f3, uint rs1, uint rs2, int imm)
    {
        uint u = (uint)imm;
        return (((u >> 5) & 0x7f) << 25) | (rs2 << 20) | (rs1 << 15) | (f3 << 12) | ((u & 0x1f) << 7) | opcode;
    }

    private static uint B(uint f3, uint rs1, uint rs2, int imm) =>
        S(0x63, f3, rs1, rs2, imm);

    private static uint J(uint rd, int imm) => (uint)imm << 20 | (rd << 7) | 0x6f;
    private static uint Addi(uint rd, uint rs1, int imm) => I(0x13, rd, 0, rs1, imm);
    private static uint Xori(uint rd, uint rs1, int imm) => I(0x13, rd, 4, rs1, imm);
    private static uint Lui(uint rd, int imm) => ((uint)imm & 0xfffff000) | (rd << 7) | 0x37;
    private static uint Lw(uint rd, uint rs1, int imm) => I(0x03, rd, 2, rs1, imm);
    private static uint Sw(uint rs, uint baseReg, int imm) => S(0x23, 2, baseReg, rs, imm);
    private static uint Rop(uint f3, uint rd, uint rs1, uint rs2, uint f7 = 0) => R(0x33, rd, f3, rs1, rs2, f7);
    private static uint Beq(uint rs1, uint rs2, int imm) => B(0, rs1, rs2, imm);
    private static uint Bne(uint rs1, uint rs2, int imm) => B(1, rs1, rs2, imm);
    private static uint Blt(uint rs1, uint rs2, int imm) => B(4, rs1, rs2, imm);
    private static uint Bge(uint rs1, uint rs2, int imm) => B(5, rs1, rs2, imm);
    private static uint Jal(uint rd, int imm) => J(rd, imm);
    private static uint Jalr(uint rd, uint rs1, int imm) => I(0x67, rd, 0, rs1, imm);
    private static uint Sys(uint num, uint rs1, uint rd) => I(0x2b, rd, 0, rs1, (int)num);
    private static uint Halt() => I(0x73, 0, 0, 0, 2);
    private static uint PadI(uint f3, uint rs1, int imm) => I(0x0b, 0, f3, rs1, imm);
    private static uint PadR(uint f3, uint rs1, uint rs2, uint rd) => R(0x0b, rd, f3, rs1, rs2, 0x7f);

    private static bool FitsI12(int imm) => imm >= -2048 && imm < 2048;
    private static bool FitsImm10(int ms) => ms >= 0 && ms % 10 == 0 && FitsI12(ms / 10);

    private static uint[] Li(uint rd, int imm)
    {
        if (FitsI12(imm))
            return [Addi(rd, XZero, imm)];
        int lo = imm & 0xfff;
        int hi = imm - lo;
        if (lo >= 0x800)
        {
            hi += 0x1000;
            lo -= 0x1000;
        }
        return [Lui(rd, hi), Addi(rd, rd, lo)];
    }

    private static void StickDirXy(int dir, out int x, out int y)
    {
        (x, y) = dir switch
        {
            0 => (128, 0),
            1 => (255, 0),
            2 => (255, 128),
            3 => (255, 255),
            4 => (128, 255),
            5 => (0, 255),
            6 => (0, 128),
            7 => (0, 0),
            _ => (128, 128),
        };
    }

    private static int Align8(int n) => (n + 7) & ~7;
    private static int FrameStep(int numSlots) => Align8(8 + 4 * numSlots);

    // ── Emitter state ────────────────────────────────────────────────────

    private void Emit(uint w) => code.Add(w);
    private int EmitN(uint w) { int at = code.Count; code.Add(w); return at; }

    private string NewLabel()
    {
        string l = "$L" + nextLabel;
        nextLabel++;
        return l;
    }

    private void LabelAt(string label) => labels[label] = code.Count;

    private void EmitInitSp()
    {
        int at = code.Count;
        code.Add(Addi(XSp, XZero, 0));
        code.Add(Addi(XSp, XSp, 0));
        fixups.Add(new FuncFixup(FuncFixupKind.InitSp, at, null, 0, 0, false));
    }

    private void EmitFrameSp(int callee, bool restore)
    {
        int at = code.Count;
        code.Add(Addi(XSp, XSp, 0));
        fixups.Add(new FuncFixup(FuncFixupKind.Frame, at, null, (ushort)callee, 0, restore));
    }

    private void EmitBranch(uint template, string label)
    {
        int at = code.Count;
        code.Add(template);
        fixups.Add(new FuncFixup(FuncFixupKind.Branch, at, label, 0, 0, false));
    }

    private int EmitJump(string label)
    {
        int at = code.Count;
        code.Add(Jal(XZero, 0));
        fixups.Add(new FuncFixup(FuncFixupKind.Jump, at, label, 0, 0, false));
        return at;
    }

    private void EmitCall(ushort func, int argc)
    {
        int at = code.Count;
        code.Add(Jal(XRa, 0));
        fixups.Add(new FuncFixup(FuncFixupKind.Call, at, null, func, argc, false));
        calls.Add(func);
    }

    private void BeginFunction(string? name)
    {
        code.Clear();
        labels.Clear();
        fixups.Clear();
        calls.Clear();
        slots.Clear();
        epilogueStarts.Clear();
        numFixed = 0;
        tempPtr = 0;
        numSlots = 0;
        loops.Clear();
        currentFunc = name;
        slotConsts = new int?[MaxSlots];
        foreach (string g in globalSlots.Keys)
        {
            // Global slots live in RAM outside the local s0 frame; no local slot allocated.
            _ = g;
        }
    }

    private void EndFunction(ushort arity)
    {
        funcs.Add(new FuncEntry
        {
            Name = currentFunc,
            Arity = arity,
            Code = new List<uint>(code),
            Labels = new Dictionary<string, int>(labels, StringComparer.Ordinal),
            Fixups = fixups.ToList(),
            Calls = calls.ToList(),
            NumSlots = numSlots,
            EpilogueStarts = new List<int>(epilogueStarts),
        });
    }

    private int AllocFixed()
    {
        if (numFixed >= MaxSlots)
            throw new Vmn1EncodingException($"ECX function exceeds {MaxSlots} local slots");
        int k = numFixed++;
        tempPtr = numFixed;
        numSlots = Math.Max(numSlots, numFixed);
        return k;
    }

    private int AllocTemp()
    {
        if (tempPtr >= MaxSlots)
            throw new Vmn1EncodingException($"ECX function exceeds {MaxSlots} local slots");
        int k = tempPtr++;
        numSlots = Math.Max(numSlots, tempPtr);
        return k;
    }

    private void ReleaseTemps() => tempPtr = numFixed;

    private void LoadSlot(uint r, int k) => Emit(Lw(r, XS0, 4 * k));
    private void LoadGlobal(uint r, int g) => Emit(Lw(r, XZero, 4 * g));
    private void StoreGlobal(int g, uint r) => Emit(Sw(r, XZero, 4 * g));

    private void StoreSlot(int k, uint r)
    {
        Emit(Sw(r, XS0, 4 * k));
        slotConsts[k] = null;
    }

    private bool IsSimpleVal(BaseExpr e)
    {
        if (TryConstEval(e, out _))
            return true;
        return e switch
        {
            VariableExpr v => slots.ContainsKey(v.Tag) || globalSlots.ContainsKey(v.Tag),
            ParenthesizedExpression pe => IsSimpleVal(pe.Expression),
            _ => false,
        };
    }

    private void EmitSimpleVal(BaseExpr e, uint reg)
    {
        if (TryConstEval(e, out int v))
        {
            foreach (uint w in Li(reg, v))
                Emit(w);
            return;
        }
        switch (e)
        {
            case VariableExpr ve when slots.TryGetValue(ve.Tag, out int k):
                LoadSlot(reg, k);
                return;
            case VariableExpr ve2 when globalSlots.TryGetValue(ve2.Tag, out int g):
                LoadGlobal(reg, g);
                return;
            case ParenthesizedExpression pe:
                EmitSimpleVal(pe.Expression, reg);
                return;
            default:
                throw new Vmn1EncodingException("not a simple value");
        }
    }

    private void EmitRegBin(VBinOp op, uint a, uint b, uint tmp)
    {
        switch (op)
        {
            case VBinOp.Add: Emit(Rop(0, a, a, b)); break;
            case VBinOp.Sub: Emit(Rop(0, a, a, b, 0x20)); break;
            case VBinOp.Mul: Emit(Rop(0, a, a, b, 1)); break;
            case VBinOp.Div: Emit(Rop(4, a, a, b, 1)); break;
            case VBinOp.IntDiv:
                Emit(Addi(tmp, XZero, 2));
                Emit(Rop(4, tmp, b, tmp, 1));
                Emit(Rop(0, a, a, tmp));
                Emit(Rop(4, a, a, b, 1));
                break;
            case VBinOp.Rem: Emit(Rop(6, a, a, b, 1)); break;
            case VBinOp.BitAnd: Emit(Rop(7, a, a, b)); break;
            case VBinOp.BitOr: Emit(Rop(6, a, a, b)); break;
            case VBinOp.Xor: Emit(Rop(4, a, a, b)); break;
            case VBinOp.Shl: Emit(Rop(1, a, a, b)); break;
            case VBinOp.Shr: Emit(Rop(5, a, a, b, 0x20)); break;
            case VBinOp.Eq:
                Emit(Rop(0, tmp, a, b, 0x20));
                Emit(Rop(3, a, XZero, tmp));
                Emit(Xori(a, a, 1));
                break;
            case VBinOp.Ne:
                Emit(Rop(0, tmp, a, b, 0x20));
                Emit(Rop(3, a, XZero, tmp));
                break;
            case VBinOp.Lt: Emit(Rop(2, a, a, b)); break;
            case VBinOp.Le:
                Emit(Rop(2, a, b, a));
                Emit(Xori(a, a, 1));
                break;
            case VBinOp.Gt: Emit(Rop(2, a, b, a)); break;
            case VBinOp.Ge:
                Emit(Rop(2, a, a, b));
                Emit(Xori(a, a, 1));
                break;
            default:
                throw new Vmn1EncodingException($"operator {op} is not supported by ECX");
        }
    }

    private bool TryEmitT0Expr(BaseExpr e)
    {
        if (IsSimpleVal(e))
        {
            EmitSimpleVal(e, XT0);
            return true;
        }
        if (e is UnaryExpression ue && IsSimpleVal(ue.Operand))
        {
            EmitSimpleVal(ue.Operand, XT0);
            switch (ue.Operator.Type)
            {
                case TokenType.SUB:
                    Emit(Rop(0, XT0, XZero, XT0, 0x20));
                    break;
                case TokenType.BitNot:
                    Emit(Xori(XT0, XT0, -1));
                    break;
                case TokenType.LogicNot:
                    Emit(Rop(3, XT0, XZero, XT0));
                    Emit(Xori(XT0, XT0, 1));
                    break;
                default:
                    throw new Vmn1EncodingException($"unary operator '{ue.Operator.Value}' is not supported by ECX");
            }
            return true;
        }
        if (e is BinaryExpression be && IsSimpleVal(be.ValueLeft) && IsSimpleVal(be.ValueRight)
            && BinaryToken(be.Operator.Type) is VBinOp bop && bop is not (VBinOp.LogicAnd or VBinOp.LogicOr))
        {
            EmitSimpleVal(be.ValueLeft, XT0);
            EmitSimpleVal(be.ValueRight, XT1);
            EmitRegBin(bop, XT0, XT1, XT2);
            return true;
        }
        return false;
    }

    private void EmitValueT0(BaseExpr e)
    {
        if (!TryEmitT0Expr(e))
        {
            int r = Expr(e);
            LoadSlot(XT0, r);
        }
    }

    private void LoadVarT0(string name)
    {
        if (slots.TryGetValue(name, out int k))
        {
            LoadSlot(XT0, k);
            return;
        }
        if (globalSlots.TryGetValue(name, out int g))
        {
            LoadGlobal(XT0, g);
            return;
        }
        throw new Vmn1EncodingException($"undefined variable '{name}'");
    }

    private void StoreT0Var(string name)
    {
        if (slots.TryGetValue(name, out int k))
        {
            StoreSlot(k, XT0);
            return;
        }
        if (globalSlots.TryGetValue(name, out int g))
        {
            StoreGlobal(g, XT0);
            return;
        }
        throw new Vmn1EncodingException($"undefined variable '{name}'");
    }

    private void EmitBranchFalse(BaseExpr cond, string label)
    {
        if (TryConstEval(cond, out int cv))
        {
            if (cv == 0)
                EmitJump(label);
            return;
        }
        if (cond is UnaryExpression ue && ue.Operator.Type == TokenType.LogicNot && IsSimpleVal(ue.Operand))
        {
            EmitSimpleVal(ue.Operand, XT0);
            EmitBranch(Bne(XT0, XZero, 0), label);
            return;
        }
        if (cond is BinaryExpression be && IsSimpleVal(be.ValueLeft) && IsSimpleVal(be.ValueRight)
            && BinaryToken(be.Operator.Type) is VBinOp bop)
        {
            uint word = bop switch
            {
                VBinOp.Eq => Bne(XT0, XT1, 0),
                VBinOp.Ne => Beq(XT0, XT1, 0),
                VBinOp.Lt => Bge(XT0, XT1, 0),
                VBinOp.Ge => Blt(XT0, XT1, 0),
                VBinOp.Gt => Bge(XT1, XT0, 0),
                VBinOp.Le => Blt(XT1, XT0, 0),
                _ => 0,
            };
            if (word != 0)
            {
                EmitSimpleVal(be.ValueLeft, XT0);
                EmitSimpleVal(be.ValueRight, XT1);
                EmitBranch(word, label);
                return;
            }
        }
        EmitValueT0(cond);
        EmitBranch(Beq(XT0, XZero, 0), label);
    }

    private void EmitWaitExpr(BaseExpr e)
    {
        if (TryConstEval(e, out int ms) && FitsImm10(ms))
        {
            Emit(PadI(PadWait, XZero, ms / 10));
            return;
        }
        EmitValueT0(e);
        Emit(PadR(PadRWait, XT0, XZero, XZero));
    }

    private int ConstSlot(int imm)
    {
        int k = AllocTemp();
        foreach (uint w in Li(XT0, imm))
            Emit(w);
        StoreSlot(k, XT0);
        slotConsts[k] = imm;
        return k;
    }

    private int ReadVar(string name)
    {
        if (slots.TryGetValue(name, out int k))
            return k;
        if (globalSlots.TryGetValue(name, out int g))
        {
            int t = AllocTemp();
            LoadGlobal(XT0, g);
            StoreSlot(t, XT0);
            return t;
        }
        throw new Vmn1EncodingException($"undefined variable '{name}'");
    }

    private void StoreVar(string name, int src)
    {
        if (slots.TryGetValue(name, out int k))
        {
            LoadSlot(XT0, src);
            StoreSlot(k, XT0);
            return;
        }
        if (globalSlots.TryGetValue(name, out int g))
        {
            LoadSlot(XT0, src);
            StoreGlobal(g, XT0);
            return;
        }
        throw new Vmn1EncodingException($"undefined variable '{name}'");
    }

    // ── Statement & expression gates ─────────────────────────────────────

    private static void GateStatements(IEnumerable<Statement> stmts)
    {
        foreach (Statement s in stmts)
            GateStmt(s);
    }

    private static void GateStmt(Statement st)
    {
        switch (st)
        {
            case EmptyStmt:
            case FuncDeclBlock:
            case KeyAct:
            case StickAct:
            case Continue:
                return;
            case ImportStmt:
                throw new Vmn1EncodingException("IMPORT is not supported by ECX standalone byte output");
            case StructStmt or StructDeclBlock or StructFieldStmt:
                throw new Vmn1EncodingException("STRUCT is not supported by ECX scalar subset");
            case ExternFuncStmt:
                throw new Vmn1EncodingException("EXTERN FUNC is not supported by ECX");
            case ConstantDeclStmt c:
                GateExpr(c.Expression);
                return;
            case AssignmentStmt a:
                CheckType(a.TypeClause, a.Syntax.Location);
                if (a.Target is not VariableExpr and not DiscardExpr)
                    throw new Vmn1EncodingException("assignment target must be a scalar variable");
                GateExpr(a.Expression);
                return;
            case IfBlock b:
                GateIfBranches(b);
                return;
            case WhileBlock w:
                GateExpr(w.Condition.Condition);
                GateStatements(w.Statements);
                return;
            case UntilBlock u:
                GateExpr(u.Condition.Condition);
                GateStatements(u.Statements);
                return;
            case ForBlock fb:
                if (fb.Condition is For_Static fs)
                    GateExpr(fs.Upper);
                else if (fb.Condition is For_Full ff)
                {
                    GateExpr(ff.Lower);
                    GateExpr(ff.Upper);
                }
                GateStatements(fb.Statements);
                return;
            case LoopCtrl lc:
                if (lc.Level > 1)
                    throw new Vmn1EncodingException("multi-level BREAK/CONTINUE is not supported by ECX");
                return;
            case ReturnStmt r:
                if (r.Expression != null)
                    GateExpr(r.Expression);
                return;
            case Wait wt:
                GateExpr(wt.Duration);
                return;
            case StickPress sp:
                if (sp.Duration != null)
                    GateExpr(sp.Duration);
                return;
            case KeyPress kp:
                GateExpr(kp.Duration);
                return;
            case CallStmt cs:
                GateCallLike(cs.Call);
                return;
            default:
                throw new Vmn1EncodingException($"statement '{st.GetType().Name}' is not supported by ECX scalar subset");
        }
    }

    private static void GateIfBranches(IfBlock block)
    {
        GateExpr(block.Condition.Condition);
        GateStatements(block.Statements.Where(s => s is not Else and not ElseIf));
        foreach (Statement s in block.Statements)
        {
            if (s is ElseIf ei)
                GateExpr(ei.Condition);
        }
    }

    private static void GateCallLike(CallExpression call)
    {
        if (call.Namespace != null)
            throw new Vmn1EncodingException("indirect or namespaced calls are not supported by ECX");
        string upper = call.Identifier.Value.ToUpperInvariant();
        if (upper is "PRINT" or "ALERT" or "BEEP")
            return;
        if (upper is "LEN" or "STRING" or "APPEND")
            throw new Vmn1EncodingException($"{upper} is not supported by ECX scalar subset");
        foreach (BaseExpr a in call.Arguments)
            GateExpr(a);
    }

    private static void GateExpr(BaseExpr e)
    {
        switch (e)
        {
            case LiteralExpr l:
                if (l.Value is int or bool)
                    return;
                if (l.Value is double or float)
                    throw new Vmn1EncodingException("floating point is not supported by ECX");
                throw new Vmn1EncodingException("strings are not supported by ECX");
            case VariableExpr or ConstVarExpr or DiscardExpr:
                return;
            case RuntimeValueExpr rv when rv.Name == "__TIME__":
                return;
            case RuntimeValueExpr rv:
                throw new Vmn1EncodingException($"runtime value '{rv.Name}' is not supported by ECX");
            case ImageLabelExpr:
                throw new Vmn1EncodingException("image labels are not supported by ECX");
            case ParenthesizedExpression pe:
                GateExpr(pe.Expression);
                return;
            case UnaryExpression ue:
                GateExpr(ue.Operand);
                return;
            case BinaryExpression be:
                if (be.Operator.Type == TokenType.IN)
                    throw new Vmn1EncodingException($"operator 'In' is not supported by ECX");
                GateExpr(be.ValueLeft);
                GateExpr(be.ValueRight);
                return;
            case CallExpression ce:
                if (ce.Namespace != null)
                    throw new Vmn1EncodingException("indirect or namespaced calls are not supported by ECX");
                string upper = ce.Identifier.Value.ToUpperInvariant();
                if (upper is not ("PRINT" or "ALERT" or "BEEP" or "RAND" or "TIME" or "LEN" or "STRING" or "APPEND" or "INT"))
                {
                    if (NSKeys.GetKey(ce.Identifier.Value.ToUpperInvariant()) != GamePadKey.None || IsStickName(ce.Identifier.Value))
                        throw new Vmn1EncodingException($"call form of '{ce.Identifier.Value}' is not supported by ECX");
                }
                foreach (BaseExpr a in ce.Arguments)
                    GateExpr(a);
                return;
            default:
                throw new Vmn1EncodingException($"composite or unsupported expression '{e.GetType().Name}' is outside the ECX scalar subset");
        }
    }

    private static bool IsStickName(string name) =>
        name.ToUpperInvariant() is "LS" or "RS" or "LSTICK" or "RSTICK";

    private static void CheckType(TypeClauseSyntax? type, TextLocation loc)
    {
        _ = loc;
        if (type == null)
            return;
        string t = type.Identifier.Value.ToUpperInvariant();
        if (type.IsArray || (t != "INT" && t != "BOOL"))
            throw new Vmn1EncodingException($"type '{type.TypeName}' is not supported by ECX (only INT/BOOL scalars)");
    }

    // ── Name / global collection ─────────────────────────────────────────

    private void CollectAssigned(IEnumerable<Statement> stmts)
    {
        void Note(string name)
        {
            if (!globalSlots.ContainsKey(name))
                globalSlots[name] = nextGlobalSlot++;
        }

        foreach (Statement s in stmts)
        {
            switch (s)
            {
                case AssignmentStmt a when a.Target is VariableExpr v:
                    Note(v.Tag);
                    break;
                case ForBlock fb when fb.Condition is For_Full ff:
                    Note(ff.RegIter.Tag);
                    CollectAssigned(fb.Statements);
                    break;
                case IfBlock ib:
                    CollectAssigned(GetBranch0Body(ib));
                    foreach (ElseIf ei in ib.Statements.OfType<ElseIf>())
                        CollectAssigned(GetBranchBody(ib, ei));
                    if (GetElseBody(ib) is { } elseBody)
                        CollectAssigned(elseBody);
                    break;
                case WhileBlock wb:
                    CollectAssigned(wb.Statements);
                    break;
                case UntilBlock ub:
                    CollectAssigned(ub.Statements);
                    break;
                case ForBlock fb2:
                    CollectAssigned(fb2.Statements);
                    break;
            }
        }
    }

    private static ImmutableArray<Statement> GetBranchBody(IfBlock block, Statement marker)
    {
        List<Statement> result = new();
        bool after = false;
        foreach (Statement s in block.Statements)
        {
            if (ReferenceEquals(s, marker))
            {
                after = true;
                continue;
            }
            if (after)
            {
                if (s is Else or ElseIf)
                    break;
                result.Add(s);
            }
        }
        return [.. result];
    }

    private static ImmutableArray<Statement> GetBranch0Body(IfBlock block)
    {
        List<Statement> result = new();
        foreach (Statement s in block.Statements)
        {
            if (s is Else or ElseIf)
                break;
            result.Add(s);
        }
        return [.. result];
    }

    private static ImmutableArray<Statement>? GetElseBody(IfBlock block)
    {
        int idx = -1;
        for (int i = 0; i < block.Statements.Length; i++)
        {
            if (block.Statements[i] is Else)
            {
                idx = i;
                break;
            }
        }
        if (idx < 0)
            return null;
        return [.. block.Statements.Skip(idx + 1)];
    }

    private static void CollectNames(IEnumerable<Statement> stmts, List<string> into)
    {
        HashSet<string> seen = new(into, StringComparer.Ordinal);
        void Add(string n)
        {
            if (seen.Add(n))
                into.Add(n);
        }

        void WalkExpr(BaseExpr? e)
        {
            switch (e)
            {
                case null:
                    break;
                case VariableExpr v:
                    Add(v.Tag);
                    break;
                case ParenthesizedExpression pe:
                    WalkExpr(pe.Expression);
                    break;
                case UnaryExpression ue:
                    WalkExpr(ue.Operand);
                    break;
                case BinaryExpression be:
                    WalkExpr(be.ValueLeft);
                    WalkExpr(be.ValueRight);
                    break;
                case CallExpression ce:
                    foreach (BaseExpr a in ce.Arguments)
                        WalkExpr(a);
                    break;
            }
        }

        void WalkStmts(IEnumerable<Statement> list)
        {
            foreach (Statement s in list)
            {
                switch (s)
                {
                    case AssignmentStmt a:
                        WalkExpr(a.Target);
                        WalkExpr(a.Expression);
                        break;
                    case ConstantDeclStmt c:
                        WalkExpr(c.Expression);
                        break;
                    case IfBlock ib:
                        WalkExpr(ib.Condition.Condition);
                        WalkStmts(ib.Statements.Where(x => x is not Else and not ElseIf));
                        foreach (ElseIf ei in ib.Statements.OfType<ElseIf>())
                        {
                            WalkExpr(ei.Condition);
                            WalkStmts(GetBranchBody(ib, ei));
                        }
                        if (GetElseBody(ib) is { } eb)
                            WalkStmts(eb);
                        break;
                    case WhileBlock wb:
                        WalkExpr(wb.Condition.Condition);
                        WalkStmts(wb.Statements);
                        break;
                    case UntilBlock ub:
                        WalkExpr(ub.Condition.Condition);
                        WalkStmts(ub.Statements);
                        break;
                    case ForBlock fb when fb.Condition is For_Full ff:
                        Add(ff.RegIter.Tag);
                        WalkExpr(ff.Lower);
                        WalkExpr(ff.Upper);
                        WalkStmts(fb.Statements);
                        break;
                    case ForBlock fb when fb.Condition is For_Static fs:
                        WalkExpr(fs.Upper);
                        WalkStmts(fb.Statements);
                        break;
                    case ForBlock fb:
                        WalkStmts(fb.Statements);
                        break;
                    case ReturnStmt r:
                        WalkExpr(r.Expression);
                        break;
                    case Wait wt:
                        WalkExpr(wt.Duration);
                        break;
                    case StickPress sp:
                        WalkExpr(sp.Duration);
                        break;
                    case KeyPress kp:
                        WalkExpr(kp.Duration);
                        break;
                    case CallStmt cs:
                        foreach (BaseExpr a in cs.Call.Arguments)
                            WalkExpr(a);
                        break;
                }
            }
        }

        WalkStmts(stmts);
    }

    // ── Constant folding (used only for const decls and parens/unary) ─────

    private bool TryConstEval(BaseExpr e, out int result)
    {
        switch (e)
        {
            case LiteralExpr lit:
                if (lit.Value is int i) { result = i; return true; }
                if (lit.Value is bool bv) { result = bv ? 1 : 0; return true; }
                break;
            case ConstVarExpr cv when cv.Tag == "__TIME__":
                break;
            case ConstVarExpr cv:
                if (consts.TryGetValue(cv.Tag, out int v)) { result = v; return true; }
                break;
            case ParenthesizedExpression pe:
                return TryConstEval(pe.Expression, out result);
            case UnaryExpression ue:
                if (TryConstEval(ue.Operand, out int uv) && ue.Operator.Type is TokenType.SUB or TokenType.BitNot or TokenType.LogicNot)
                {
                    result = ue.Operator.Type switch
                    {
                        TokenType.SUB => unchecked(-uv),
                        TokenType.BitNot => ~uv,
                        _ => uv == 0 ? 1 : 0,
                    };
                    return true;
                }
                break;
            case BinaryExpression be:
                if (TryConstEval(be.ValueLeft, out int lv) && TryConstEval(be.ValueRight, out int rv) && BinaryToken(be.Operator.Type) is VBinOp op)
                    return ConstFoldBin(op, lv, rv, out result);
                break;
        }
        result = 0;
        return false;
    }

    private static bool ConstFoldBin(VBinOp op, int a, int b, out int result)
    {
        try
        {
            unchecked
            {
                switch (op)
                {
                    case VBinOp.Add: result = a + b; return true;
                    case VBinOp.Sub: result = a - b; return true;
                    case VBinOp.Mul: result = a * b; return true;
                    case VBinOp.Div: if (b == 0) break; result = a == int.MinValue && b == -1 ? int.MinValue : a / b; return true;
                    case VBinOp.IntDiv: if (b == 0) break; int n = a + b / 2; result = n == int.MinValue && b == -1 ? int.MinValue : n / b; return true;
                    case VBinOp.Rem: if (b == 0) break; result = a % b; return true;
                    case VBinOp.BitAnd: result = a & b; return true;
                    case VBinOp.BitOr: result = a | b; return true;
                    case VBinOp.Xor: result = a ^ b; return true;
                    case VBinOp.Shl: result = a << (b & 31); return true;
                    case VBinOp.Shr: result = a >> (b & 31); return true;
                    case VBinOp.Eq: result = a == b ? 1 : 0; return true;
                    case VBinOp.Ne: result = a != b ? 1 : 0; return true;
                    case VBinOp.Lt: result = a < b ? 1 : 0; return true;
                    case VBinOp.Le: result = a <= b ? 1 : 0; return true;
                    case VBinOp.Gt: result = a > b ? 1 : 0; return true;
                    case VBinOp.Ge: result = a >= b ? 1 : 0; return true;
                    case VBinOp.LogicAnd: result = (a != 0 && b != 0) ? 1 : 0; return true;
                    case VBinOp.LogicOr: result = (a != 0 || b != 0) ? 1 : 0; return true;
                }
            }
        }
        catch (OverflowException)
        {
        }
        result = 0;
        return false;
    }

    private static VBinOp? BinaryToken(TokenType t) => t switch
    {
        TokenType.ADD => VBinOp.Add,
        TokenType.SUB => VBinOp.Sub,
        TokenType.MUL => VBinOp.Mul,
        TokenType.DIV => VBinOp.Div,
        TokenType.SlashI => VBinOp.IntDiv,
        TokenType.MOD => VBinOp.Rem,
        TokenType.BitAnd => VBinOp.BitAnd,
        TokenType.BitOr => VBinOp.BitOr,
        TokenType.XOR => VBinOp.Xor,
        TokenType.SHL => VBinOp.Shl,
        TokenType.SHR => VBinOp.Shr,
        TokenType.EQL => VBinOp.Eq,
        TokenType.NEQ => VBinOp.Ne,
        TokenType.LESS => VBinOp.Lt,
        TokenType.LEQ => VBinOp.Le,
        TokenType.GTR => VBinOp.Gt,
        TokenType.GEQ => VBinOp.Ge,
        TokenType.LogicAnd => VBinOp.LogicAnd,
        TokenType.LogicOr => VBinOp.LogicOr,
        _ => null,
    };

    private static VBinOp? AssignBin(TokenType t) => t switch
    {
        TokenType.ASSIGN => null,
        TokenType.ADD_ASSIGN => VBinOp.Add,
        TokenType.SUB_ASSIGN => VBinOp.Sub,
        TokenType.MUL_ASSIGN => VBinOp.Mul,
        TokenType.DIV_ASSIGN => VBinOp.Div,
        TokenType.SlashI_ASSIGN => VBinOp.IntDiv,
        TokenType.MOD_ASSIGN => VBinOp.Rem,
        TokenType.BitAnd_ASSIGN => VBinOp.BitAnd,
        TokenType.BitOr_ASSIGN => VBinOp.BitOr,
        TokenType.XOR_ASSIGN => VBinOp.Xor,
        TokenType.SHL_ASSIGN => VBinOp.Shl,
        TokenType.SHR_ASSIGN => VBinOp.Shr,
        _ => throw new Vmn1EncodingException($"assignment operator '{t}' is not supported by ECX"),
    };

    // ── Statements ───────────────────────────────────────────────────────

    private void Block(IEnumerable<Statement> stmts)
    {
        foreach (Statement s in stmts)
        {
            Stmt(s);
            ReleaseTemps();
        }
    }

    private void Stmt(Statement st)
    {
        switch (st)
        {
            case EmptyStmt or FuncDeclBlock or ConstantDeclStmt:
                return;
            case AssignmentStmt a:
                {
                    VBinOp? bin = AssignBin(a.AssignmentToken.Type);
                    if (a.Target is VariableExpr targetVar)
                    {
                        string name = targetVar.Tag;
                        if (bin is VBinOp bop)
                        {
                            if (IsSimpleVal(a.Expression))
                            {
                                LoadVarT0(name);
                                if (TryConstEval(a.Expression, out int ci)
                                    && (bop == VBinOp.Add && FitsI12(ci)
                                        || bop == VBinOp.Sub && ci != int.MinValue && FitsI12(-ci)))
                                {
                                    int imm = bop == VBinOp.Add ? ci : -ci;
                                    Emit(Addi(XT0, XT0, imm));
                                }
                                else
                                {
                                    EmitSimpleVal(a.Expression, XT1);
                                    EmitRegBin(bop, XT0, XT1, XT2);
                                }
                                StoreT0Var(name);
                                return;
                            }
                            int cv = Expr(a.Expression);
                            int cur = ReadVar(name);
                            int dst = AllocTemp();
                            EmitBinaryVal(bop, cur, cv, dst);
                            StoreVar(name, dst);
                            return;
                        }
                        EmitValueT0(a.Expression);
                        StoreT0Var(name);
                        return;
                    }
                    if (a.Target is DiscardExpr)
                    {
                        if (bin != null)
                            throw new Vmn1EncodingException("compound assignment to '_' target");
                        Expr(a.Expression);
                        return;
                    }
                    throw new Vmn1EncodingException("assignment target must be a scalar variable");
                }
            case IfBlock ib:
                {
                    List<(BaseExpr Cond, ImmutableArray<Statement> Body)> branches = new() { (ib.Condition.Condition, GetBranch0Body(ib)) };
                    foreach (Statement s in ib.Statements)
                    {
                        if (s is ElseIf ei)
                            branches.Add((ei.Condition, GetBranchBody(ib, ei)));
                    }
                    IfChain(branches, GetElseBody(ib));
                    return;
                }
            case WhileBlock wb:
                EmitWhile(wb.Condition.Condition, wb.Statements);
                return;
            case UntilBlock ub:
                EmitUntil(ub.Condition.Condition, ub.Statements);
                return;
            case ForBlock fb:
                EmitFor(fb.Condition, fb.Statements);
                return;
            case Break br:
                {
                    int at = EmitN(Jal(XZero, 0));
                    if (loops.Count > 0)
                        loops[^1].Breaks.Add(at);
                    _ = br;
                    return;
                }
            case Continue ct:
                {
                    int at = EmitN(Jal(XZero, 0));
                    if (loops.Count > 0)
                        loops[^1].Continues.Add(at);
                    _ = ct;
                    return;
                }
            case ReturnStmt r:
                if (r.Expression != null)
                {
                    int v = Expr(r.Expression);
                    if (currentFunc != null)
                        LoadSlot(XA0, v);
                }
                if (currentFunc != null)
                    EmitEpilogue();
                else
                    Emit(Halt());
                return;
            case Wait wt:
                EmitWaitExpr(wt.Duration);
                return;
            case StickPress sp:
                {
                    int lr = StickLr(sp);
                    int? dir = StickDirIndex(sp);
                    if (dir == null)
                        throw new Vmn1EncodingException("STICK RESET cannot take a duration");
                    int? constMs = sp.Duration == null
                        ? DefaultKeyMs
                        : TryConstEval(sp.Duration, out int sm) ? sm : null;
                    if (lr == 0 && constMs is int cms && FitsImm10(cms))
                    {
                        Emit(PadI(PadStickTap, (uint)dir.Value, cms / 10));
                        return;
                    }
                    if (lr == 0 && sp.Duration != null && IsSimpleVal(sp.Duration))
                    {
                        EmitSimpleVal(sp.Duration, XT1);
                        StickDirXy(dir.Value, out int sx, out int sy);
                        foreach (uint w in Li(XT0, (sx << 8) | sy))
                            Emit(w);
                        Emit(PadR(PadRStickTap, XT0, XT1, (uint)lr));
                        return;
                    }
                    int ms = sp.Duration != null ? Expr(sp.Duration) : ConstSlot(DefaultKeyMs);
                    EmitStickTap(lr, dir.Value, ms);
                    return;
                }
            case StickAct sa:
                {
                    int lr = StickLr(sa);
                    int? dir = StickDirIndex(sa);
                    if (dir == null)
                        Emit(PadI(PadStickReset, (uint)lr, 0));
                    else if (lr == 0)
                        Emit(PadI(PadStickSet, (uint)dir.Value, 0));
                    else
                        EmitStickSet(lr, dir.Value);
                    return;
                }
            case KeyPress kp:
                {
                    int codeVal = (int)kp.Key;
                    int? constMs = kp.Duration == null
                        ? DefaultKeyMs
                        : TryConstEval(kp.Duration, out int cm) ? cm : null;
                    if (codeVal <= 31 && constMs is int cms && FitsImm10(cms))
                    {
                        Emit(PadI(PadKeyTap, (uint)codeVal, cms / 10));
                        return;
                    }
                    if (codeVal <= 31 && kp.Duration != null && IsSimpleVal(kp.Duration))
                    {
                        EmitSimpleVal(kp.Duration, XT1);
                        foreach (uint w in Li(XT0, codeVal))
                            Emit(w);
                        Emit(PadR(PadRKeyTap, XT0, XT1, XZero));
                        return;
                    }
                    int ms = kp.Duration != null ? Expr(kp.Duration) : ConstSlot(DefaultKeyMs);
                    EmitKeyTap(codeVal, ms);
                    return;
                }
            case KeyAct ka:
                {
                    int codeVal = (int)ka.Key;
                    if (codeVal > 31)
                        throw new Vmn1EncodingException("key code out of range for KEY_DOWN/UP");
                    Emit(PadI(ka.Up ? PadKeyUp : PadKeyDown, (uint)codeVal, 0));
                    return;
                }
            case CallStmt cs:
                {
                    string upper = cs.Call.Identifier.Value.ToUpperInvariant();
                    if (cs.Call.Namespace == null && upper is "PRINT" or "ALERT" or "BEEP")
                        return;
                    if (cs.Call.Namespace == null && upper == "AMIIBO")
                    {
                        if (cs.Call.Arguments.Length != 1)
                            throw new Vmn1EncodingException("AMIIBO takes exactly one argument");
                        int a = Expr(cs.Call.Arguments[0]);
                        LoadSlot(XT0, a);
                        Emit(Sys(SysAmiibo, XT0, XZero));
                        return;
                    }
                    if (cs.Call.Namespace == null && upper == "WAIT" && cs.Call.Arguments.Length == 1)
                    {
                        if (TryConstEval(cs.Call.Arguments[0], out int cms) && FitsImm10(cms))
                        {
                            Emit(PadI(PadWait, XZero, cms / 10));
                            return;
                        }
                        EmitWaitExpr(cs.Call.Arguments[0]);
                        return;
                    }
                    if (cs.Call.Namespace != null)
                        throw new Vmn1EncodingException("namespaced calls are not supported by ECX");
                    CallExpr(cs.Call.Identifier.Value, cs.Call.Arguments, true);
                    return;
                }
            default:
                throw new Vmn1EncodingException($"statement '{st.GetType().Name}' is not supported by ECX");
        }
    }

    private void IfChain(List<(BaseExpr Cond, ImmutableArray<Statement> Body)> branches, ImmutableArray<Statement>? elseBody)
    {
        string end = NewLabel();
        for (int i = 0; i < branches.Count; i++)
        {
            (BaseExpr cond, ImmutableArray<Statement> body) = branches[i];
            string next = NewLabel();
            EmitBranchFalse(cond, next);
            Block(body);
            if (i + 1 < branches.Count || elseBody != null)
                EmitJump(end);
            LabelAt(next);
        }
        if (elseBody != null)
            Block(elseBody.Value);
        LabelAt(end);
    }

    private void EmitEpilogue()
    {
        epilogueStarts.Add(code.Count);
        Emit(Addi(XT0, XS0, -8));
        Emit(Lw(XRa, XT0, 4));
        Emit(Lw(XS0, XT0, 0));
        Emit(Addi(XSp, XT0, 0));
        Emit(Jalr(XZero, XRa, 0));
    }

    private static int StickLr(StickActionStmt s)
    {
        string k = s.Syntax.Value.ToUpperInvariant();
        if (k is "LS" or "LSTICK")
            return 0;
        if (k is "RS" or "RSTICK")
            return 1;
        throw new Vmn1EncodingException($"unknown stick '{s.Syntax.Value}'");
    }

    private static int? StickDirIndex(StickActionStmt s)
    {
        string dir = (string)StickDirectionField.GetValue(s)!;
        if (dir.Equals("RESET", StringComparison.OrdinalIgnoreCase))
            return null;
        return dir.ToUpperInvariant() switch
        {
            "UP" or "90" => 0,
            "UPRIGHT" or "45" => 1,
            "RIGHT" or "0" => 2,
            "DOWNRIGHT" or "315" => 3,
            "DOWN" or "270" => 4,
            "DOWNLEFT" or "225" => 5,
            "LEFT" or "180" => 6,
            "UPLEFT" or "135" => 7,
            _ => throw new Vmn1EncodingException($"unknown stick direction '{dir}'"),
        };
    }

    private void EmitWait(int msSlot)
    {
        int? imm = slotConsts[msSlot];
        if (imm is >= 0 && imm.Value % 10 == 0 && FitsI12(imm.Value / 10))
            Emit(PadI(PadWait, XZero, imm.Value / 10));
        else
        {
            LoadSlot(XT0, msSlot);
            Emit(PadR(PadRWait, XT0, XZero, XZero));
        }
    }

    private void EmitKeyTap(int codeVal, int msSlot)
    {
        int? imm = slotConsts[msSlot];
        if (codeVal <= 31 && imm is >= 0 && imm.Value % 10 == 0 && FitsI12(imm.Value / 10))
            Emit(PadI(PadKeyTap, (uint)codeVal, imm.Value / 10));
        else
        {
            foreach (uint w in Li(XT0, codeVal))
                Emit(w);
            LoadSlot(XT1, msSlot);
            Emit(PadR(PadRKeyTap, XT0, XT1, XZero));
        }
    }

    private void EmitStickSet(int lr, int dir)
    {
        StickDirXy(dir, out int x, out int y);
        int packed = (x << 8) | y;
        foreach (uint w in Li(XT0, packed))
            Emit(w);
        Emit(PadR(PadRStickSet, XT0, XZero, (uint)lr));
    }

    private void EmitStickTap(int lr, int dir, int msSlot)
    {
        int? imm = slotConsts[msSlot];
        if (lr == 0 && imm is >= 0 && imm.Value % 10 == 0 && FitsI12(imm.Value / 10))
            Emit(PadI(PadStickTap, (uint)dir, imm.Value / 10));
        else
        {
            StickDirXy(dir, out int x, out int y);
            foreach (uint w in Li(XT0, (x << 8) | y))
                Emit(w);
            LoadSlot(XT1, msSlot);
            Emit(PadR(PadRStickTap, XT0, XT1, (uint)lr));
        }
    }

    private void EmitBinaryVal(VBinOp op, int a, int b, int dst)
    {
        LoadSlot(XT0, a);
        LoadSlot(XT1, b);
        switch (op)
        {
            case VBinOp.Add: Emit(Rop(0, XT0, XT0, XT1)); break;
            case VBinOp.Sub: Emit(Rop(0, XT0, XT0, XT1, 0x20)); break;
            case VBinOp.Mul: Emit(Rop(0, XT0, XT0, XT1, 1)); break;
            case VBinOp.Div: Emit(Rop(4, XT0, XT0, XT1, 1)); break;
            case VBinOp.IntDiv:
                Emit(Addi(XT2, XZero, 2));
                Emit(Rop(4, XT2, XT1, XT2, 1));
                Emit(Rop(0, XT0, XT0, XT2));
                Emit(Rop(4, XT0, XT0, XT1, 1));
                break;
            case VBinOp.Rem: Emit(Rop(6, XT0, XT0, XT1, 1)); break;
            case VBinOp.BitAnd: Emit(Rop(7, XT0, XT0, XT1)); break;
            case VBinOp.BitOr: Emit(Rop(6, XT0, XT0, XT1)); break;
            case VBinOp.Xor: Emit(Rop(4, XT0, XT0, XT1)); break;
            case VBinOp.Shl: Emit(Rop(1, XT0, XT0, XT1)); break;
            case VBinOp.Shr: Emit(Rop(5, XT0, XT0, XT1, 0x20)); break;
            case VBinOp.Eq:
                Emit(Rop(0, XT2, XT0, XT1, 0x20));
                Emit(Rop(3, XT0, XZero, XT2));
                Emit(Xori(XT0, XT0, 1));
                break;
            case VBinOp.Ne:
                Emit(Rop(0, XT2, XT0, XT1, 0x20));
                Emit(Rop(3, XT0, XZero, XT2));
                break;
            case VBinOp.Lt: Emit(Rop(2, XT0, XT0, XT1)); break;
            case VBinOp.Le:
                Emit(Rop(2, XT0, XT1, XT0));
                Emit(Xori(XT0, XT0, 1));
                break;
            case VBinOp.Gt: Emit(Rop(2, XT0, XT1, XT0)); break;
            case VBinOp.Ge:
                Emit(Rop(2, XT0, XT0, XT1));
                Emit(Xori(XT0, XT0, 1));
                break;
            default:
                throw new Vmn1EncodingException($"operator {op} is not supported by ECX");
        }
        StoreSlot(dst, XT0);
    }

    private int ShortCircuit(bool isOr, BaseExpr left, BaseExpr right)
    {
        int dst = AllocTemp();
        int lhs = Expr(left);
        LoadSlot(XT0, lhs);
        string shortLabel = NewLabel();
        EmitBranch(isOr ? Bne(XT0, XZero, 0) : Beq(XT0, XZero, 0), shortLabel);
        int rhs = Expr(right);
        LoadSlot(XT0, rhs);
        Emit(Rop(3, XT0, XZero, XT0));
        StoreSlot(dst, XT0);
        string end = NewLabel();
        EmitJump(end);
        LabelAt(shortLabel);
        foreach (uint w in Li(XT0, isOr ? 1 : 0))
            Emit(w);
        StoreSlot(dst, XT0);
        LabelAt(end);
        return dst;
    }

    private int Expr(BaseExpr e)
    {
        switch (e)
        {
            case LiteralExpr l:
                if (l.Value is int i)
                    return ConstSlot(i);
                if (l.Value is bool b)
                    return ConstSlot(b ? 1 : 0);
                throw new Vmn1EncodingException("only integer and boolean literals are supported by ECX");
            case VariableExpr v:
                return ReadVar(v.Tag);
            case ConstVarExpr cv when cv.Tag == "__TIME__":
                return TimeExpr();
            case ConstVarExpr cv:
                if (!consts.TryGetValue(cv.Tag, out int cvv))
                    throw new Vmn1EncodingException($"unknown constant '{cv.Tag}'");
                return ConstSlot(cvv);
            case RuntimeValueExpr rv when rv.Name == "__TIME__":
                return TimeExpr();
            case RuntimeValueExpr rv:
                throw new Vmn1EncodingException($"runtime value '{rv.Name}' is not supported by ECX");
            case ParenthesizedExpression pe:
                if (TryConstEval(pe, out int foldedP))
                    return ConstSlot(foldedP);
                return Expr(pe.Expression);
            case UnaryExpression ue:
                {
                    if (TryConstEval(ue, out int foldedU))
                        return ConstSlot(foldedU);
                    int a = Expr(ue.Operand);
                    int dst = AllocTemp();
                    LoadSlot(XT0, a);
                    switch (ue.Operator.Type)
                    {
                        case TokenType.SUB:
                            Emit(Rop(0, XT0, XZero, XT0, 0x20));
                            break;
                        case TokenType.BitNot:
                            Emit(Xori(XT0, XT0, -1));
                            break;
                        case TokenType.LogicNot:
                            Emit(Rop(3, XT0, XZero, XT0));
                            Emit(Xori(XT0, XT0, 1));
                            break;
                        default:
                            throw new Vmn1EncodingException($"unary operator '{ue.Operator.Value}' is not supported by ECX");
                    }
                    StoreSlot(dst, XT0);
                    return dst;
                }
            case BinaryExpression be:
                {
                    VBinOp? op = BinaryToken(be.Operator.Type);
                    if (op == VBinOp.LogicAnd || op == VBinOp.LogicOr)
                        return ShortCircuit(op == VBinOp.LogicOr, be.ValueLeft, be.ValueRight);
                    if (op == null)
                        throw new Vmn1EncodingException($"operator '{be.Operator.Value}' is not supported by ECX");
                    int lhsVal = Expr(be.ValueLeft);
                    int rhsVal = Expr(be.ValueRight);
                    int dst = AllocTemp();
                    EmitBinaryVal(op.Value, lhsVal, rhsVal, dst);
                    return dst;
                }
            case CallExpression ce:
                {
                    if (ce.Namespace != null)
                        throw new Vmn1EncodingException("namespaced calls are not supported by ECX");
                    return CallExpr(ce.Identifier.Value, ce.Arguments, false);
                }
            default:
                throw new Vmn1EncodingException($"expression '{e.GetType().Name}' is not supported by ECX");
        }
    }

    private int TimeExpr()
    {
        int dst = AllocTemp();
        Emit(Sys(SysTime, XZero, XT0));
        StoreSlot(dst, XT0);
        return dst;
    }

    private int CallExpr(string name, ImmutableArray<BaseExpr> args, bool discardResult)
    {
        string upper = name.ToUpperInvariant();
        switch (upper)
        {
            case "PRINT" or "ALERT" or "BEEP":
                return ConstSlot(0);
            case "INT":
                if (args.Length != 1)
                    throw new Vmn1EncodingException("INT takes one argument");
                return Expr(args[0]);
            case "TIME":
                if (args.Length != 0)
                    throw new Vmn1EncodingException("TIME takes no arguments");
                return TimeExpr();
            case "RAND":
                {
                    int a;
                    if (args.Length == 0)
                        a = ConstSlot(100);
                    else if (args.Length == 1)
                        a = Expr(args[0]);
                    else
                        throw new Vmn1EncodingException("RAND takes at most one argument");
                    if (slotConsts[a] is < 0)
                        throw new Vmn1EncodingException("RAND upper bound must be non-negative");
                    int dst = AllocTemp();
                    LoadSlot(XT0, a);
                    Emit(Sys(SysRand, XT0, XT0));
                    StoreSlot(dst, XT0);
                    return dst;
                }
            case "WAIT":
                {
                    int? constMs = args.Length switch
                    {
                        0 => DefaultKeyMs,
                        1 => TryConstEval(args[0], out int wm) ? wm : null,
                        _ => throw new Vmn1EncodingException("WAIT takes at most one argument"),
                    };
                    if (constMs is int cms && FitsImm10(cms))
                    {
                        Emit(PadI(PadWait, XZero, cms / 10));
                    }
                    else
                    {
                        int a = args.Length == 0 ? ConstSlot(DefaultKeyMs) : Expr(args[0]);
                        EmitWait(a);
                    }
                    return ConstSlot(0);
                }
            case "AMIIBO":
                {
                    if (args.Length != 1)
                        throw new Vmn1EncodingException("AMIIBO takes one argument");
                    int a = Expr(args[0]);
                    LoadSlot(XT0, a);
                    Emit(Sys(SysAmiibo, XT0, XZero));
                    return ConstSlot(0);
                }
            case "LEN" or "STRING" or "APPEND":
                throw new Vmn1EncodingException($"{upper} is not supported by ECX scalar subset");
            default:
                {
                    if (!funcNames.TryGetValue(name, out ushort func))
                        throw new Vmn1EncodingException($"unknown function '{name}'");
                    return EmitCallRuntime(func, args, discardResult);
                }
        }
    }

    private int EmitCallRuntime(ushort func, ImmutableArray<BaseExpr> args, bool discardResult)
    {
        int baseSlot = tempPtr;
        for (int i = 0; i < args.Length; i++)
            AllocTemp();
        for (int i = 0; i < args.Length; i++)
        {
            int r = Expr(args[i]);
            LoadSlot(XT0, r);
            StoreSlot(baseSlot + i, XT0);
            slotConsts[baseSlot + i] = slotConsts[r];
        }
        int dst = discardResult ? 0 : AllocTemp();
        EmitFrameSp(func, false);
        for (int i = 0; i < args.Length; i++)
        {
            LoadSlot(XT0, baseSlot + i);
            Emit(Sw(XT0, XSp, 8 + 4 * i));
        }
        EmitCall(func, args.Length);
        EmitFrameSp(func, true);
        if (!discardResult)
            StoreSlot(dst, XA0);
        return dst;
    }

    private void EmitWhile(BaseExpr cond, ImmutableArray<Statement> body)
    {
        string start = NewLabel();
        LabelAt(start);
        string exit = NewLabel();
        EmitBranchFalse(cond, exit);
        loops.Add(new LoopContext());
        Block(body);
        LoopContext lp = loops[^1];
        loops.RemoveAt(loops.Count - 1);
        EmitJump(start);
        foreach (int b in lp.Breaks)
            AddJumpFixupAt(b, exit);
        foreach (int c2 in lp.Continues)
            AddJumpFixupAt(c2, start);
        LabelAt(exit);
    }

    private void EmitUntil(BaseExpr cond, ImmutableArray<Statement> body)
    {
        string start = NewLabel();
        LabelAt(start);
        loops.Add(new LoopContext());
        Block(body);
        LoopContext lp = loops[^1];
        loops.RemoveAt(loops.Count - 1);
        string condCheck = NewLabel();
        LabelAt(condCheck);
        EmitBranchFalse(cond, start);
        string exit = NewLabel();
        LabelAt(exit);
        foreach (int b in lp.Breaks)
            AddJumpFixupAt(b, exit);
        foreach (int c2 in lp.Continues)
            AddJumpFixupAt(c2, condCheck);
    }

    private void EmitFor(ForStmt fs, ImmutableArray<Statement> body)
    {
        if (fs is For_Infinite)
        {
            string startInf = NewLabel();
            LabelAt(startInf);
            loops.Add(new LoopContext());
            Block(body);
            LoopContext lpInf = loops[^1];
            loops.RemoveAt(loops.Count - 1);
            EmitJump(startInf);
            string exitInf = NewLabel();
            LabelAt(exitInf);
            foreach (int b in lpInf.Breaks)
                AddJumpFixupAt(b, exitInf);
            foreach (int c2 in lpInf.Continues)
                AddJumpFixupAt(c2, startInf);
            return;
        }

        if (fs is For_Static st)
        {
            int? constN = TryConstEval(st.Upper, out int cn) ? cn : null;
            if (constN is <= 0)
                return;
            if (constN == 1)
            {
                loops.Add(new LoopContext());
                Block(body);
                LoopContext lpOne = loops[^1];
                loops.RemoveAt(loops.Count - 1);
                string exitOne = NewLabel();
                LabelAt(exitOne);
                foreach (int b in lpOne.Breaks)
                    AddJumpFixupAt(b, exitOne);
                foreach (int c2 in lpOne.Continues)
                    AddJumpFixupAt(c2, exitOne);
                return;
            }

            int savedFixed = numFixed;
            bool registerCounter = false;
            int counterInit = 0;
            if (constN is int cVal)
            {
                counterInit = cVal;
                registerCounter = FitsI12(cVal) && IsSafeImmediatePadBody(body);
            }
            int cnt = -1;
            if (registerCounter)
            {
                // Immediate-PAD-only bodies never touch a temp register, so the
                // counter can stay in t0 instead of a frame slot.
                Emit(Addi(XT0, XZero, counterInit));
            }
            else
            {
                cnt = AllocFixed();
                if (constN is int cVal2)
                {
                    foreach (uint w in Li(XT0, cVal2))
                        Emit(w);
                }
                else
                {
                    EmitValueT0(st.Upper);
                }
                StoreSlot(cnt, XT0);
                ReleaseTemps();
            }
            string exit = NewLabel();
            if (constN == null)
                EmitBranch(Bge(XZero, XT0, 0), exit);
            string start = NewLabel();
            LabelAt(start);
            loops.Add(new LoopContext());
            Block(body);
            LoopContext lp = loops[^1];
            loops.RemoveAt(loops.Count - 1);
            string inc = NewLabel();
            LabelAt(inc);
            if (registerCounter)
            {
                Emit(Addi(XT0, XT0, -1));
            }
            else
            {
                LoadSlot(XT0, cnt);
                Emit(Addi(XT0, XT0, -1));
                StoreSlot(cnt, XT0);
            }
            EmitBranch(Bne(XT0, XZero, 0), start);
            LabelAt(exit);
            foreach (int b in lp.Breaks)
                AddJumpFixupAt(b, exit);
            foreach (int c2 in lp.Continues)
                AddJumpFixupAt(c2, inc);
            numFixed = savedFixed;
            tempPtr = numFixed;
            return;
        }

        if (fs is For_Full ff)
        {
            int savedFixed = numFixed;
            int hi = AllocFixed();
            int cnt = AllocFixed();
            if (TryConstEval(ff.Lower, out int fLo))
            {
                foreach (uint w in Li(XT0, fLo))
                    Emit(w);
            }
            else
            {
                int fr = Expr(ff.Lower);
                LoadSlot(XT0, fr);
            }
            StoreSlot(cnt, XT0);
            if (TryConstEval(ff.Upper, out int fHi))
            {
                foreach (uint w in Li(XT0, fHi))
                    Emit(w);
            }
            else
            {
                int tr = Expr(ff.Upper);
                LoadSlot(XT0, tr);
            }
            StoreSlot(hi, XT0);
            ReleaseTemps();
            string start = NewLabel();
            LabelAt(start);
            LoadSlot(XT0, cnt);
            LoadSlot(XT1, hi);
            string exit = NewLabel();
            EmitBranch(Blt(XT1, XT0, 0), exit);
            StoreVar(ff.RegIter.Tag, cnt);
            loops.Add(new LoopContext());
            Block(body);
            LoopContext lp = loops[^1];
            loops.RemoveAt(loops.Count - 1);
            string inc = NewLabel();
            LabelAt(inc);
            LoadSlot(XT0, cnt);
            Emit(Addi(XT0, XT0, 1));
            StoreSlot(cnt, XT0);
            EmitJump(start);
            foreach (int b in lp.Breaks)
                AddJumpFixupAt(b, exit);
            foreach (int c2 in lp.Continues)
                AddJumpFixupAt(c2, inc);
            LabelAt(exit);
            numFixed = savedFixed;
            tempPtr = numFixed;
            return;
        }

        throw new Vmn1EncodingException("unsupported FOR statement form");
    }

    private bool IsSafeImmediatePadBody(ImmutableArray<Statement> body)
    {
        foreach (Statement st in body)
        {
            switch (st)
            {
                case EmptyStmt:
                    break;
                case Wait wt when TryConstEval(wt.Duration, out int ms) && FitsImm10(ms):
                    break;
                case KeyPress kp when (int)kp.Key <= 31:
                    {
                        int? constMs = kp.Duration == null
                            ? DefaultKeyMs
                            : TryConstEval(kp.Duration, out int cms) ? cms : null;
                        if (constMs is not int keyMs || !FitsImm10(keyMs))
                            return false;
                        break;
                    }
                case KeyAct ka when (int)ka.Key <= 31:
                    break;
                case CallStmt cs when cs.Call.Namespace == null
                    && cs.Call.Identifier.Value.Equals("WAIT", StringComparison.OrdinalIgnoreCase)
                    && cs.Call.Arguments.Length == 1
                    && TryConstEval(cs.Call.Arguments[0], out int waitMs)
                    && FitsImm10(waitMs):
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private void AddJumpFixupAt(int at, string label)
    {
        fixups.Add(new FuncFixup(FuncFixupKind.Jump, at, label, 0, 0, false));
    }

    // ── DCE, stack budget, fixup resolution and serialization ────────────

    private byte[] Finish()
    {
        int lo = 1, hi = StackDepthBudget;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (CalcStackBytes(mid) <= 65535)
                lo = mid;
            else
                hi = mid - 1;
        }
        int stackBytes = CalcStackBytes(lo);
        int dataBytes = Align8(4 * globalSlots.Count);
        if (dataBytes > ushort.MaxValue)
            throw new Vmn1EncodingException("ECX globals exceed 64 KiB data budget");

        int ramBytes = dataBytes + stackBytes;
        bool[] simpleLeaf = new bool[funcs.Count];
        bool[] simpleEntry = new bool[funcs.Count];
        for (int i = 0; i < funcs.Count; i++)
        {
            simpleLeaf[i] = i != 0 && funcs[i].NumSlots == 0 && funcs[i].Calls.Count == 0;
            simpleEntry[i] = i == 0 && funcs[i].NumSlots == 0 && funcs[i].Calls.Count == 0;
        }

        List<HashSet<int>> extraStrip = new();
        for (int i = 0; i < funcs.Count; i++)
        {
            FuncEntry f = funcs[i];
            HashSet<int> strip = new();
            if (simpleEntry[i])
            {
                // No locals, temps or calls: entry never touches sp/s0.
                for (int k = 0; k < 5; k++)
                    strip.Add(k);
            }
            if (simpleLeaf[i])
            {
                strip.Add(0);
                strip.Add(1);
                strip.Add(2);
                foreach (int ep in f.EpilogueStarts)
                {
                    for (int k = 0; k < 4; k++)
                        strip.Add(ep + k);
                }
            }
            foreach (FuncFixup fx in f.Fixups)
            {
                if (fx.Kind == FuncFixupKind.Frame && simpleLeaf[fx.Callee])
                    strip.Add(fx.At);
                else if (fx.Kind == FuncFixupKind.InitSp && Li(XSp, ramBytes).Length == 1)
                    strip.Add(fx.At + 1);
            }
            extraStrip.Add(strip);
        }

        int[] bases = new int[funcs.Count];
        List<uint[]> dceCodes = new(funcs.Count);
        List<int[]> remaps = new(funcs.Count);
        int running = 0;
        for (int i = 0; i < funcs.Count; i++)
        {
            (uint[] dcode, int[] remap) = DceFunction(funcs[i], extraStrip[i]);
            bases[i] = running;
            dceCodes.Add(dcode);
            remaps.Add(remap);
            running += dcode.Length;
        }

        uint[] text = new uint[running];
        int pos = 0;
        for (int i = 0; i < funcs.Count; i++)
        {
            Array.Copy(dceCodes[i], 0, text, pos, dceCodes[i].Length);
            pos += dceCodes[i].Length;
        }

        for (int i = 0; i < funcs.Count; i++)
        {
            FuncEntry f = funcs[i];
            int baseIdx = bases[i];
            int[] remap = remaps[i];
            foreach (FuncFixup fx in f.Fixups)
            {
                int rawAt = fx.At < remap.Length ? remap[fx.At] : int.MaxValue;
                if (rawAt == int.MaxValue && fx.Kind is FuncFixupKind.Frame or FuncFixupKind.InitSp)
                    continue;
                int atLocal = rawAt;
                if (atLocal == int.MaxValue)
                    throw new Vmn1EncodingException("ECX fixup points at eliminated instruction");
                int at = baseIdx + atLocal;
                switch (fx.Kind)
                {
                    case FuncFixupKind.Branch:
                        {
                            if (fx.Label == null || !f.Labels.TryGetValue(fx.Label, out int lbl))
                                throw new Vmn1EncodingException("unresolved ECX branch label");
                            int target = baseIdx + ResolveRemap(remap, lbl, dceCodes[i].Length);
                            int delta = (target - at) * 4;
                            if (Math.Abs(delta) > MaxBranchBytes)
                                throw new Vmn1EncodingException("ECX branch offset out of range");
                            uint u = (uint)delta;
                            text[at] |= (((u >> 1) & 0xf) << 8) | (((u >> 11) & 1) << 7) | (((u >> 12) & 1) << 31) | (((u >> 5) & 0x3f) << 25);
                            break;
                        }
                    case FuncFixupKind.Jump:
                        {
                            if (fx.Label == null || !f.Labels.TryGetValue(fx.Label, out int lbl))
                                throw new Vmn1EncodingException("unresolved ECX jump label");
                            int target = baseIdx + ResolveRemap(remap, lbl, dceCodes[i].Length);
                            PatchJal(ref text[at], (target - at) * 4);
                            break;
                        }
                    case FuncFixupKind.Call:
                        {
                            int callee = fx.Callee;
                            if (callee < 0 || callee >= funcs.Count)
                                throw new Vmn1EncodingException("ECX call target out of range");
                            if (fx.Argc != funcs[callee].Arity)
                                throw new Vmn1EncodingException($"ECX call argument count mismatch: expected {funcs[callee].Arity}, got {fx.Argc}");
                            int target = bases[callee];
                            PatchJal(ref text[at], (target - at) * 4);
                            break;
                        }
                    case FuncFixupKind.Frame:
                        {
                            int frame = FrameStep(funcs[fx.Callee].NumSlots);
                            int imm = fx.Restore ? frame : -frame;
                            uint u = (uint)imm & 0xfff;
                            text[at] = (text[at] & ~(0xfffu << 20)) | (u << 20);
                            break;
                        }
                    case FuncFixupKind.InitSp:
                        {
                            uint[] words = Li(XSp, ramBytes);
                            text[at] = words[0];
                            if (words.Length > 1)
                                text[at + 1] = words[1];
                            break;
                        }
                }
            }
        }

        int textBytes = text.Length * 4;
        byte[] outBytes = new byte[8 + textBytes];
        WriteU16(outBytes, 0, (ushort)textBytes);
        WriteU16(outBytes, 2, (ushort)dataBytes);
        WriteU16(outBytes, 4, (ushort)stackBytes);
        WriteU16(outBytes, 6, 0);
        for (int i = 0; i < text.Length; i++)
        {
            BitConverter.GetBytes(text[i]).CopyTo(outBytes, 8 + i * 4);
        }
        return outBytes;
    }

    private static void PatchJal(ref uint word, int delta)
    {
        if (Math.Abs(delta) > MaxJalBytes || delta % 4 != 0)
            throw new Vmn1EncodingException("ECX jal offset out of range");
        uint u = (uint)delta;
        word = (word & ~(0xfffffu << 12))
            | (((u >> 20) & 1) << 31)
            | (((u >> 1) & 0x3ff) << 21)
            | (((u >> 11) & 1) << 20)
            | (((u >> 12) & 0xff) << 12);
    }

    private int CalcStackBytes(int depthCap)
    {
        int n = funcs.Count;
        int[] frames = funcs.Select(f => FrameStep(f.NumSlots)).ToArray();
        int best = Math.Max(frames.Length > 0 ? frames[0] : 0, 64);
        Dictionary<(int Func, int Depth), int> dist = new();
        Queue<(int Func, int Depth)> queue = new();
        dist[(0, 1)] = frames.Length > 0 ? frames[0] : 0;
        queue.Enqueue((0, 1));
        while (queue.Count > 0)
        {
            (int u, int depth) = queue.Dequeue();
            int bytes = dist[(u, depth)];
            best = Math.Max(best, bytes);
            if (depth >= depthCap)
                continue;
            foreach (uint cRaw in funcs[u].Calls)
            {
                int c = (int)cRaw;
                if (c < 0 || c >= n || c == 0)
                    continue;
                int nextBytes = bytes + frames[c];
                if (!dist.TryGetValue((c, depth + 1), out int prev) || nextBytes > prev)
                {
                    dist[(c, depth + 1)] = nextBytes;
                    queue.Enqueue((c, depth + 1));
                }
            }
        }
        return Align8(Math.Max(best, 64));
    }

    private static int ResolveRemap(int[] remap, int idx, int outLen)
    {
        int i = idx;
        while (i < remap.Length)
        {
            if (remap[i] != int.MaxValue)
                return remap[i];
            i++;
        }
        return outLen;
    }

    private static (uint[] Code, int[] Remap) DceFunction(FuncEntry f, HashSet<int> extraStrip)
    {
        int n = f.Code.Count;
        bool[] alive = new bool[n];
        for (int i = 0; i < n; i++)
            alive[i] = !extraStrip.Contains(i);
        foreach (int lblPos in f.Labels.Values)
        {
            if (lblPos < n && !extraStrip.Contains(lblPos))
                alive[lblPos] = true;
        }

        bool changed = true;
        while (changed)
        {
            changed = false;
            HashSet<uint> reads = new() { XA0 };
            for (int i = 0; i < n; i++)
            {
                if (!alive[i])
                    continue;
                uint w = f.Code[i];
                uint op = w & 0x7f;
                if (op == 0x63 || op == 0x67)
                {
                    reads.Add((w >> 15) & 0x1f);
                    reads.Add((w >> 20) & 0x1f);
                }
                else if (op is 0x03 or 0x13 or 0x33 or 0x37 or 0x23 or 0x0b or 0x2b or 0x73)
                {
                    reads.Add((w >> 15) & 0x1f);
                    if (op is 0x23 or 0x33 or 0x0b)
                        reads.Add((w >> 20) & 0x1f);
                }
            }
            for (int i = 0; i < n; i++)
            {
                if (!alive[i])
                    continue;
                uint w = f.Code[i];
                uint op = w & 0x7f;
                uint rd = (w >> 7) & 0x1f;
                if (op is 0x03 or 0x13 or 0x33 or 0x37 && rd != 0 && !reads.Contains(rd))
                {
                    alive[i] = false;
                    changed = true;
                }
            }
        }

        List<uint> outCode = new();
        int[] remap = new int[n];
        for (int i = 0; i < n; i++)
        {
            if (alive[i])
            {
                remap[i] = outCode.Count;
                outCode.Add(f.Code[i]);
            }
            else
            {
                remap[i] = int.MaxValue;
            }
        }
        return (outCode.ToArray(), remap);
    }

    private static void WriteU16(byte[] dst, int offset, ushort value)
    {
        dst[offset] = (byte)(value & 0xff);
        dst[offset + 1] = (byte)(value >> 8);
    }
}