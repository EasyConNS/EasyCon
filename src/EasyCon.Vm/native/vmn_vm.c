/*
 * vmn_vm.c - VMN1 interpreter core (docs/VMNext.md).
 *
 * C99, no malloc, no stdio, no host OS dependencies. Execution state is
 * provided by the caller in vmn_vm plus a caller-owned RAM buffer.
 */
#include "vmn_vm.h"

#include <string.h>

/* ---- bit helpers (all unsigned to avoid signed-overflow UB) ---- */

static uint32_t sext(uint32_t v, unsigned bits)
{
    uint32_t sign = 1u << (bits - 1u);
    return (v ^ sign) - sign;
}

static uint32_t ld_u16(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8);
}

static uint32_t ld_u32(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static void st_u16(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
}

static void st_u32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
    p[2] = (uint8_t)((v >> 16) & 0xFFu);
    p[3] = (uint8_t)((v >> 24) & 0xFFu);
}

static uint32_t sra32(uint32_t a, unsigned shamt)
{
    if (shamt == 0u) return a;
    uint32_t r = a >> shamt;
    if (a & 0x80000000u) r |= (0xFFFFFFFFu << (32u - shamt));
    return r;
}

static int32_t sdiv32(int32_t a, int32_t b)
{
    if (b == 0) return -1;                          /* RV32M */
    if (a == INT32_MIN && b == -1) return INT32_MIN; /* avoid UB */
    return a / b;
}

static int32_t srem32(int32_t a, int32_t b)
{
    if (b == 0) return a;                           /* RV32M */
    if (a == INT32_MIN && b == -1) return 0;        /* avoid UB */
    return a % b;
}

/* ---- image / state setup ---- */

int vmn_header_parse(const uint8_t *image, size_t image_len,
                     uint32_t *text_bytes, uint32_t *data_bytes,
                     uint32_t *stack_bytes, uint32_t *data_init_bytes)
{
    if (!image || image_len < 8u) return VMN_ERR_IMAGE;
    uint32_t tb = ld_u16(image + 0);
    uint32_t db = ld_u16(image + 2);
    uint32_t sb = ld_u16(image + 4);
    uint32_t ib = ld_u16(image + 6);
    if ((tb & 3u) != 0u || ib > db) return VMN_ERR_IMAGE;
    if ((db + sb) > 0xFFFFFFFFu || ((db + sb) & 7u) != 0u) return VMN_ERR_IMAGE;
    if (image_len - 8u < (size_t)tb || image_len - 8u - (size_t)tb < (size_t)ib)
        return VMN_ERR_IMAGE;
    if (text_bytes) *text_bytes = tb;
    if (data_bytes) *data_bytes = db;
    if (stack_bytes) *stack_bytes = sb;
    if (data_init_bytes) *data_init_bytes = ib;
    return VMN_OK;
}

uint32_t vmn_ram_size(const uint8_t *image, size_t image_len)
{
    uint32_t db = 0, sb = 0;
    if (vmn_header_parse(image, image_len, NULL, &db, &sb, NULL) != VMN_OK)
        return 0;
    return db + sb;
}

int vmn_init(vmn_vm *vm, const uint8_t *image, size_t image_len,
             uint8_t *ram, size_t ram_len, const vmn_host *host)
{
    if (!vm) return VMN_ERR_IMAGE;
    memset(vm, 0, sizeof(*vm));
    uint32_t tb, db, sb, ib;
    int rc = vmn_header_parse(image, image_len, &tb, &db, &sb, &ib);
    if (rc != VMN_OK) return rc;
    uint32_t ram_bytes = db + sb;
    if (!ram || ram_len < (size_t)ram_bytes) return VMN_ERR_IMAGE;

    vm->text_bytes = tb;
    vm->data_bytes = db;
    vm->stack_bytes = sb;
    vm->data_init_bytes = ib;
    vm->ram_bytes = ram_bytes;
    vm->text = image + 8;
    vm->data_init = image + 8 + tb;
    vm->ram = ram;
    vm->pc = 0;
    vm->sp = ram_bytes;
    vm->regs[2] = ram_bytes; /* x2 = sp per RISC-V ABI */
    vm->max_steps = 0;
    vm->error_pc = 0;
    if (host) vm->host = *host;

    memset(ram, 0, (size_t)ram_bytes);
    if (ib > 0) memcpy(ram, vm->data_init, (size_t)ib);
    return VMN_OK;
}

void vmn_set_max_steps(vmn_vm *vm, uint64_t max_steps)
{
    if (vm) vm->max_steps = max_steps;
}

const char *vmn_error_name(int rc)
{
    switch (rc)
    {
        case VMN_OK: return "OK";
        case VMN_ERR_IMAGE: return "IMAGE";
        case VMN_ERR_OPCODE: return "OPCODE";
        case VMN_ERR_PC: return "PC";
        case VMN_DONE: return "DONE";
        case VMN_ERR_MEM: return "MEM";
        case VMN_ERR_ALIGN: return "ALIGN";
        case VMN_ERR_REG: return "REG";
        case VMN_ERR_DIVZERO: return "DIVZERO";
        case VMN_ERR_STEPS: return "STEPS";
        case VMN_ERR_UNSUPPORTED: return "UNSUPPORTED";
        case VMN_ERR_ARG: return "ARG";
        case VMN_ERR_HOST: return "HOST";
        default: return "?";
    }
}

/* ---- execution helpers ---- */

static int fail(vmn_vm *vm, uint32_t pc, int rc)
{
    vm->error_pc = pc;
    return rc;
}

static int text_target_ok(const vmn_vm *vm, uint64_t target, uint32_t *out)
{
    if ((target & 3u) != 0u || target >= (uint64_t)vm->text_bytes) return 0;
    *out = (uint32_t)target;
    return 1;
}

static int mem_ok(const vmn_vm *vm, uint64_t addr, uint32_t size)
{
    return addr <= (uint64_t)vm->ram_bytes &&
           (uint64_t)size <= (uint64_t)vm->ram_bytes - addr;
}

/* Direction code 0..7 = HAT TOP..TOP_LEFT (NSKeys.GetXYFromDegree), 8 = center. */
static const uint8_t dir_x[9] = { 128, 255, 255, 255, 128, 0, 0, 0, 128 };
static const uint8_t dir_y[9] = {   0,   0, 128, 255, 255, 255, 128, 0, 128 };

static int pad_stick_code(uint32_t code, uint32_t *side, int32_t *x, int32_t *y)
{
    uint32_t lr = code >> 5;
    uint32_t dir = code & 0x1Fu;
    if (lr > 1u || dir > 8u) return 0;
    *side = lr;
    *x = (int32_t)dir_x[dir];
    *y = (int32_t)dir_y[dir];
    return 1;
}

int vmn_step(vmn_vm *vm)
{
    if (!vm) return VMN_ERR_IMAGE;
    uint32_t pc = vm->pc;
    if (vm->max_steps != 0 && vm->steps >= vm->max_steps)
        return fail(vm, pc, VMN_ERR_STEPS);
    if ((pc & 3u) != 0u || pc >= vm->text_bytes || vm->text_bytes - pc < 4u)
        return fail(vm, pc, VMN_ERR_PC);

    vm->sp = vm->regs[2]; /* keep mirror in sync with x2 */
    uint32_t ins = ld_u32(vm->text + pc);
    uint32_t opcode = ins & 0x7Fu;
    uint32_t rd = (ins >> 7) & 0x1Fu;
    uint32_t funct3 = (ins >> 12) & 0x7u;
    uint32_t rs1 = (ins >> 15) & 0x1Fu;
    uint32_t rs2 = (ins >> 20) & 0x1Fu;
    uint32_t funct7 = ins >> 25;
    uint32_t imm_i = sext(ins >> 20, 12u);
    uint64_t next_pc = (uint64_t)pc + 4u;

    /* Register field range is implied by the 5-bit encoding; keep an explicit
     * guard for MCU ports that might feed decoded operands from elsewhere. */
    if (rd >= VMN_REG_COUNT || rs1 >= VMN_REG_COUNT || rs2 >= VMN_REG_COUNT)
        return fail(vm, pc, VMN_ERR_REG);

    vm->steps++;

    switch (opcode)
    {
        case 0x03u: /* LOAD */
        {
            uint64_t addr = (uint64_t)((uint32_t)vm->regs[rs1] + imm_i);
            uint32_t size = 0;
            switch (funct3)
            {
                case 0u: case 4u: size = 1u; break; /* LB / LBU */
                case 1u: case 5u: size = 2u; break; /* LH / LHU */
                case 2u: size = 4u; break;          /* LW */
                default: return fail(vm, pc, VMN_ERR_OPCODE);
            }
            if ((addr & (uint64_t)(size - 1u)) != 0u)
                return fail(vm, pc, VMN_ERR_ALIGN);
            if (!mem_ok(vm, addr, size)) return fail(vm, pc, VMN_ERR_MEM);
            const uint8_t *p = vm->ram + addr;
            uint32_t val = 0;
            if (funct3 == 0u) val = sext((uint32_t)p[0], 8u);
            else if (funct3 == 1u) val = sext(ld_u16(p), 16u);
            else if (funct3 == 2u) val = ld_u32(p);
            else if (funct3 == 4u) val = (uint32_t)p[0];
            else val = ld_u16(p);
            if (rd != 0u) vm->regs[rd] = val;
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;
        }

        case 0x23u: /* STORE */
        {
            uint32_t imm_s = sext((((ins >> 25) & 0x7Fu) << 5) | ((ins >> 7) & 0x1Fu), 12u);
            uint64_t addr = (uint64_t)((uint32_t)vm->regs[rs1] + imm_s);
            uint32_t size = 0;
            switch (funct3)
            {
                case 0u: size = 1u; break; /* SB */
                case 1u: size = 2u; break; /* SH */
                case 2u: size = 4u; break; /* SW */
                default: return fail(vm, pc, VMN_ERR_OPCODE);
            }
            if ((addr & (uint64_t)(size - 1u)) != 0u)
                return fail(vm, pc, VMN_ERR_ALIGN);
            if (!mem_ok(vm, addr, size)) return fail(vm, pc, VMN_ERR_MEM);
            uint8_t *p = vm->ram + addr;
            uint32_t val = vm->regs[rs2];
            if (size == 1u) p[0] = (uint8_t)(val & 0xFFu);
            else if (size == 2u) st_u16(p, val);
            else st_u32(p, val);
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;
        }

        case 0x13u: /* OP-IMM */
        {
            uint32_t a = vm->regs[rs1];
            uint32_t b = imm_i;
            uint32_t val = 0;
            switch (funct3)
            {
                case 0u: val = a + b; break;                            /* ADDI */
                case 2u: val = (int32_t)a < (int32_t)b ? 1u : 0u; break;/* SLTI */
                case 3u: val = a < b ? 1u : 0u; break;                  /* SLTIU */
                case 4u: val = a ^ b; break;                            /* XORI */
                case 6u: val = a | b; break;                            /* ORI */
                case 7u: val = a & b; break;                            /* ANDI */
                case 1u:                                                /* SLLI */
                    if (funct7 != 0u) return fail(vm, pc, VMN_ERR_OPCODE);
                    val = a << rs2;
                    break;
                case 5u:                                                /* SRLI / SRAI */
                    if (funct7 == 0u) val = a >> rs2;
                    else if (funct7 == 0x20u) val = sra32(a, rs2);
                    else return fail(vm, pc, VMN_ERR_OPCODE);
                    break;
                default: return fail(vm, pc, VMN_ERR_OPCODE);
            }
            if (rd != 0u) vm->regs[rd] = val;
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;
        }

        case 0x33u: /* OP (RV32I + M) */
        {
            uint32_t a = vm->regs[rs1];
            uint32_t b = vm->regs[rs2];
            uint32_t val = 0;
            if (funct7 == 0x00u)
            {
                switch (funct3)
                {
                    case 0u: val = a + b; break;                        /* ADD */
                    case 1u: val = a << (b & 31u); break;               /* SLL */
                    case 2u: val = (int32_t)a < (int32_t)b ? 1u : 0u; break; /* SLT */
                    case 3u: val = a < b ? 1u : 0u; break;              /* SLTU */
                    case 4u: val = a ^ b; break;                        /* XOR */
                    case 5u: val = a >> (b & 31u); break;               /* SRL */
                    case 6u: val = a | b; break;                        /* OR */
                    case 7u: val = a & b; break;                        /* AND */
                    default: return fail(vm, pc, VMN_ERR_OPCODE);
                }
            }
            else if (funct7 == 0x20u)
            {
                if (funct3 == 0u) val = a - b;                          /* SUB */
                else if (funct3 == 5u) val = sra32(a, b & 31u);        /* SRA */
                else return fail(vm, pc, VMN_ERR_OPCODE);
            }
            else if (funct7 == 0x01u) /* M extension */
            {
                int64_t pp = 0;
                switch (funct3)
                {
                    case 0u: val = a * b; break; /* MUL (low 32 bits) */
                    case 1u: /* MULH */
                        pp = (int64_t)(int32_t)a * (int64_t)(int32_t)b;
                        val = (uint32_t)((uint64_t)pp >> 32);
                        break;
                    case 2u: /* MULHSU */
                        pp = (int64_t)(int32_t)a * (int64_t)(uint32_t)b;
                        val = (uint32_t)((uint64_t)pp >> 32);
                        break;
                    case 3u: /* MULU */
                        val = (uint32_t)(((uint64_t)a * (uint64_t)b) >> 32);
                        break;
                    case 4u: /* DIV */
                        val = (uint32_t)sdiv32((int32_t)a, (int32_t)b);
                        break;
                    case 5u: /* DIVU */
                        val = (b == 0u) ? 0xFFFFFFFFu : (a / b);
                        break;
                    case 6u: /* REM */
                        val = (uint32_t)srem32((int32_t)a, (int32_t)b);
                        break;
                    case 7u: /* REMU */
                        val = (b == 0u) ? a : (a % b);
                        break;
                    default: return fail(vm, pc, VMN_ERR_OPCODE);
                }
            }
            else return fail(vm, pc, VMN_ERR_OPCODE);

            if (rd != 0u) vm->regs[rd] = val;
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;
        }

        case 0x37u: /* LUI */
            if (rd != 0u) vm->regs[rd] = ins & 0xFFFFF000u;
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;

        case 0x17u: /* AUIPC */
            if (rd != 0u) vm->regs[rd] = (uint32_t)pc + (ins & 0xFFFFF000u);
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;

        case 0x63u: /* BRANCH */
        {
            uint32_t imm_b = sext((((ins >> 31) & 1u) << 12) |
                                 (((ins >> 7) & 1u) << 11) |
                                 (((ins >> 25) & 0x3Fu) << 5) |
                                 (((ins >> 8) & 0xFu) << 1), 13u);
            if ((imm_b & 3u) != 0u) return fail(vm, pc, VMN_ERR_PC);
            uint32_t a = vm->regs[rs1];
            uint32_t b = vm->regs[rs2];
            int taken = 0;
            switch (funct3)
            {
                case 0u: taken = (a == b); break;                       /* BEQ */
                case 1u: taken = (a != b); break;                       /* BNE */
                case 4u: taken = ((int32_t)a < (int32_t)b); break;      /* BLT */
                case 5u: taken = ((int32_t)a >= (int32_t)b); break;     /* BGE */
                case 6u: taken = (a < b); break;                        /* BLTU */
                case 7u: taken = (a >= b); break;                       /* BGEU */
                default: return fail(vm, pc, VMN_ERR_OPCODE);
            }
            if (taken)
            {
                uint32_t target = 0;
                if (!text_target_ok(vm, (uint64_t)((uint32_t)pc + imm_b), &target))
                    return fail(vm, pc, VMN_ERR_PC);
                vm->pc = target;
            }
            else vm->pc = (uint32_t)next_pc;
            return VMN_OK;
        }

        case 0x6Fu: /* JAL */
        {
            uint32_t imm_j = sext((((ins >> 31) & 1u) << 20) |
                                 (((ins >> 12) & 0xFFu) << 12) |
                                 (((ins >> 20) & 1u) << 11) |
                                 (((ins >> 21) & 0x3FFu) << 1), 21u);
            if ((imm_j & 3u) != 0u) return fail(vm, pc, VMN_ERR_PC);
            uint32_t target = 0;
            if (!text_target_ok(vm, (uint64_t)((uint32_t)pc + imm_j), &target))
                return fail(vm, pc, VMN_ERR_PC);
            if (rd != 0u) vm->regs[rd] = (uint32_t)next_pc;
            vm->pc = target;
            return VMN_OK;
        }

        case 0x67u: /* JALR (bit0 cleared; bit1 caught by fetch alignment check) */
        {
            if (funct3 != 0u) return fail(vm, pc, VMN_ERR_OPCODE);
            uint64_t target = (uint64_t)(((uint32_t)vm->regs[rs1] + imm_i) & ~1u);
            if (rd != 0u) vm->regs[rd] = (uint32_t)next_pc;
            vm->pc = (uint32_t)target;
            return VMN_OK;
        }

        case 0x73u: /* SYSTEM: only HALT = I(OpSystem,0,0,0,2) */
            if (ins != 0x00200073u) return fail(vm, pc, VMN_ERR_OPCODE);
            vm->pc = (uint32_t)next_pc;
            return VMN_DONE;

        case 0x0bu: /* CUSTOM-0 PAD */
        {
            if (funct7 == 0x7Fu) /* R-type PAD */
            {
                uint32_t a = vm->regs[rs1];
                uint32_t b = vm->regs[rs2];
                switch (funct3)
                {
                    case 0u: /* KEY_TAP_R: rs1=key, rs2=ms */
                        if ((int32_t)b < 0) return fail(vm, pc, VMN_ERR_ARG);
                        if (vm->host.key) vm->host.key(vm->host.ud, (uint8_t)a, (int32_t)b);
                        break;
                    case 1u: /* WAIT_R: rs1=ms */
                        if ((int32_t)a < 0) return fail(vm, pc, VMN_ERR_ARG);
                        if (vm->host.wait_ms) vm->host.wait_ms(vm->host.ud, (int32_t)a);
                        break;
                    case 2u: /* STICK_TAP_R: rd=side(0/1), rs1=(x<<8)|y, rs2=ms */
                    {
                        uint32_t side = rd;
                        if (side > 1u) return fail(vm, pc, VMN_ERR_ARG);
                        int32_t x = (int32_t)((a >> 8) & 0xFFu);
                        int32_t y = (int32_t)(a & 0xFFu);
                        if ((int32_t)b < 0) return fail(vm, pc, VMN_ERR_ARG);
                        if (vm->host.stick_click)
                            vm->host.stick_click(vm->host.ud, (uint8_t)side, x, y, (int32_t)b);
                        break;
                    }
                    case 3u: /* STICK_SET_R: rd=side(0/1), rs1=(x<<8)|y */
                    {
                        uint32_t side = rd;
                        if (side > 1u) return fail(vm, pc, VMN_ERR_ARG);
                        int32_t x = (int32_t)((a >> 8) & 0xFFu);
                        int32_t y = (int32_t)(a & 0xFFu);
                        if (vm->host.stick_set)
                            vm->host.stick_set(vm->host.ud, (uint8_t)side, x, y);
                        break;
                    }
                    default: return fail(vm, pc, VMN_ERR_OPCODE);
                }
            }
            else /* I-type PAD: rs1 is a 5-bit immediate, imm = 10ms units */
            {
                switch (funct3)
                {
                    case 0u: /* KEY_TAP */
                    case 3u: /* WAIT */
                    case 4u: /* STICK_TAP */
                        if (imm_i < 0) return fail(vm, pc, VMN_ERR_ARG);
                        break;
                    default: break;
                }
                switch (funct3)
                {
                    case 0u: /* KEY_TAP: rs1=key, imm=10ms units */
                        if (vm->host.key)
                            vm->host.key(vm->host.ud, (uint8_t)rs1, imm_i * 10);
                        break;
                    case 1u: /* KEY_DOWN */
                        if (vm->host.key_state)
                            vm->host.key_state(vm->host.ud, (uint8_t)rs1, 1);
                        break;
                    case 2u: /* KEY_UP */
                        if (vm->host.key_state)
                            vm->host.key_state(vm->host.ud, (uint8_t)rs1, 0);
                        break;
                    case 3u: /* WAIT: imm=10ms units */
                        if (vm->host.wait_ms)
                            vm->host.wait_ms(vm->host.ud, imm_i * 10);
                        break;
                    case 4u: /* STICK_TAP: rs1=(lr<<5)|direction, imm=10ms units */
                    {
                        uint32_t side = 0;
                        int32_t x = 0, y = 0;
                        if (!pad_stick_code(rs1, &side, &x, &y))
                            return fail(vm, pc, VMN_ERR_ARG);
                        if (vm->host.stick_click)
                            vm->host.stick_click(vm->host.ud, (uint8_t)side, x, y, imm_i * 10);
                        break;
                    }
                    case 5u: /* STICK_SET: rs1=(lr<<5)|direction */
                    {
                        uint32_t side = 0;
                        int32_t x = 0, y = 0;
                        if (!pad_stick_code(rs1, &side, &x, &y))
                            return fail(vm, pc, VMN_ERR_ARG);
                        if (vm->host.stick_set)
                            vm->host.stick_set(vm->host.ud, (uint8_t)side, x, y);
                        break;
                    }
                    case 6u: /* STICK_RESET: rs1=side (0=L,1=R), return stick to center */
                        if (rs1 > 1u) return fail(vm, pc, VMN_ERR_ARG);
                        if (vm->host.stick_set)
                            vm->host.stick_set(vm->host.ud, (uint8_t)rs1, 128, 128);
                        break;
                    default: return fail(vm, pc, VMN_ERR_OPCODE);
                }
            }
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;
        }

        case 0x2bu: /* CUSTOM-1 SYS: imm[31:20]=id, rs1=arg, rd=result */
        {
            uint32_t id = ins >> 20;
            switch (id)
            {
                case 1u: /* SYS_RAND: rs1=max, rd=[0,max) */
                {
                    uint32_t max = vm->regs[rs1];
                    uint32_t r = 0;
                    if (max != 0u)
                    {
                        r = vm->host.rand ? vm->host.rand(vm->host.ud, max) : 0u;
                        if (r >= max) return fail(vm, pc, VMN_ERR_HOST);
                    }
                    if (rd != 0u) vm->regs[rd] = r;
                    break;
                }
                case 2u: /* SYS_TIME: rd=elapsed ms */
                    if (rd != 0u)
                        vm->regs[rd] = vm->host.time_ms ? vm->host.time_ms(vm->host.ud) : 0u;
                    break;
                case 4u: /* SYS_AMIIBO: rs1=slot (no result register) */
                    if (vm->host.amiibo)
                        vm->host.amiibo(vm->host.ud, (int32_t)vm->regs[rs1]);
                    break;
                case 3u: /* SYS_IMG_SCORE (reserved) */
                case 5u: /* REBOOT (reserved) */
                case 6u: /* ARG (reserved) */
                case 7u: /* ENV (reserved) */
                    return fail(vm, pc, VMN_ERR_UNSUPPORTED);
                default:
                    return fail(vm, pc, VMN_ERR_OPCODE);
            }
            vm->pc = (uint32_t)next_pc;
            return VMN_OK;
        }

        default:
            return fail(vm, pc, VMN_ERR_OPCODE);
    }
}

int vmn_run(vmn_vm *vm)
{
    for (;;)
    {
        int rc = vmn_step(vm);
        if (rc != VMN_OK) return rc;
    }
}
