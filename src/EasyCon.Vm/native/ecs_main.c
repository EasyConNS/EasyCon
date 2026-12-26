/*
 * ecs_main.c — ecs-vm CLI 参考宿主。
 * 单片机参考宿主：L2 平台 syscall 的语义参考实现 + L1 域操作回调 + L3 无（按需接入）。
 *
 *   ecs-vm run image.ecx [--io] [--trace]
 *     --io：经 ecs_io 读取器加载（模拟 EEPROM/NVS 等位置的字节码来源）
 *     缺省 = RAM 缓冲直载（可 XIP）；[--print] [--strict-caps] [-- arg0 arg1...]
 *     stdout：脚本 PRINT 输出（UTF-16 → UTF-8；--print 通道开）
 *     stderr：--trace 时逐条域事件 TSV（格式与 C# EcxHost.EnableRecording 一致，供三方对拍）
 *     退出码：ECS_* 结果码；错误时 stderr 打印 func/pc 现场
 *
 * 参考桩行为（MCU 功能范围约束，与桌面参考宿主 C# EcxHost 的差异即能力差异）：
 *   FWRITE：S-14 行断协议；stdout 通道 = --print 开（单片机构建缺省关，静默仍返 len）；
 *           文件句柄（>2）→ -1。FREAD：stdin/文件均无 → 空串。
 *   ALERT/BEEP/AMIIBO/REBOOT：no-op（AMIIBO n>9 静默，S-13）。TIME：恒 0。
 *   ARG：harness args。ENV：getenv。APP：无 app_dir → 空串。
 *   OCR_CONF / 文件族打开类：未实现 → ECS_ERR_NOSUCHNATIVE。
 * 特征位：feats = ECS_FEAT_FILE（桩覆盖文件族 syscall 的"静默/默认值"行为）。
 */
#include "ecs_vm.h"
#include <inttypes.h>

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int g_trace = 0;
static int g_print_channel = 0;     /* --print：stdout 输出通道（PC 侧验证用） */
static int g_pending_break = 0;     /* S-14 行断协议状态（宿主所有） */
static ecs_vm *g_vm = NULL;         /* syscall 处理器借用的堆访问上下文 */
static const char *const *g_args = NULL;
static int32_t g_nargs = 0;

/* ---- UTF-16 → UTF-8 ---- */

static void print_utf16(const uint16_t *units, int32_t len, int newline)
{
    char buf[4096];
    int32_t out = 0;
    for (int32_t i = 0; i < len; i++)
    {
        uint32_t c = units[i];
        if (out > (int32_t)sizeof(buf) - 8) { fwrite(buf, 1, (size_t)out, stdout); out = 0; }
        if (c < 0x80)
            buf[out++] = (char)c;
        else if (c < 0x800)
        {
            buf[out++] = (char)(0xC0 | (c >> 6));
            buf[out++] = (char)(0x80 | (c & 0x3F));
        }
        else /* BMP */
        {
            buf[out++] = (char)(0xE0 | (c >> 12));
            buf[out++] = (char)(0x80 | ((c >> 6) & 0x3F));
            buf[out++] = (char)(0x80 | (c & 0x3F));
        }
    }
    if (out > 0) fwrite(buf, 1, (size_t)out, stdout);
    if (newline) fputc('\n', stdout);
}

/* ---- 事件 TSV（与 C# EcxHost.EnableRecording 格式一致） ---- */

static void trace_event(const char *fmt, ...)
{
    if (!g_trace) return;
    va_list ap;
    va_start(ap, fmt);
    vfprintf(stderr, fmt, ap);
    va_end(ap);
    fputc('\n', stderr);
}

static void h_wait(void *ud, int32_t ms) { (void)ud; trace_event("WAIT %d", ms); }
static void h_key(void *ud, uint8_t key, int32_t dur) { (void)ud; trace_event("KEY %d %d", key, dur); }
static void h_key_state(void *ud, uint8_t key, int down) { (void)ud; trace_event("KEYST %d %d", key, down); }
static void h_stick_set(void *ud, uint8_t side, int32_t x, int32_t y) { (void)ud; trace_event("STICK %d %d %d", side, x, y); }
static void h_stick_click(void *ud, uint8_t side, int32_t x, int32_t y, int32_t dur)
{
    (void)ud;
    trace_event("STICKC %d %d %d %d", side, x, y, dur);
}

/* ---- L2 平台 syscall 参考实现（编号语义的唯一 MCU 权威；与 C# EcxHost.Syscall 对齐） ---- */

static void ret_str_ascii(ecs_value *ret, const char *s)
{
    uint16_t buf[512] = {0};
    int32_t n = 0;
    for (; s && s[n] != 0 && n < 511; n++)
        buf[n] = (uint16_t)(unsigned char)s[n];
    ecs_vm_ret_str(g_vm, ret, buf, n);
}

static void write_output(const uint16_t *u, int32_t len)
{
    int ends_break = len > 0 && u && u[len - 1] == (uint16_t)'\\';
    if (g_print_channel)
        print_utf16(u, ends_break ? len - 1 : len, !g_pending_break);
    g_pending_break = ends_break;
}

static int h_syscall(void *ud, int32_t id, ecs_value *args, int32_t nargs, ecs_value *ret)
{
    (void)ud;
    (void)nargs;
    *ret = (ecs_value){0};

    switch (id)
    {
        case ECS_SYSCALL_RAND:
            ret->tag = ECS_INT;
            ret->i32 = 0;   /* 参考桩无随机源 */
            return 0;
        case ECS_SYSCALL_PRINT:
        {
            const uint16_t *u = NULL;
            int32_t len = ecs_vm_arg_str(g_vm, args[0], &u);
            write_output(u, len);
            return 0;
        }
        case ECS_SYSCALL_FWRITE:
        {
            /* S-14：句柄 1=stdout 行断协议；0=no-op 返 len；2=print(newline)；>2=文件族 → -1
             *（句柄为 PTR 类型 → 经 arg_wide 解箱；编译器也可能发 INT 句柄，两态同收） */
            int32_t handle = (int32_t)ecs_vm_arg_wide(g_vm, args[0]);
            const uint16_t *u = NULL;
            int32_t len = ecs_vm_arg_str(g_vm, args[1], &u);
            if (handle == 1)
            {
                write_output(u, len);
                ret->tag = ECS_INT;
                ret->i32 = len;
                return 0;
            }
            if (handle == 2)
            {
                if (g_print_channel)
                    print_utf16(u, len, 1);
                ret->tag = ECS_INT;
                ret->i32 = len;
                return 0;
            }
            ret->tag = ECS_INT;
            ret->i32 = (handle == 0) ? len : -1;
            return 0;
        }
        case ECS_SYSCALL_FREAD:
        {
            /* stdin/文件均未实现 → 空串 */
            ecs_vm_ret_str(g_vm, ret, NULL, 0);
            return 0;
        }
        case ECS_SYSCALL_ALERT:
            return 0;   /* no-op（静默忽略） */
        case ECS_SYSCALL_ARG:
        {
            int32_t i = args[0].i32;
            ret_str_ascii(ret, (i >= 0 && i < g_nargs && g_args) ? g_args[i] : "");
            return 0;
        }
        case ECS_SYSCALL_ENV:
        {
            const uint16_t *u = NULL;
            int32_t len = ecs_vm_arg_str(g_vm, args[0], &u);
            char key[512];
            int32_t n = 0;
            if (u)
                for (; n < len && n < 511; n++)
                    key[n] = u[n] < 128 ? (char)u[n] : '?';
            key[n] = 0;
            ret_str_ascii(ret, getenv(key) ? getenv(key) : "");
            return 0;
        }
        case ECS_SYSCALL_APP:
            ret_str_ascii(ret, "");   /* 无 app_dir → 空串 */
            return 0;
        case ECS_SYSCALL_TIME:
            ret->tag = ECS_INT;
            ret->i32 = 0;   /* 单片机：恒 0 */
            return 0;
        case ECS_SYSCALL_BEEP:
            return 0;   /* no-op（静默忽略） */
        case ECS_SYSCALL_REBOOT:
            return 0;   /* 当前不实现：静默跳过 */
        case ECS_SYSCALL_AMIIBO:
            if (args[0].i32 >= 0 && args[0].i32 <= 19)   /* S-13：槽位 0–19，越界静默 */
                trace_event("AMIIBO %d", (int)args[0].i32);
            return 0;   /* 无接收槽：任何宿主都不写寄存器 */
        case ECS_SYSCALL_OCR_CONF:
        case ECS_SYSCALL_FOPEN:
        case ECS_SYSCALL_FCLOSE:
        case ECS_SYSCALL_FEOF:
        case ECS_SYSCALL_FILE_EXISTS:
            return 1;   /* 未实现 → ECS_ERR_NOSUCHNATIVE */
        default:
            return 1;
    }
}

static int sigint_seen = 0;

static int vm_cancel_requested(void) { return sigint_seen; }

/* 错误码符号名（docs/VM2.md §6.3：池耗尽等须以可归因的符号名呈现） */
static const char *err_name(int rc)
{
    switch (rc)
    {
        case ECS_ERR_IMAGE: return "IMAGE";
        case ECS_ERR_OPCODE: return "OPCODE";
        case ECS_ERR_SLOT: return "SLOT";
        case ECS_ERR_TYPE: return "TYPE";
        case ECS_ERR_INDEX: return "INDEX";
        case ECS_ERR_DIVZERO: return "DIVZERO";
        case ECS_ERR_DEPTH: return "DEPTH";
        case ECS_ERR_NOSUCHNATIVE: return "NOSUCHNATIVE";
        case ECS_ERR_HOST: return "HOST";
        case ECS_ERR_OOM: return "OOM";
        case ECS_ERR_IL: return "IL";
        case ECS_ERR_FEAT: return "FEAT";
        case ECS_ERR_SECTION: return "SECTION";
        case ECS_ERR_UNSUPPORTED: return "UNSUPPORTED";
        case ECS_ERR_CRC: return "CRC";
        case ECS_ERR_POOL: return "POOL";
        case ECS_WAITING: return "WAITING";
        default: return "?";
    }
}

/* ---- 实例容量度量（容量门禁 / docs/VmBudget.md 预算自检；不执行镜像） ---- */
static int print_meminfo(void)
{
    ecs_vm_meminfo mi;
    ecs_vm_query_meminfo(&mi);
    printf("instance=%" PRIu64 " host=%" PRIu64 " arena=%" PRIu64 " frame_seg=%" PRIu64
           " obj_seg=%" PRIu64 " obj_block=%u obj_block_count=%u value=%u\n",
           (uint64_t)mi.instance_bytes, (uint64_t)mi.host_bytes, (uint64_t)mi.arena_bytes,
           (uint64_t)mi.frame_seg_bytes, (uint64_t)mi.obj_seg_bytes,
           mi.obj_block_bytes, mi.obj_block_count, mi.value_bytes);
    return 0;
}

/* ecs_io 适配：stdio 随机访问读（seek + read）——EEPROM/flash/NVS 来源按同型适配 */
static uint32_t file_io_read(void *ud, uint32_t offset, uint8_t *out, uint32_t len)
{
    FILE *f = (FILE *)ud;
    if (fseek(f, (long)offset, SEEK_SET) != 0)
        return 0;
    return (uint32_t)fread(out, 1, (size_t)len, f);
}

int main(int argc, char **argv)
{
    if (argc == 2 && strcmp(argv[1], "--mem") == 0)
        return print_meminfo();
    if (argc < 3 || strcmp(argv[1], "run") != 0)
    {
        fprintf(stderr, "用法: ecs-vm run image.ecx [--io] [--trace] [--print] [--strict-caps] [-- arg0...]\n");
        return 2;
    }
    const char *imagePath = argv[2];
    int useIo = 0;
    const char *scriptArgs[64];
    int nargs = 0;
    g_trace = 0;
    int pcPrint = 0;   /* PC 验证模式：启用 PRINT 输出通道（单片机构建缺省关，静默返 len） */
    int strictCaps = 0;   /* S-21 strict_caps（缺省 0 = 缺省值降级） */
    for (int i = 3; i < argc; i++)
    {
        if (strcmp(argv[i], "--trace") == 0)
            g_trace = 1;
        else if (strcmp(argv[i], "--print") == 0)
            pcPrint = 1;
        else if (strcmp(argv[i], "--io") == 0)
            useIo = 1;
        else if (strcmp(argv[i], "--strict-caps") == 0)
            strictCaps = 1;   /* S-21 严格档：feats 加载期校验 + miss 响亮（迁移保底/诊断） */
        else if (strcmp(argv[i], "--") == 0)
        {
            for (int j = i + 1; j < argc && nargs < 64; j++)
                scriptArgs[nargs++] = argv[j];
            break;
        }
    }

    FILE *f = fopen(imagePath, "rb");
    if (!f)
    {
        fprintf(stderr, "无法打开镜像: %s\n", imagePath);
        return 2;
    }
    fseek(f, 0, SEEK_END);
    long len = ftell(f);
    fseek(f, 0, SEEK_SET);
    uint8_t *image = (uint8_t *)malloc(len > 0 ? (size_t)len : 1);
    if (!image || fread(image, 1, (size_t)len, f) != (size_t)len)
    {
        fprintf(stderr, "镜像读取失败\n");
        fclose(f);
        free(image);
        return 2;
    }

    /* 参考宿主装配：L1 域操作回调（wait/key/stick + trace）+ L2 syscall 桩 + feats。 */
    ecs_host host;
    memset(&host, 0, sizeof(host));
    host.feats = ECS_FEAT_FILE;     /* 桩覆盖文件族 syscall 的"静默/默认值"行为 */
    host.strict_caps = strictCaps;  /* S-21：能力缺失走缺省值表；--strict-caps 恢复响亮 */
    host.args = scriptArgs;
    host.nargs = nargs;
    host.wait_ms = h_wait;
    host.key = h_key;
    host.key_state = h_key_state;
    host.stick_set = h_stick_set;
    host.stick_click = h_stick_click;
    host.syscall = h_syscall;
    /* native（L3 采集洞/FFI/ENCODE/JQ）：缺省 NULL → 未实现 */

    g_print_channel = pcPrint;
    g_args = scriptArgs;
    g_nargs = nargs;

    ecs_vm *vm = ecs_vm_new(&host);
    g_vm = vm;
    int rc;
    if (useIo)
    {
        /* 经 ecs_io 读取器加载（随机访问 read 回调；宿主以 stdio seek 实现——
         * EEPROM/内部 flash/NVS 等来源按同型 read 适配） */
        ecs_io io;
        io.ud = f;
        io.size = (uint32_t)len;
        io.read = file_io_read;
        rc = ecs_vm_load_io(vm, &io);
    }
    else
    {
        rc = ecs_vm_load(vm, image, (size_t)len);
    }
    fclose(f);
    if (rc != ECS_OK)
    {
        fprintf(stderr, "镜像校验失败: ECS_ERR=%d\n", rc);
        ecs_vm_free(vm);
        free(image);
        return rc;
    }

    /* 步数预算耗尽（ECS_YIELD）时续跑，长脚本完整执行；CANCELLED/错误即出 */
    do
    {
        rc = ecs_vm_run(vm);
    } while ((rc == ECS_YIELD || rc == ECS_WAITING) && !vm_cancel_requested());
    if (rc != ECS_OK && rc != ECS_YIELD && rc != ECS_CANCELLED && rc != ECS_WAITING)
    {
        int32_t ef, pc;
        ecs_vm_error_location(vm, &ef, &pc);
        fprintf(stderr, "执行错误: ECS_ERR=%d(%s) func=%d pc=%d\n", rc, err_name(rc), ef, pc);
    }

    ecs_vm_free(vm);
    free(image);
    return rc;
}
