/*
 * vmn_vm.h - VMN1 C interpreter public interface (C99, MCU-portable).
 *
 * Image format and ISA: docs/VMNext.md.
 *   8-byte little-endian header:
 *     u16 text_bytes, u16 data_bytes, u16 stack_bytes, u16 data_init_bytes
 *   payload: text_bytes of .text (4-byte fixed instructions) followed by
 *   data_init_bytes of initial .data bytes. Entry PC is .text offset 0.
 *   RAM = [0, data_bytes) globals + [data_bytes, data_bytes+stack_bytes) stack;
 *   initial sp = data_bytes + stack_bytes (must be 8-byte aligned).
 *
 * The core performs no heap allocation and uses no stdio/POSIX headers; the
 * caller supplies the RAM buffer and optional host callbacks, so the same
 * source can be compiled into MCU firmware.
 */
#ifndef VMN_VM_H
#define VMN_VM_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Status codes. VMN_OK=0, VMN_DONE=4 (HALT, docs/VMNext.md 3.1).
 * All other values are errors; CLI exits 0 on VMN_DONE and non-zero otherwise. */
enum
{
    VMN_OK = 0,
    VMN_ERR_IMAGE = 1,
    VMN_ERR_OPCODE = 2,
    VMN_ERR_PC = 3,
    VMN_DONE = 4,
    VMN_ERR_MEM = 5,
    VMN_ERR_ALIGN = 6,
    VMN_ERR_REG = 7,
    VMN_ERR_DIVZERO = 8,
    VMN_ERR_STEPS = 9,
    VMN_ERR_UNSUPPORTED = 10,
    VMN_ERR_ARG = 11,
    VMN_ERR_HOST = 12
};

/* Host event / syscall callbacks. Any callback may be NULL (silent no-op);
 * SYS_RAND/SYS_TIME return 0 when their callback is NULL.
 * stick_set(stick_click) side: 0 = LS, 1 = RS; x,y,ms are 32-bit. */
typedef struct vmn_host
{
    void *ud;
    void (*wait_ms)(void *ud, int32_t ms);
    void (*key)(void *ud, uint8_t key, int32_t dur_ms);
    void (*key_state)(void *ud, uint8_t key, int down);
    void (*stick_set)(void *ud, uint8_t side, int32_t x, int32_t y);
    void (*stick_click)(void *ud, uint8_t side, int32_t x, int32_t y, int32_t dur_ms);
    void (*amiibo)(void *ud, int32_t slot);
    uint32_t (*rand)(void *ud, uint32_t max);
    uint32_t (*time_ms)(void *ud);
} vmn_host;

#define VMN_REG_COUNT 32

typedef struct vmn_vm
{
    uint32_t regs[VMN_REG_COUNT];
    uint32_t pc;             /* byte offset in .text */
    uint32_t sp;             /* byte offset in RAM */
    uint64_t steps;          /* executed instruction count */
    uint64_t max_steps;      /* 0 = unlimited */
    uint32_t text_bytes;
    uint32_t data_bytes;
    uint32_t stack_bytes;
    uint32_t data_init_bytes;
    uint32_t ram_bytes;      /* data_bytes + stack_bytes */
    const uint8_t *text;     /* borrowed from image, valid for VM lifetime */
    const uint8_t *data_init;/* borrowed from image, valid for VM lifetime */
    uint8_t *ram;            /* caller buffer of at least ram_bytes bytes */
    vmn_host host;
    uint32_t error_pc;       /* .text byte offset of the failing instruction */
} vmn_vm;

/* Parse the 8-byte header and validate text/data_init availability.
 * Returns VMN_OK or VMN_ERR_IMAGE. */
int vmn_header_parse(const uint8_t *image, size_t image_len,
                     uint32_t *text_bytes, uint32_t *data_bytes,
                     uint32_t *stack_bytes, uint32_t *data_init_bytes);

/* Required RAM buffer size (data_bytes + stack_bytes), or 0 on invalid header. */
uint32_t vmn_ram_size(const uint8_t *image, size_t image_len);

/* Bind a validated image and caller-owned RAM buffer. The image buffer must
 * stay alive until execution finishes; ram must have at least ram_bytes bytes.
 * Returns VMN_OK or VMN_ERR_IMAGE. */
int vmn_init(vmn_vm *vm, const uint8_t *image, size_t image_len,
             uint8_t *ram, size_t ram_len, const vmn_host *host);

/* Step limit (0 = unlimited). */
void vmn_set_max_steps(vmn_vm *vm, uint64_t max_steps);

/* Execute exactly one instruction: VMN_OK while running, VMN_DONE on HALT,
 * or a VMN_ERR_* code. */
int vmn_step(vmn_vm *vm);

/* Run until HALT, an error, or max_steps exhaustion (VMN_ERR_STEPS). */
int vmn_run(vmn_vm *vm);

/* Human-readable status name (e.g. "DONE", "OPCODE"). */
const char *vmn_error_name(int rc);

#ifdef __cplusplus
}
#endif

#endif /* VMN_VM_H */
