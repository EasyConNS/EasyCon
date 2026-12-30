/*
 * vmn_main.c - VMN1 standalone CLI / host trace glue.
 *
 *   vmn-vm run <image.vmn> [--print] [--trace] [--max-steps N] [-- arg0 arg1...]
 *
 * --print is accepted for harness parity (VMN1 has no PRINT opcode).
 * --trace writes legacy domain-event TSV lines to stderr:
 *   WAIT <ms>, KEY <key> <dur>, KEYST <key> <down>,
 *   STICK <side> <x> <y>, STICKC <side> <x> <y> <dur>, AMIIBO <slot>
 * Exit code: 0 on HALT (VMN_DONE), non-zero on error.
 */
#include "vmn_vm.h"

#include <errno.h>
#include <limits.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

static int g_trace = 0;
static uint32_t g_rng = 0x12345678u;
static clock_t g_start_clock = 0;

static void trace_event(const char *fmt, ...)
{
    if (!g_trace) return;
    va_list ap;
    va_start(ap, fmt);
    vfprintf(stderr, fmt, ap);
    va_end(ap);
    fputc('\n', stderr);
}

static void h_wait(void *ud, int32_t ms)
{
    (void)ud;
    trace_event("WAIT %d", ms);
}

static void h_key(void *ud, uint8_t key, int32_t dur_ms)
{
    (void)ud;
    trace_event("KEY %d %d", (int)key, dur_ms);
}

static void h_key_state(void *ud, uint8_t key, int down)
{
    (void)ud;
    trace_event("KEYST %d %d", (int)key, down);
}

static void h_stick_set(void *ud, uint8_t side, int32_t x, int32_t y)
{
    (void)ud;
    trace_event("STICK %d %d %d", (int)side, x, y);
}

static void h_stick_click(void *ud, uint8_t side, int32_t x, int32_t y, int32_t dur_ms)
{
    (void)ud;
    trace_event("STICKC %d %d %d %d", (int)side, x, y, dur_ms);
}

static void h_amiibo(void *ud, int32_t slot)
{
    (void)ud;
    /* Match PC host contract: slots outside 0..=19 are ignored. */
    if (slot >= 0 && slot <= 19) trace_event("AMIIBO %d", slot);
}

static uint32_t h_rand(void *ud, uint32_t max)
{
    (void)ud;
    if (max == 0u) return 0u;
    g_rng = g_rng * 1664525u + 1013904223u;
    return g_rng % max;
}

static uint32_t h_time_ms(void *ud)
{
    (void)ud;
    double ms = (double)(clock() - g_start_clock) * 1000.0 / (double)CLOCKS_PER_SEC;
    if (ms < 0.0) return 0u;
    if (ms > 4294967295.0) return 0xFFFFFFFFu;
    return (uint32_t)ms;
}

int main(int argc, char **argv)
{
    if (argc < 3 || strcmp(argv[1], "run") != 0)
    {
        fprintf(stderr, "usage: vmn-vm run <image.vmn> [--print] [--trace] "
                        "[--max-steps N] [-- arg0 arg1...]\n");
        return 2;
    }
    const char *image_path = argv[2];
    uint64_t max_steps = 10000000u; /* 0 = unlimited */
    for (int i = 3; i < argc; i++)
    {
        if (strcmp(argv[i], "--trace") == 0)
            g_trace = 1;
        else if (strcmp(argv[i], "--print") == 0)
            ; /* no-op: harness parity */
        else if (strcmp(argv[i], "--max-steps") == 0)
        {
            if (i + 1 >= argc)
            {
                fprintf(stderr, "vmn-vm: --max-steps requires a value\n");
                return 2;
            }
            errno = 0;
            char *end = NULL;
            unsigned long long v = strtoull(argv[++i], &end, 10);
            if (errno != 0 || !end || *end != '\0' || argv[i][0] == '-')
            {
                fprintf(stderr, "vmn-vm: invalid --max-steps value: %s\n", argv[i]);
                return 2;
            }
            max_steps = (uint64_t)v;
        }
        else if (strcmp(argv[i], "--") == 0)
            break; /* script args accepted for parity; SYS ARG is reserved */
        else
        {
            fprintf(stderr, "vmn-vm: unknown option: %s\n", argv[i]);
            return 2;
        }
    }

    FILE *f = fopen(image_path, "rb");
    if (!f)
    {
        fprintf(stderr, "vmn-vm: cannot open image: %s\n", image_path);
        return 2;
    }
    if (fseek(f, 0, SEEK_END) != 0)
    {
        fprintf(stderr, "vmn-vm: seek failed\n");
        fclose(f);
        return 2;
    }
    long len = ftell(f);
    if (len < 0 || fseek(f, 0, SEEK_SET) != 0)
    {
        fprintf(stderr, "vmn-vm: tell/seek failed\n");
        fclose(f);
        return 2;
    }
    uint8_t *image = (uint8_t *)malloc((size_t)len > 0u ? (size_t)len : 1u);
    if (!image || ((size_t)len > 0u && fread(image, 1, (size_t)len, f) != (size_t)len))
    {
        fprintf(stderr, "vmn-vm: image read failed\n");
        fclose(f);
        free(image);
        return 2;
    }
    fclose(f);

    uint32_t ram_bytes = vmn_ram_size(image, (size_t)len);
    if (ram_bytes == 0u)
    {
        fprintf(stderr, "vmn-vm: invalid image header\n");
        free(image);
        return VMN_ERR_IMAGE;
    }
    uint8_t *ram = (uint8_t *)malloc((size_t)ram_bytes);
    if (!ram)
    {
        fprintf(stderr, "vmn-vm: out of memory\n");
        free(image);
        return 2;
    }

    vmn_host host;
    memset(&host, 0, sizeof(host));
    host.wait_ms = h_wait;
    host.key = h_key;
    host.key_state = h_key_state;
    host.stick_set = h_stick_set;
    host.stick_click = h_stick_click;
    host.amiibo = h_amiibo;
    host.rand = h_rand;
    host.time_ms = h_time_ms;

    vmn_vm vm;
    int rc = vmn_init(&vm, image, (size_t)len, ram, (size_t)ram_bytes, &host);
    if (rc != VMN_OK)
    {
        fprintf(stderr, "vmn-vm: invalid image header\n");
        free(ram);
        free(image);
        return rc;
    }
    vmn_set_max_steps(&vm, max_steps);
    g_start_clock = clock();
    rc = vmn_run(&vm);
    if (rc != VMN_DONE)
    {
        if (rc == VMN_ERR_STEPS)
            fprintf(stderr, "vmn-vm: step limit reached (%llu) pc=%u\n",
                    (unsigned long long)max_steps, (unsigned)vm.error_pc);
        else
            fprintf(stderr, "vmn-vm: execution error: %s (rc=%d) pc=%u\n",
                    vmn_error_name(rc), rc, (unsigned)vm.error_pc);
    }

    free(ram);
    free(image);
    return rc == VMN_DONE ? 0 : rc;
}
