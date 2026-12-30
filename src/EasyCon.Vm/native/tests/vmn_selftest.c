/*
 * vmn_selftest.c - standalone VMN1 C self-tests.
 *
 * Builds small VMN1 images by hand (docs/VMNext.md encodings) and asserts
 * interpreter results, host event traces, and strict error checks.
 *   ./vmn_selftest              run all assertions (exit 0 on success)
 *   ./vmn_selftest --emit PATH   write one CLI smoke image to PATH
 */
#include "../vmn_vm.h"

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ---- instruction encoders ---- */

enum
{
    O_LOAD = 0x03u, O_OPIMM = 0x13u, O_OP = 0x33u, O_STORE = 0x23u,
    O_LUI = 0x37u, O_AUIPC = 0x17u, O_BR = 0x63u, O_JAL = 0x6Fu,
    O_JALR = 0x67u, O_SYSTEM = 0x73u, O_PAD = 0x0Bu, O_SYS = 0x2Bu
};

static uint32_t r_type(uint32_t f7, uint32_t rs2, uint32_t rs1,
                       uint32_t f3, uint32_t rd, uint32_t op)
{
    return (f7 << 25) | (rs2 << 20) | (rs1 << 15) | (f3 << 12) | (rd << 7) | op;
}

static uint32_t i_type(int32_t imm, uint32_t rs1, uint32_t f3, uint32_t rd, uint32_t op)
{
    return (((uint32_t)imm & 0xFFFu) << 20) | (rs1 << 15) | (f3 << 12) | (rd << 7) | op;
}

static uint32_t s_type(int32_t imm, uint32_t rs2, uint32_t rs1, uint32_t f3, uint32_t op)
{
    uint32_t u = (uint32_t)imm;
    return (((u >> 5) & 0x7Fu) << 25) | (rs2 << 20) | (rs1 << 15) |
           (f3 << 12) | ((u & 0x1Fu) << 7) | op;
}

static uint32_t b_type(int32_t imm, uint32_t rs2, uint32_t rs1, uint32_t f3, uint32_t op)
{
    uint32_t u = (uint32_t)imm;
    return (((u >> 12) & 1u) << 31) | (((u >> 5) & 0x3Fu) << 25) |
           (rs2 << 20) | (rs1 << 15) | (f3 << 12) |
           (((u >> 1) & 0xFu) << 8) | (((u >> 11) & 1u) << 7) | op;
}

static uint32_t u_type(uint32_t imm20, uint32_t rd, uint32_t op)
{
    return ((imm20 & 0xFFFFFu) << 12) | (rd << 7) | op;
}

static uint32_t j_type(int32_t imm, uint32_t rd, uint32_t op)
{
    uint32_t u = (uint32_t)imm;
    return (((u >> 20) & 1u) << 31) | (((u >> 1) & 0x3FFu) << 21) |
           (((u >> 11) & 1u) << 20) | (((u >> 12) & 0xFFu) << 12) | (rd << 7) | op;
}

#define HALT i_type(2, 0, 0, 0, O_SYSTEM)

static void st32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
    p[2] = (uint8_t)((v >> 16) & 0xFFu);
    p[3] = (uint8_t)((v >> 24) & 0xFFu);
}

static uint32_t ld32(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

typedef struct
{
    uint8_t buf[8192];
    uint32_t nins;    /* number of .text words emitted */
    uint32_t stack_bytes;
    uint32_t data_init_bytes;
    uint8_t data[256];
} image_t;

static void img_init(image_t *m, uint32_t stack_bytes)
{
    memset(m, 0, sizeof(*m));
    m->stack_bytes = stack_bytes;
}

static uint32_t img_emit(image_t *m, uint32_t ins)
{
    uint32_t idx = m->nins++;
    st32(m->buf + 8 + idx * 4u, ins);
    return idx;
}

static void img_patch_jal(image_t *m, uint32_t idx, uint32_t target, uint32_t rd)
{
    st32(m->buf + 8 + idx * 4u, j_type((int32_t)(target - idx) * 4, rd, O_JAL));
}

static void img_finish(image_t *m)
{
    uint32_t tb = m->nins * 4u;
    uint32_t db = 256u;
    m->buf[0] = (uint8_t)(tb & 0xFFu);
    m->buf[1] = (uint8_t)((tb >> 8) & 0xFFu);
    m->buf[2] = (uint8_t)(db & 0xFFu);
    m->buf[3] = (uint8_t)((db >> 8) & 0xFFu);
    m->buf[4] = (uint8_t)(m->stack_bytes & 0xFFu);
    m->buf[5] = (uint8_t)((m->stack_bytes >> 8) & 0xFFu);
    m->buf[6] = (uint8_t)(m->data_init_bytes & 0xFFu);
    m->buf[7] = (uint8_t)((m->data_init_bytes >> 8) & 0xFFu);
    memcpy(m->buf + 8 + tb, m->data, m->data_init_bytes);
}

/* ---- host log ---- */

typedef struct
{
    char lines[128][128];
    int n;
    uint32_t rand_val;
    int rand_bad;
    uint32_t time_val;
} host_log_t;

static void log_add(host_log_t *log, const char *fmt, ...)
{
    if (log->n >= 128) return;
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(log->lines[log->n], sizeof(log->lines[0]), fmt, ap);
    va_end(ap);
    log->n++;
}

static void h_wait(void *ud, int32_t ms) { log_add((host_log_t *)ud, "WAIT %d", ms); }
static void h_key(void *ud, uint8_t key, int32_t dur) { log_add((host_log_t *)ud, "KEY %d %d", key, dur); }
static void h_key_state(void *ud, uint8_t key, int down) { log_add((host_log_t *)ud, "KEYST %d %d", key, down); }
static void h_stick_set(void *ud, uint8_t side, int32_t x, int32_t y)
{
    log_add((host_log_t *)ud, "STICK %d %d %d", side, x, y);
}
static void h_stick_click(void *ud, uint8_t side, int32_t x, int32_t y, int32_t dur)
{
    log_add((host_log_t *)ud, "STICKC %d %d %d %d", side, x, y, dur);
}
static void h_amiibo(void *ud, int32_t slot) { log_add((host_log_t *)ud, "AMIIBO %d", slot); }
static uint32_t h_rand(void *ud, uint32_t max)
{
    host_log_t *log = (host_log_t *)ud;
    return log->rand_bad ? log->rand_val : (log->rand_val % max);
}
static uint32_t h_time(void *ud) { return ((host_log_t *)ud)->time_val; }

static vmn_host make_host(host_log_t *log)
{
    vmn_host h;
    memset(&h, 0, sizeof(h));
    h.ud = log;
    h.wait_ms = h_wait;
    h.key = h_key;
    h.key_state = h_key_state;
    h.stick_set = h_stick_set;
    h.stick_click = h_stick_click;
    h.amiibo = h_amiibo;
    h.rand = h_rand;
    h.time_ms = h_time;
    return h;
}

/* ---- assertions ---- */

static int g_failures = 0;

#define CHECK(cond, msg) do { \
    if (!(cond)) { \
        fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, (msg)); \
        g_failures++; \
    } \
} while (0)

#define CHECK_EQ(got, want, what) do { \
    uint32_t g_ = (uint32_t)(got), w_ = (uint32_t)(want); \
    if (g_ != w_) { \
        fprintf(stderr, "FAIL %s:%d: %s: got 0x%08X want 0x%08X\n", \
                __FILE__, __LINE__, (what), g_, w_); \
        g_failures++; \
    } \
} while (0)

static int run_image(image_t *m, vmn_vm *vm, uint8_t *ram, size_t ram_len,
                     const vmn_host *host, uint64_t max_steps)
{
    img_finish(m);
    uint32_t ram_bytes = vmn_ram_size(m->buf, sizeof(m->buf));
    int rc = vmn_init(vm, m->buf, sizeof(m->buf), ram, ram_len, host);
    if (rc != VMN_OK) return rc;
    if (ram_len != ram_bytes)
    {
        fprintf(stderr, "FAIL: test ram_len %zu != image ram_bytes %u\n", ram_len, ram_bytes);
        g_failures++;
        return VMN_ERR_IMAGE;
    }
    vmn_set_max_steps(vm, max_steps != 0 ? max_steps : 100000u);
    rc = vmn_run(vm);
    if (rc != VMN_DONE)
        fprintf(stderr, "  [debug] run rc=%s(%d) error_pc=%u steps=%llu\n",
                vmn_error_name(rc), rc, (unsigned)vm->error_pc,
                (unsigned long long)vm->steps);
    if (rc != VMN_DONE && vm->error_pc + 4u <= vm->text_bytes)
        fprintf(stderr, "  [debug] failing ins=0x%08X sp=%u\n",
                ld32(vm->text + vm->error_pc), (unsigned)vm->regs[2]);
    return rc;
}

static void check_events(const host_log_t *log, const char *const *want, int n)
{
    CHECK(log->n == n, "event count mismatch");
    int k = log->n < n ? log->n : n;
    for (int i = 0; i < k; i++)
        CHECK(strcmp(log->lines[i], want[i]) == 0, log->lines[i]);
}

/* ---- test 1: header ---- */

static void test_header(void)
{
    uint8_t hdr[16] = { 4, 0, 8, 0, 8, 0, 0, 0 };
    uint8_t extra[16] = {0};
    CHECK_EQ(vmn_header_parse(hdr, 12, NULL, NULL, NULL, NULL), VMN_OK, "header parse");
    CHECK_EQ(vmn_ram_size(hdr, 12), 16, "ram size");
    hdr[0] = 3; /* text_bytes not multiple of 4 */
    CHECK_EQ(vmn_ram_size(hdr, 12), 0, "misaligned text");
    hdr[0] = 4; hdr[7] = 1; /* data_init > data_bytes */
    CHECK_EQ(vmn_ram_size(hdr, 12), 0, "data_init > data");
    hdr[7] = 0; hdr[2] = 4; hdr[4] = 4; /* sp = 8, ok */
    CHECK_EQ(vmn_ram_size(hdr, 12), 8, "ram size 8");
    hdr[4] = 2; /* sp = 6, not 8-aligned */
    CHECK_EQ(vmn_ram_size(hdr, 12), 0, "sp not 8-aligned");
    hdr[4] = 4;
    CHECK_EQ(vmn_ram_size(hdr, 11), 0, "truncated text");
    CHECK(vmn_header_parse(NULL, 0, NULL, NULL, NULL, NULL) == VMN_ERR_IMAGE, "null image");
    CHECK(vmn_ram_size(extra, 4) == 0, "short image");
    CHECK_EQ(vmn_header_parse(hdr, 12, NULL, NULL, NULL, NULL), VMN_OK, "header parse 2");
}

/* ---- test 2: RV32I arithmetic ---- */

static void test_arith(void)
{
    image_t m;
    img_init(&m, 64);
    img_emit(&m, u_type(0x12345u, 5, O_LUI));
    img_emit(&m, u_type(0u, 6, O_AUIPC));
    img_emit(&m, i_type(-1, 0, 0, 7, O_OPIMM));
    img_emit(&m, i_type(0, 7, 2, 8, O_OPIMM));
    img_emit(&m, i_type(1, 7, 3, 9, O_OPIMM));
    img_emit(&m, i_type(-1, 7, 4, 10, O_OPIMM));
    img_emit(&m, i_type(0x55, 0, 6, 11, O_OPIMM));
    img_emit(&m, i_type(0x0f, 7, 7, 12, O_OPIMM));
    img_emit(&m, i_type(3, 0, 0, 13, O_OPIMM));
    img_emit(&m, i_type(28, 0, 0, 28, O_OPIMM));         /* x28 = 28 */
    img_emit(&m, i_type(2, 13, 1, 14, O_OPIMM));         /* SLLI */
    img_emit(&m, i_type(28, 7, 5, 15, O_OPIMM));         /* SRLI */
    img_emit(&m, i_type(0x400 | 28, 7, 5, 16, O_OPIMM)); /* SRAI */
    img_emit(&m, r_type(0, 14, 13, 0, 17, O_OP));        /* ADD */
    img_emit(&m, r_type(0x20, 14, 13, 0, 18, O_OP));     /* SUB */
    img_emit(&m, r_type(0, 13, 13, 1, 19, O_OP));        /* SLL */
    img_emit(&m, r_type(0, 0, 7, 2, 20, O_OP));          /* SLT */
    img_emit(&m, r_type(0, 0, 7, 3, 21, O_OP));          /* SLTU */
    img_emit(&m, r_type(0, 14, 13, 4, 22, O_OP));        /* XOR */
    img_emit(&m, r_type(0, 28, 7, 5, 23, O_OP));         /* SRL */
    img_emit(&m, r_type(0x20, 28, 7, 5, 24, O_OP));      /* SRA */
    img_emit(&m, r_type(0, 14, 13, 6, 25, O_OP));        /* OR */
    img_emit(&m, r_type(0, 13, 7, 7, 26, O_OP));         /* AND */
    img_emit(&m, i_type(7, 0, 0, 0, O_OPIMM));           /* x0 hardwired */
    img_emit(&m, HALT);

    vmn_vm vm;
    uint8_t ram[256 + 64];
    host_log_t log = {0};
    vmn_host host = make_host(&log);
    CHECK_EQ(run_image(&m, &vm, ram, sizeof(ram), &host, 0), VMN_DONE, "arith halt");
    CHECK_EQ(vm.regs[0], 0, "x0");
    CHECK_EQ(vm.regs[5], 0x12345000u, "LUI");
    CHECK_EQ(vm.regs[6], 4u, "AUIPC");
    CHECK_EQ(vm.regs[7], 0xFFFFFFFFu, "ADDI -1");
    CHECK_EQ(vm.regs[8], 1u, "SLTI");
    CHECK_EQ(vm.regs[9], 0u, "SLTIU");
    CHECK_EQ(vm.regs[10], 0u, "XORI");
    CHECK_EQ(vm.regs[11], 0x55u, "ORI");
    CHECK_EQ(vm.regs[12], 0x0Fu, "ANDI");
    CHECK_EQ(vm.regs[13], 3u, "ADDI 3");
    CHECK_EQ(vm.regs[14], 12u, "SLLI");
    CHECK_EQ(vm.regs[15], 0x0Fu, "SRLI");
    CHECK_EQ(vm.regs[16], 0xFFFFFFFFu, "SRAI");
    CHECK_EQ(vm.regs[17], 15u, "ADD");
    CHECK_EQ(vm.regs[18], 0xFFFFFFF7u, "SUB");
    CHECK_EQ(vm.regs[19], 24u, "SLL");
    CHECK_EQ(vm.regs[20], 1u, "SLT");
    CHECK_EQ(vm.regs[21], 0u, "SLTU");
    CHECK_EQ(vm.regs[22], 15u, "XOR");
    CHECK_EQ(vm.regs[23], 0x0Fu, "SRL");
    CHECK_EQ(vm.regs[24], 0xFFFFFFFFu, "SRA");
    CHECK_EQ(vm.regs[25], 15u, "OR");
    CHECK_EQ(vm.regs[26], 3u, "AND");
}

/* ---- test 3: M extension ---- */

static void test_m(void)
{
    image_t m;
    img_init(&m, 64);
    img_emit(&m, u_type(0x80000u, 1, O_LUI));           /* -2^31 */
    img_emit(&m, i_type(-1, 0, 0, 2, O_OPIMM));         /* -1 */
    img_emit(&m, i_type(7, 0, 0, 3, O_OPIMM));
    img_emit(&m, r_type(1, 3, 3, 0, 5, O_OP));          /* MUL */
    img_emit(&m, r_type(1, 2, 1, 1, 6, O_OP));          /* MULH */
    img_emit(&m, r_type(1, 1, 2, 2, 7, O_OP));          /* MULHSU */
    img_emit(&m, r_type(1, 1, 1, 3, 8, O_OP));          /* MULU */
    img_emit(&m, r_type(1, 2, 1, 4, 9, O_OP));          /* DIV */
    img_emit(&m, r_type(1, 3, 2, 5, 10, O_OP));         /* DIVU */
    img_emit(&m, r_type(1, 2, 1, 6, 11, O_OP));         /* REM */
    img_emit(&m, r_type(1, 3, 2, 7, 12, O_OP));         /* REMU */
    img_emit(&m, r_type(1, 0, 3, 4, 13, O_OP));         /* DIV by 0 */
    img_emit(&m, r_type(1, 0, 3, 5, 14, O_OP));         /* DIVU by 0 */
    img_emit(&m, r_type(1, 0, 3, 6, 15, O_OP));         /* REM by 0 */
    img_emit(&m, r_type(1, 0, 3, 7, 16, O_OP));         /* REMU by 0 */
    img_emit(&m, r_type(1, 2, 3, 4, 17, O_OP));         /* 7 / -1 */
    img_emit(&m, r_type(1, 2, 3, 6, 18, O_OP));         /* 7 % -1 */
    img_emit(&m, HALT);

    vmn_vm vm;
    uint8_t ram[256 + 64];
    host_log_t log = {0};
    vmn_host host = make_host(&log);
    CHECK_EQ(run_image(&m, &vm, ram, sizeof(ram), &host, 0), VMN_DONE, "M halt");
    CHECK_EQ(vm.regs[5], 49u, "MUL");
    CHECK_EQ(vm.regs[6], 0u, "MULH");
    CHECK_EQ(vm.regs[7], 0xFFFFFFFFu, "MULHSU");
    CHECK_EQ(vm.regs[8], 0x40000000u, "MULU");
    CHECK_EQ(vm.regs[9], 0x80000000u, "DIV INT32_MIN/-1");
    CHECK_EQ(vm.regs[10], 0x24924924u, "DIVU");
    CHECK_EQ(vm.regs[11], 0u, "REM");
    CHECK_EQ(vm.regs[12], 3u, "REMU");
    CHECK_EQ(vm.regs[13], 0xFFFFFFFFu, "DIV/0");
    CHECK_EQ(vm.regs[14], 0xFFFFFFFFu, "DIVU/0");
    CHECK_EQ(vm.regs[15], 7u, "REM/0");
    CHECK_EQ(vm.regs[16], 7u, "REMU/0");
    CHECK_EQ(vm.regs[17], 0xFFFFFFF9u, "DIV 7/-1");
    CHECK_EQ(vm.regs[18], 0u, "REM 7/-1");
}

/* ---- test 4: memory, branches, jumps ---- */

static void test_mem_flow(void)
{
    image_t m;
    img_init(&m, 64);
    m.data_init_bytes = 16;
    const uint8_t init[16] = {
        0x80, 0xFF, 0x01, 0x02,  0x34, 0x12, 0x56, 0x78,
        0, 0, 0, 0, 0, 0, 0, 0
    };
    memcpy(m.data, init, 16);

    img_emit(&m, i_type(0, 0, 2, 1, O_LOAD));            /* LW */
    img_emit(&m, i_type(0, 0, 0, 30, O_LOAD));           /* LB (do not clobber x2=sp) */
    img_emit(&m, i_type(0, 0, 4, 3, O_LOAD));            /* LBU */
    img_emit(&m, i_type(0, 0, 1, 4, O_LOAD));            /* LH */
    img_emit(&m, i_type(0, 0, 5, 5, O_LOAD));            /* LHU */
    img_emit(&m, i_type(0xAA, 0, 0, 6, O_OPIMM));
    img_emit(&m, s_type(0, 6, 0, 0, O_STORE));           /* SB */
    img_emit(&m, i_type(0, 0, 4, 7, O_LOAD));            /* LBU */
    img_emit(&m, i_type(0x123, 0, 0, 8, O_OPIMM));
    img_emit(&m, s_type(8, 8, 0, 1, O_STORE));           /* SH */
    img_emit(&m, i_type(8, 0, 5, 9, O_LOAD));            /* LHU */
    img_emit(&m, u_type(1, 10, O_LUI));
    img_emit(&m, s_type(12, 10, 0, 2, O_STORE));         /* SW */
    img_emit(&m, i_type(12, 0, 2, 11, O_LOAD));          /* LW */

    /* Each branch pair: default 99, negated condition skips the "good" ADDI (+8). */
    img_emit(&m, i_type(5, 0, 0, 12, O_OPIMM));
    img_emit(&m, i_type(5, 0, 0, 13, O_OPIMM));
    img_emit(&m, i_type(-1, 0, 0, 16, O_OPIMM));
    img_emit(&m, i_type(99, 0, 0, 14, O_OPIMM));
    img_emit(&m, b_type(8, 13, 12, 1, O_BR));            /* BNE (neg BEQ), not taken */
    img_emit(&m, i_type(1, 0, 0, 14, O_OPIMM));
    img_emit(&m, i_type(99, 0, 0, 15, O_OPIMM));
    img_emit(&m, b_type(8, 12, 16, 0, O_BR));            /* BEQ(-1,5), not taken */
    img_emit(&m, i_type(2, 0, 0, 15, O_OPIMM));
    img_emit(&m, i_type(99, 0, 0, 17, O_OPIMM));
    img_emit(&m, b_type(8, 12, 16, 5, O_BR));            /* BGE(-1,5), not taken */
    img_emit(&m, i_type(3, 0, 0, 17, O_OPIMM));
    img_emit(&m, i_type(99, 0, 0, 18, O_OPIMM));
    img_emit(&m, b_type(8, 16, 12, 4, O_BR));            /* BLT(5,-1), not taken */
    img_emit(&m, i_type(4, 0, 0, 18, O_OPIMM));
    img_emit(&m, i_type(99, 0, 0, 19, O_OPIMM));
    img_emit(&m, b_type(8, 12, 16, 7, O_BR));            /* BGEU(5,-1u), not taken */
    img_emit(&m, i_type(5, 0, 0, 19, O_OPIMM));
    img_emit(&m, i_type(99, 0, 0, 20, O_OPIMM));
    img_emit(&m, b_type(8, 16, 12, 6, O_BR));            /* BLTU(-1u,5), not taken */
    img_emit(&m, i_type(6, 0, 0, 20, O_OPIMM));
    /* Taken branches skip the "good" ADDI and retain 99 */
    img_emit(&m, i_type(99, 0, 0, 25, O_OPIMM));
    img_emit(&m, b_type(8, 13, 12, 0, O_BR));            /* BEQ(5,5), taken */
    img_emit(&m, i_type(7, 0, 0, 25, O_OPIMM));          /* skipped */
    img_emit(&m, i_type(99, 0, 0, 26, O_OPIMM));
    img_emit(&m, b_type(8, 12, 16, 6, O_BR));            /* BLTU(-1u,5), taken */
    img_emit(&m, i_type(8, 0, 0, 26, O_OPIMM));          /* skipped */
    /* Negative memory offsets (sp = 320) */
    img_emit(&m, i_type(100, 0, 0, 30, O_OPIMM));
    img_emit(&m, s_type(-4, 30, 2, 2, O_STORE));         /* sw x30,-4(sp) */
    img_emit(&m, i_type(-4, 2, 2, 31, O_LOAD));          /* lw x31,-4(sp) */
    /* Backward branch loop (3 iterations) */
    img_emit(&m, i_type(3, 0, 0, 27, O_OPIMM));
    uint32_t loop = img_emit(&m, i_type(-1, 27, 0, 27, O_OPIMM));
    img_emit(&m, b_type(-4, 0, 27, 1, O_BR));            /* bne x27,x0,loop */
    img_emit(&m, j_type(12, 0, O_JAL));                  /* skip subroutine */
    /* Backward JAL call to a subroutine placed earlier */
    uint32_t sub = m.nins;
    img_emit(&m, i_type(55, 0, 0, 29, O_OPIMM));
    img_emit(&m, i_type(0, 1, 0, 0, O_JALR));
    img_emit(&m, i_type(0, 0, 0, 28, O_OPIMM));
    uint32_t call_sub = img_emit(&m, j_type(0, 1, O_JAL));
    img_patch_jal(&m, call_sub, sub, 1);

    img_emit(&m, j_type(8, 21, O_JAL));                  /* skip next */
    img_emit(&m, i_type(99, 0, 0, 22, O_OPIMM));
    img_emit(&m, i_type(8, 0, 0, 22, O_OPIMM));
    img_emit(&m, u_type(0, 23, O_AUIPC));                /* x23 = a */
    img_emit(&m, i_type(13, 23, 0, 23, O_OPIMM));        /* x23 = a+13 = (jalr_idx+1)*4|1 */
    img_emit(&m, i_type(0, 23, 0, 1, O_JALR));           /* target jalr_idx+1 */
    img_emit(&m, i_type(99, 0, 0, 24, O_OPIMM));         /* skipped */
    img_emit(&m, i_type(10, 0, 0, 24, O_OPIMM));
    img_emit(&m, HALT);

    vmn_vm vm;
    uint8_t ram[256 + 64];
    host_log_t log = {0};
    vmn_host host = make_host(&log);
    CHECK_EQ(run_image(&m, &vm, ram, sizeof(ram), &host, 0), VMN_DONE, "mem/flow halt");
    CHECK_EQ(vm.regs[1], (m.nins - 3u) * 4u, "JALR ra in x1");
    CHECK_EQ(vm.sp, 320u, "sp unchanged");
    CHECK_EQ(vm.regs[3], 0x80u, "LBU");
    CHECK_EQ(vm.regs[4], 0xFFFFFF80u, "LH");
    CHECK_EQ(vm.regs[5], 0xFF80u, "LHU");
    CHECK_EQ(vm.regs[7], 0xAAu, "SB/LBU");
    CHECK_EQ(vm.regs[9], 0x123u, "SH/LHU");
    CHECK_EQ(vm.regs[11], 0x1000u, "SW/LW");
    CHECK_EQ(vm.regs[14], 1u, "BEQ");
    CHECK_EQ(vm.regs[15], 2u, "BNE");
    CHECK_EQ(vm.regs[17], 3u, "BLT");
    CHECK_EQ(vm.regs[18], 4u, "BGE");
    CHECK_EQ(vm.regs[19], 99u, "BGEU taken");
    CHECK_EQ(vm.regs[20], 99u, "BLTU taken");
    CHECK_EQ(vm.regs[25], 99u, "BEQ taken");
    CHECK_EQ(vm.regs[26], 8u, "BLTU not taken");
    CHECK_EQ(vm.regs[21], (m.nins - 8u) * 4u, "JAL ra");
    CHECK_EQ(vm.regs[22], 8u, "JAL");
    CHECK_EQ(vm.regs[24], 10u, "JALR");
    CHECK_EQ(vm.regs[31], 100u, "negative offset SW/LW");
    CHECK_EQ(vm.regs[27], 0u, "backward branch loop");
    CHECK_EQ(vm.regs[29], 55u, "backward JAL call");
    (void)loop;
}

/* ---- test 5: ABI frames and nested calls ---- */

static void test_abi(void)
{
    image_t m;
    img_init(&m, 128);
    /* frameStep=16: 0(sp)=caller s0, 4(sp)=ra, s0=sp+8, local k at s0+4*k */
    img_emit(&m, i_type(-16, 2, 0, 2, O_OPIMM));        /* addi sp,sp,-16 */
    img_emit(&m, s_type(0, 0, 2, 2, O_STORE));          /* sw x0,0(sp) caller s0=0 */
    img_emit(&m, s_type(4, 1, 2, 2, O_STORE));          /* sw ra,4(sp) */
    img_emit(&m, i_type(8, 2, 0, 8, O_OPIMM));          /* s0 = sp+8 */
    img_emit(&m, i_type(4, 0, 0, 5, O_OPIMM));          /* x5 = 4 */
    img_emit(&m, s_type(0, 5, 8, 2, O_STORE));          /* sw x5,0(s0) local0 */
    img_emit(&m, i_type(0, 8, 2, 10, O_LOAD));          /* lw a0,0(s0) */
    uint32_t call_f = img_emit(&m, j_type(0, 1, O_JAL));
    img_emit(&m, s_type(4, 10, 8, 2, O_STORE));         /* sw a0,4(s0) local1 */
    img_emit(&m, i_type(4, 8, 2, 11, O_LOAD));          /* lw x11,4(s0) */
    img_emit(&m, i_type(-8, 8, 0, 5, O_OPIMM));         /* t0 = s0-8 */
    img_emit(&m, i_type(4, 5, 2, 1, O_LOAD));           /* lw ra,4(t0) */
    img_emit(&m, i_type(0, 5, 2, 8, O_LOAD));           /* lw s0,0(t0) */
    img_emit(&m, i_type(16, 2, 0, 2, O_OPIMM));         /* addi sp,sp,16 */
    img_emit(&m, HALT);

    uint32_t f = m.nins;
    /* f(n): prologue saves caller s0 and ra BEFORE overwriting s0 */
    img_emit(&m, i_type(-16, 2, 0, 2, O_OPIMM));
    img_emit(&m, s_type(0, 8, 2, 2, O_STORE));          /* sw s0,0(sp) */
    img_emit(&m, s_type(4, 1, 2, 2, O_STORE));          /* sw ra,4(sp) */
    img_emit(&m, i_type(8, 2, 0, 8, O_OPIMM));          /* s0=sp+8 */
    img_emit(&m, s_type(0, 10, 8, 2, O_STORE));         /* local0 = a0 (n) */
    img_emit(&m, i_type(0, 8, 2, 10, O_LOAD));          /* a0 = n */
    uint32_t call_g = img_emit(&m, j_type(0, 1, O_JAL));/* g(n) */
    img_emit(&m, i_type(1, 10, 0, 10, O_OPIMM));        /* a0 = result+1 */
    img_emit(&m, i_type(-8, 8, 0, 6, O_OPIMM));         /* t1 = s0-8 */
    img_emit(&m, i_type(4, 6, 2, 1, O_LOAD));           /* lw ra,4(t1) */
    img_emit(&m, i_type(0, 6, 2, 8, O_LOAD));           /* lw s0,0(t1) */
    img_emit(&m, i_type(16, 2, 0, 2, O_OPIMM));
    img_emit(&m, i_type(0, 1, 0, 0, O_JALR));           /* jalr x0,0(ra) */

    uint32_t g = m.nins;
    img_emit(&m, i_type(-16, 2, 0, 2, O_OPIMM));
    img_emit(&m, s_type(0, 8, 2, 2, O_STORE));
    img_emit(&m, s_type(4, 1, 2, 2, O_STORE));
    img_emit(&m, i_type(8, 2, 0, 8, O_OPIMM));
    img_emit(&m, s_type(0, 10, 8, 2, O_STORE));
    img_emit(&m, i_type(0, 8, 2, 5, O_LOAD));
    img_emit(&m, i_type(2, 5, 0, 5, O_OPIMM));          /* t0 = n+2 */
    img_emit(&m, i_type(0, 5, 0, 10, O_OPIMM));         /* a0 = n+2 */
    img_emit(&m, i_type(-8, 8, 0, 6, O_OPIMM));
    img_emit(&m, i_type(4, 6, 2, 1, O_LOAD));
    img_emit(&m, i_type(0, 6, 2, 8, O_LOAD));
    img_emit(&m, i_type(16, 2, 0, 2, O_OPIMM));
    img_emit(&m, i_type(0, 1, 0, 0, O_JALR));

    img_patch_jal(&m, call_f, f, 1);
    img_patch_jal(&m, call_g, g, 1);

    vmn_vm vm;
    uint8_t ram[256 + 128];
    host_log_t log = {0};
    vmn_host host = make_host(&log);
    CHECK_EQ(run_image(&m, &vm, ram, sizeof(ram), &host, 0), VMN_DONE, "ABI halt");
    CHECK_EQ(vm.regs[11], 7u, "nested call result 4+2+1");
    CHECK_EQ(vm.sp, 384u, "sp restored");
    CHECK_EQ(vm.regs[8], 0u, "s0 restored");
    CHECK_EQ(vm.regs[1], 0u, "ra restored to 0");
}

/* ---- test 6: PAD + SYS ---- */

static void test_pad_sys(void)
{
    image_t m;
    img_init(&m, 64);
    img_emit(&m, i_type(10, 3, 0, 0, O_PAD));                     /* KEY_TAP A, 100ms */
    img_emit(&m, i_type(0, 2, 1, 0, O_PAD));                      /* KEY_DOWN B */
    img_emit(&m, i_type(0, 2, 2, 0, O_PAD));                      /* KEY_UP B */
    img_emit(&m, i_type(25, 0, 3, 0, O_PAD));                     /* WAIT 250 */
    img_emit(&m, i_type(5, 2, 4, 0, O_PAD));                      /* STICK_TAP LS RIGHT, 50ms */
    img_emit(&m, i_type(0, 0, 5, 0, O_PAD));                      /* STICK_SET LS TOP */
    img_emit(&m, i_type(0, 1, 6, 0, O_PAD));                      /* STICK_RESET RS */
    /* R-type PAD needs operands in registers */
    img_emit(&m, i_type(3, 0, 0, 5, O_OPIMM));                    /* x5 = key 3 */
    img_emit(&m, i_type(50, 0, 0, 6, O_OPIMM));                   /* x6 = 50 ms */
    img_emit(&m, r_type(0x7F, 6, 5, 0, 0, O_PAD));                /* KEY_TAP_R */
    img_emit(&m, i_type(123, 0, 0, 5, O_OPIMM));                  /* x5 = 123 ms */
    img_emit(&m, r_type(0x7F, 0, 5, 1, 0, O_PAD));                /* WAIT_R */
    img_emit(&m, u_type(0x10u, 5, O_LUI));                        /* x5 = 0x10000 */
    img_emit(&m, i_type(-128, 5, 0, 5, O_OPIMM));                 /* x5 = 65408 = (255<<8)|128 */
    img_emit(&m, i_type(75, 0, 0, 6, O_OPIMM));                   /* x6 = 75 ms */
    img_emit(&m, r_type(0x7F, 6, 5, 2, 1, O_PAD));                /* STICK_TAP_R rd=side 1 */
    img_emit(&m, u_type(0xDu, 5, O_LUI));                         /* x5 = 0xD000 */
    img_emit(&m, i_type(-1984, 5, 0, 5, O_OPIMM));                /* x5 = 0xC840 = (200<<8)|64 */
    img_emit(&m, r_type(0x7F, 0, 5, 3, 1, O_PAD));                /* STICK_SET_R rd=side 1 */
    img_emit(&m, i_type(100, 0, 0, 5, O_OPIMM));
    img_emit(&m, i_type(1, 5, 0, 6, O_SYS));                      /* SYS_RAND */
    img_emit(&m, i_type(2, 0, 0, 7, O_SYS));                      /* SYS_TIME */
    img_emit(&m, i_type(9, 0, 0, 8, O_OPIMM));
    img_emit(&m, i_type(4, 8, 0, 0, O_SYS));                      /* SYS_AMIIBO */
    img_emit(&m, HALT);

    vmn_vm vm;
    uint8_t ram[256 + 64];
    host_log_t log = {0};
    log.rand_val = 42;
    log.time_val = 1234;
    vmn_host host = make_host(&log);
    CHECK_EQ(run_image(&m, &vm, ram, sizeof(ram), &host, 0), VMN_DONE, "PAD/SYS halt");
    static const char *const want[] = {
        "KEY 3 100", "KEYST 2 1", "KEYST 2 0", "WAIT 250",
        "STICKC 0 255 128 50", "STICK 0 128 0", "STICK 1 128 128",
        "KEY 3 50", "WAIT 123", "STICKC 1 255 128 75",
        "STICK 1 200 64", "AMIIBO 9"
    };
    check_events(&log, want, (int)(sizeof(want) / sizeof(want[0])));
    CHECK_EQ(vm.regs[6], 42u, "SYS_RAND result");
    CHECK_EQ(vm.regs[7], 1234u, "SYS_TIME result");
    CHECK_EQ(vm.regs[8], 9u, "SYS_AMIIBO leaves rd");
}

/* ---- test 7: strict error checks ---- */

static void expect_error(image_t *m, int want, uint64_t max_steps)
{
    vmn_vm vm;
    uint8_t ram[256 + 64];
    host_log_t log = {0};
    vmn_host host = make_host(&log);
    int rc = run_image(m, &vm, ram, sizeof(ram), &host, max_steps);
    if (rc != want)
    {
        fprintf(stderr, "FAIL %s:%d: expected rc=%d(%s) got rc=%d(%s) pc=%u\n",
                __FILE__, __LINE__, want, vmn_error_name(want),
                rc, vmn_error_name(rc), (unsigned)vm.error_pc);
        fprintf(stderr, "  [debug] ins0=0x%08X text_bytes=%u ram_bytes=%u\n",
                ld32(m->buf + 8), (unsigned)vm.text_bytes, (unsigned)vm.ram_bytes);
        g_failures++;
    }
}

static void test_errors(void)
{
    image_t m;
    img_init(&m, 64);
    img_emit(&m, 0x0000007Fu);
    expect_error(&m, VMN_ERR_OPCODE, 0);

    img_init(&m, 64);
    img_emit(&m, 0x00000073u); /* ECALL not supported */
    expect_error(&m, VMN_ERR_OPCODE, 0);

    img_init(&m, 64);
    img_emit(&m, i_type(3, 0, 0, 1, O_SYS)); /* SYS_IMG_SCORE reserved */
    expect_error(&m, VMN_ERR_UNSUPPORTED, 0);

    img_init(&m, 64);
    img_emit(&m, i_type(6, 0, 0, 1, O_SYS)); /* ARG reserved */
    expect_error(&m, VMN_ERR_UNSUPPORTED, 0);

    img_init(&m, 64);
    img_emit(&m, i_type(2, 0, 0, 1, O_OPIMM));
    img_emit(&m, i_type(0, 1, 0, 0, O_JALR)); /* target 2 -> pc&3 != 0 */
    expect_error(&m, VMN_ERR_PC, 0);

    img_init(&m, 64);
    img_emit(&m, b_type(2, 0, 0, 0, O_BR)); /* non-4 branch offset */
    expect_error(&m, VMN_ERR_PC, 0);

    img_init(&m, 64);
    img_emit(&m, j_type(4096, 0, O_JAL)); /* out of .text */
    expect_error(&m, VMN_ERR_PC, 0);

    img_init(&m, 64);
    img_emit(&m, i_type(1, 0, 2, 1, O_LOAD)); /* unaligned LW */
    expect_error(&m, VMN_ERR_ALIGN, 0);

    img_init(&m, 64);
    img_emit(&m, s_type(320, 1, 0, 2, O_STORE)); /* OOB SW */
    expect_error(&m, VMN_ERR_MEM, 0);

    img_init(&m, 64);
    img_emit(&m, j_type(0, 0, O_JAL)); /* infinite loop */
    expect_error(&m, VMN_ERR_STEPS, 5);

    img_init(&m, 64);
    img_emit(&m, r_type(0x7F, 0, 0, 7, 0, O_PAD)); /* reserved R-PAD funct3 */
    expect_error(&m, VMN_ERR_OPCODE, 0);

    img_init(&m, 64);
    img_emit(&m, i_type(0, 9, 5, 0, O_PAD)); /* bad stick code */
    expect_error(&m, VMN_ERR_ARG, 0);

    img_init(&m, 64);
    img_emit(&m, i_type(-1, 0, 0, 5, O_OPIMM));  /* x5 = -1 ms */
    img_emit(&m, r_type(0x7F, 5, 3, 0, 0, O_PAD)); /* KEY_TAP_R negative duration */
    expect_error(&m, VMN_ERR_ARG, 0);

    /* Host returns out-of-range RAND */
    img_init(&m, 64);
    img_emit(&m, i_type(10, 0, 0, 5, O_OPIMM));
    img_emit(&m, i_type(1, 5, 0, 6, O_SYS));
    img_finish(&m);
    vmn_vm vm;
    uint8_t ram[256 + 64];
    host_log_t log = {0};
    log.rand_bad = 1;
    log.rand_val = 99;
    vmn_host host = make_host(&log);
    CHECK_EQ(vmn_init(&vm, m.buf, sizeof(m.buf), ram, sizeof(ram), &host), VMN_OK, "bad rand init");
    CHECK_EQ(vmn_run(&vm), VMN_ERR_HOST, "SYS_RAND host range");
}

/* ---- CLI smoke image ---- */

static int emit_smoke(const char *path)
{
    image_t m;
    img_init(&m, 64);
    img_emit(&m, i_type(10, 3, 0, 0, O_PAD));         /* KEY 3 100 */
    img_emit(&m, i_type(5, 0, 3, 0, O_PAD));          /* WAIT 50 */
    img_emit(&m, i_type(0, 0, 6, 0, O_PAD));          /* STICK 0 128 128 */
    img_emit(&m, i_type(3, 0, 0, 5, O_OPIMM));
    img_emit(&m, i_type(4, 5, 0, 0, O_SYS));          /* AMIIBO 3 */
    img_emit(&m, HALT);
    img_finish(&m);
    uint32_t image_bytes = 8 + m.nins * 4u;
    FILE *f = fopen(path, "wb");
    if (!f) return 1;
    int ok = fwrite(m.buf, 1, image_bytes, f) == image_bytes;
    fclose(f);
    return ok ? 0 : 1;
}

int main(int argc, char **argv)
{
    if (argc == 3 && strcmp(argv[1], "--emit") == 0)
        return emit_smoke(argv[2]);
    if (argc != 1)
    {
        fprintf(stderr, "usage: vmn_selftest [--emit PATH]\n");
        return 2;
    }

    test_header();
    test_arith();
    test_m();
    test_mem_flow();
    test_abi();
    test_pad_sys();
    test_errors();

    if (g_failures == 0)
    {
        printf("vmn_selftest: all tests passed\n");
        return 0;
    }
    fprintf(stderr, "vmn_selftest: %d failure(s)\n", g_failures);
    return 1;
}
