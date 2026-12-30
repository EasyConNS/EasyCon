namespace EasyCon.Script.Bytecode.Vmn;

/// <summary>VMN1 指令字段异常；投影器捕获后转为带函数/行号的诊断。</summary>
internal sealed class Vmn1EncodingException(string message) : Exception(message);

/// <summary>
/// VMN1 定长 4B 指令字编码器（docs/VMNext.md §3）：RV32I+M 主域与
/// CUSTOM-0 PAD / CUSTOM-1 SYS 扩展域。所有偏移与立即数在编码期严格校验。
/// </summary>
internal static class Vmn1Assembler
{
    public const int WordSize = 4;

    // 主操作码
    public const uint OpLoad = 0x03;
    public const uint OpOpImm = 0x13;
    public const uint OpOp = 0x33;
    public const uint OpStore = 0x23;
    public const uint OpLui = 0x37;
    public const uint OpAuipc = 0x17;
    public const uint OpBranch = 0x63;
    public const uint OpJal = 0x6f;
    public const uint OpJalr = 0x67;
    public const uint OpSystem = 0x73;
    public const uint OpPad = 0x0b;
    public const uint OpSys = 0x2b;

    // 寄存器号
    public const int Zero = 0;
    public const int Ra = 1;
    public const int Sp = 2;
    public const int T0 = 5;
    public const int T1 = 6;
    public const int T2 = 7;
    public const int S0 = 8;
    public const int A0 = 10;

    // funct3
    public const uint F3W = 2;
    public const uint F3Addi = 0;
    public const uint F3Slti = 2;
    public const uint F3Sltiu = 3;
    public const uint F3Xori = 4;
    public const uint F3Ori = 6;
    public const uint F3Andi = 7;
    public const uint F3Slli = 1;
    public const uint F3Srli = 5;
    public const uint F3Add = 0;
    public const uint F3Sll = 1;
    public const uint F3Slt = 2;
    public const uint F3Sltu = 3;
    public const uint F3Xor = 4;
    public const uint F3Srl = 5;
    public const uint F3Div = 4;
    public const uint F3Or = 6;
    public const uint F3And = 7;
    public const uint F3Beq = 0;
    public const uint F3Bne = 1;
    public const uint F3Blt = 4;
    public const uint F3Bge = 5;
    public const uint F3Bltu = 6;
    public const uint F3Bgeu = 7;

    // funct7
    public const uint F7Sub = 0x20;
    public const uint F7Sra = 0x20;
    public const uint F7MulDivRem = 0x01;

    // PAD I-type funct3
    public const uint PadKeyTap = 0;
    public const uint PadKeyDown = 1;
    public const uint PadKeyUp = 2;
    public const uint PadWait = 3;
    public const uint PadStickTap = 4;
    public const uint PadStickSet = 5;
    public const uint PadStickReset = 6;
    // PAD R-type funct7 + funct3
    public const uint PadRFunct7 = 0x7f;
    public const uint PadKeyTapR = 0;
    public const uint PadWaitR = 1;
    public const uint PadStickTapR = 2;
    public const uint PadStickSetR = 3;

    // SYS 编号
    public const int SysRand = 1;
    public const int SysTime = 2;
    public const int SysAmiibo = 4;

    public static uint R(uint opcode, uint funct3, uint funct7, int rd, int rs1, int rs2)
    {
        CheckReg(rd, nameof(rd));
        CheckReg(rs1, nameof(rs1));
        CheckReg(rs2, nameof(rs2));
        return (funct7 << 25) | ((uint)rs2 << 20) | ((uint)rs1 << 15) | (funct3 << 12) | ((uint)rd << 7) | opcode;
    }

    public static uint I(uint opcode, uint funct3, int rd, int rs1, int imm)
    {
        CheckReg(rd, nameof(rd));
        CheckReg(rs1, nameof(rs1));
        CheckSigned(imm, -2048, 2047, nameof(imm));
        return ((uint)imm & 0xfff) << 20 | ((uint)rs1 << 15) | (funct3 << 12) | ((uint)rd << 7) | opcode;
    }

    public static uint RawI(uint opcode, uint funct3, int rd, int rs1, uint imm20)
    {
        CheckReg(rd, nameof(rd));
        CheckReg(rs1, nameof(rs1));
        CheckRange(imm20, 0, 0xfff, nameof(imm20));
        return (imm20 << 20) | ((uint)rs1 << 15) | (funct3 << 12) | ((uint)rd << 7) | opcode;
    }

    public static uint S(uint opcode, uint funct3, int rs1, int rs2, int imm)
    {
        CheckReg(rs1, nameof(rs1));
        CheckReg(rs2, nameof(rs2));
        CheckSigned(imm, -2048, 2047, nameof(imm));
        uint u = (uint)imm & 0xfff;
        return ((u >> 5) << 25) | ((uint)rs2 << 20) | ((uint)rs1 << 15) | (funct3 << 12) | ((u & 0x1f) << 7) | opcode;
    }

    public static uint B(uint funct3, int rs1, int rs2, int delta)
    {
        CheckReg(rs1, nameof(rs1));
        CheckReg(rs2, nameof(rs2));
        if (delta < -4094 || delta > 4094 || (delta & 3) != 0)
            throw new Vmn1EncodingException($"分支偏移 {delta} 超出 B-type 范围（±4094 且须 4 字节对齐）");
        uint u = (uint)delta;
        uint imm12 = (u >> 12) & 1;
        uint imm10_5 = (u >> 5) & 0x3f;
        uint imm4_1 = (u >> 1) & 0xf;
        uint imm11 = (u >> 11) & 1;
        return (imm12 << 31) | (imm10_5 << 25) | ((uint)rs2 << 20) | ((uint)rs1 << 15)
            | (funct3 << 12) | (imm4_1 << 8) | (imm11 << 7) | OpBranch;
    }

    public static uint U(uint opcode, int rd, uint imm20)
    {
        CheckReg(rd, nameof(rd));
        CheckRange(imm20, 0, 0xfffff, nameof(imm20));
        return (imm20 << 12) | ((uint)rd << 7) | opcode;
    }

    public static uint J(int rd, int delta)
    {
        CheckReg(rd, nameof(rd));
        if (delta < -(1 << 20) || delta > (1 << 20) - 2 || (delta & 3) != 0)
            throw new Vmn1EncodingException($"JAL 偏移 {delta} 超出 J-type 范围（±1MiB 且须 4 字节对齐）");
        uint u = (uint)delta;
        uint imm20 = (u >> 20) & 1;
        uint imm10_1 = (u >> 1) & 0x3ff;
        uint imm11 = (u >> 11) & 1;
        uint imm19_12 = (u >> 12) & 0xff;
        return (imm20 << 31) | (imm10_1 << 21) | (imm11 << 20) | (imm19_12 << 12) | ((uint)rd << 7) | OpJal;
    }

    public static uint Lw(int rd, int rs1, int imm) => I(OpLoad, F3W, rd, rs1, imm);
    public static uint Sw(int rs2, int rs1, int imm) => S(OpStore, F3W, rs1, rs2, imm);
    public static uint Addi(int rd, int rs1, int imm) => I(OpOpImm, F3Addi, rd, rs1, imm);
    public static uint Slti(int rd, int rs1, int imm) => I(OpOpImm, F3Slti, rd, rs1, imm);
    public static uint Sltiu(int rd, int rs1, int imm) => I(OpOpImm, F3Sltiu, rd, rs1, imm);
    public static uint Xori(int rd, int rs1, int imm) => I(OpOpImm, F3Xori, rd, rs1, imm);
    public static uint Ori(int rd, int rs1, int imm) => I(OpOpImm, F3Ori, rd, rs1, imm);
    public static uint Andi(int rd, int rs1, int imm) => I(OpOpImm, F3Andi, rd, rs1, imm);
    public static uint Slli(int rd, int rs1, int shamt) => I(OpOpImm, F3Slli, rd, rs1, shamt & 31);
    public static uint Srli(int rd, int rs1, int shamt) => I(OpOpImm, F3Srli, rd, rs1, shamt & 31);
    public static uint Srai(int rd, int rs1, int shamt) => RawI(OpOpImm, F3Srli, rd, rs1, 0x400u | ((uint)shamt & 31));

    public static uint OpR(uint funct3, uint funct7, int rd, int rs1, int rs2) => R(OpOp, funct3, funct7, rd, rs1, rs2);
    public static uint Add(int rd, int rs1, int rs2) => OpR(F3Add, 0, rd, rs1, rs2);
    public static uint Sub(int rd, int rs1, int rs2) => OpR(F3Add, F7Sub, rd, rs1, rs2);
    public static uint Mul(int rd, int rs1, int rs2) => OpR(F3Add, F7MulDivRem, rd, rs1, rs2);
    public static uint Div(int rd, int rs1, int rs2) => OpR(F3Div, F7MulDivRem, rd, rs1, rs2);
    public static uint Rem(int rd, int rs1, int rs2) => OpR(6, F7MulDivRem, rd, rs1, rs2);
    public static uint Sll(int rd, int rs1, int rs2) => OpR(F3Sll, 0, rd, rs1, rs2);
    public static uint Slt(int rd, int rs1, int rs2) => OpR(F3Slt, 0, rd, rs1, rs2);
    public static uint Sltu(int rd, int rs1, int rs2) => OpR(F3Sltu, 0, rd, rs1, rs2);
    public static uint Xor(int rd, int rs1, int rs2) => OpR(F3Xor, 0, rd, rs1, rs2);
    public static uint Srl(int rd, int rs1, int rs2) => OpR(F3Srl, 0, rd, rs1, rs2);
    public static uint Sra(int rd, int rs1, int rs2) => OpR(F3Srl, F7Sub, rd, rs1, rs2);
    public static uint Or(int rd, int rs1, int rs2) => OpR(F3Or, 0, rd, rs1, rs2);
    public static uint And(int rd, int rs1, int rs2) => OpR(F3And, 0, rd, rs1, rs2);

    public static uint Beq(int rs1, int rs2, int delta) => B(F3Beq, rs1, rs2, delta);
    public static uint Bne(int rs1, int rs2, int delta) => B(F3Bne, rs1, rs2, delta);
    public static uint Blt(int rs1, int rs2, int delta) => B(F3Blt, rs1, rs2, delta);
    public static uint Bge(int rs1, int rs2, int delta) => B(F3Bge, rs1, rs2, delta);
    public static uint Bltu(int rs1, int rs2, int delta) => B(F3Bltu, rs1, rs2, delta);
    public static uint Bgeu(int rs1, int rs2, int delta) => B(F3Bgeu, rs1, rs2, delta);

    public static uint Lui(int rd, uint imm20) => U(OpLui, rd, imm20);
    public static uint Jal(int rd, int delta) => J(rd, delta);
    public static uint Jalr(int rd, int rs1, int imm) => I(OpJalr, 0, rd, rs1, imm);

    /// <summary>停机指令：I(OpSystem, 0, 0, 0, 2) = 0x00200073。</summary>
    public const uint Halt = 0x00200073u;

    public static uint PadI(uint funct3, int keyOrUnit, int imm) => I(OpPad, funct3, Zero, keyOrUnit, imm);
    public static uint PadR(uint funct3, int rs1, int rs2, int rd = Zero) => R(OpPad, funct3, PadRFunct7, rd, rs1, rs2);
    public static uint Sys(int number, int rs1, int rd) => RawI(OpSys, 0, rd, rs1, (uint)number);

    /// <summary>把 32 位常量装入 rd；超过单条 ADDI 范围时使用 LUI+ADDI（必要时两条）。</summary>
    public static void LoadConst(List<uint> code, int rd, int value)
    {
        uint v = unchecked((uint)value);
        int hi = (int)((v + 0x800u) >> 12);
        int lo = (int)(v - ((uint)hi << 12));
        if (hi == 0)
        {
            code.Add(Addi(rd, Zero, lo));
            return;
        }
        code.Add(Lui(rd, (uint)hi & 0xfffffu));
        if (lo != 0)
            code.Add(Addi(rd, rd, lo));
    }

    static void CheckReg(int reg, string name)
    {
        if (reg < 0 || reg > 31)
            throw new Vmn1EncodingException($"{name}={reg} 超出 32 个通用寄存器范围");
    }

    static void CheckSigned(int value, int min, int max, string name)
    {
        if (value < min || value > max)
            throw new Vmn1EncodingException($"{name}={value} 超出有符号立即数范围 [{min}, {max}]");
    }

    static void CheckRange(uint value, uint min, uint max, string name)
    {
        if (value < min || value > max)
            throw new Vmn1EncodingException($"{name}={value} 超出无符号立即数范围 [{min}, {max}]");
    }
}