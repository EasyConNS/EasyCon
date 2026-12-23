/* ECS lean bytecode VM (C99) — register-based, fixed-length (ECL2).
 *
 * Reads the ECL2 wire format produced by easycon-ecs-run's encode.rs and
 * executes it with the same semantics as the PC TreeWalk (interp.rs), so the
 * two can be differential-tested. Every instruction is exactly 4 bytes
 * [opcode, a, b, c]; jump targets are instruction indices. Each frame owns a
 * register file; user functions use numeric Call/Ret (args copied into the
 * callee's low registers, return value written back to the caller's destination
 * register). Globals are shared across frames.
 *
 * MCU port: execution is split into load_image(buf, len) + run() + output.
 * On the MCU the ECL2 image lives in a dedicated flash block; load_image takes
 * the block as a plain (pointer, length) buffer — memory-mapped flash (XIP) or
 * a RAM copy — with no file I/O involved. main() below is only the PC harness:
 * read file -> load_image -> run -> emit the P/A/E stream. Firmware replaces
 * main()/the output sink with its own host hooks (pad/wait/beep) and RNG.
 *
 * Output is a parseable stream:
 *   P\t<print line>      A\t<alert line>      E\t<event line>
 * Events are emitted in golden group order KEY,KEYST,STICK,STICKC,WAIT,AMIIBO.
 * PRINT/ALERT/BEEP are elided from MCU bytecode (no console/buzzer); TIME is a
 * syscall returning elapsed milliseconds (firmware supplies its own tick source).
 *
 * Values use deep-copy (value) semantics to match the Rust interpreter.
 * Memory is intentionally not freed (short-lived process; bounded by ops).
 */
#define _GNU_SOURCE
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <stdarg.h>
#include <stdint.h>
#include <ctype.h>
#include <math.h>
#include <time.h>

/* ---- ECL2 syscall ABI ----
 * Keep in sync with ecs-run/src/lean.rs `syscall` module (dense, append-only,
 * never recycle). Wire opcode = 60 + num; an unallocated num faults. The Rust
 * decode guard derives from syscall::MAX; mirror that upper bound here. */
#define ECS_SYS_TIME 1
#define ECS_SYS_AMIIBO 2
#define ECS_SYSCALL_MAX 2

/* ---- value ---- */
enum { V_INT = 0, V_DOUBLE, V_STR, V_BOOL, V_VOID, V_ARRAY, V_STRUCT };
typedef struct Value Value;
typedef struct { char *name; Value *val; } Field;
struct Value {
    int tag;
    int32_t i;
    double d;
    int b;
    char *s; size_t slen;
    Value *items; size_t alen, acap;
    char *sname; Field *fields; size_t nfields;
};

static void *xmalloc(size_t n) { void *p = malloc(n ? n : 1); if (!p) { fprintf(stderr, "oom\n"); exit(2); } return p; }
static char *xstrdup(const char *s, size_t n) { char *p = xmalloc(n + 1); memcpy(p, s, n); p[n] = 0; return p; }

static Value v_int(int32_t x) { Value v; memset(&v, 0, sizeof v); v.tag = V_INT; v.i = x; return v; }
static Value v_double(double x) { Value v; memset(&v, 0, sizeof v); v.tag = V_DOUBLE; v.d = x; return v; }
static Value v_bool(int x) { Value v; memset(&v, 0, sizeof v); v.tag = V_BOOL; v.b = x ? 1 : 0; return v; }
static Value v_void(void) { Value v; memset(&v, 0, sizeof v); v.tag = V_VOID; return v; }
static Value v_str(const char *s, size_t n) { Value v; memset(&v, 0, sizeof v); v.tag = V_STR; v.s = xstrdup(s, n); v.slen = n; return v; }

static Value value_copy(const Value *src);
static void arr_push(Value *a, Value v) {
    if (a->alen == a->acap) { a->acap = a->acap ? a->acap * 2 : 8; a->items = realloc(a->items, a->acap * sizeof(Value)); }
    a->items[a->alen++] = v;
}
static Value value_copy(const Value *src) {
    Value v = *src;
    if (src->tag == V_STR) v.s = xstrdup(src->s, src->slen);
    else if (src->tag == V_ARRAY) {
        v.items = NULL; v.alen = v.acap = 0;
        for (size_t k = 0; k < src->alen; k++) { Value c = value_copy(&src->items[k]); arr_push(&v, c); }
    } else if (src->tag == V_STRUCT) {
        v.sname = xstrdup(src->sname, strlen(src->sname));
        v.fields = xmalloc(src->nfields * sizeof(Field));
        for (size_t k = 0; k < src->nfields; k++) {
            v.fields[k].name = xstrdup(src->fields[k].name, strlen(src->fields[k].name));
            v.fields[k].val = xmalloc(sizeof(Value));
            *v.fields[k].val = value_copy(src->fields[k].val);
        }
    }
    return v;
}

static int truthy(const Value *v) {
    switch (v->tag) {
        case V_INT: return v->i != 0;
        case V_DOUBLE: return v->d != 0.0;
        case V_BOOL: return v->b;
        case V_STR: return v->slen != 0;
        case V_ARRAY: return v->alen != 0;
        case V_STRUCT: return 1;
        default: return 0;
    }
}
static int as_int(const Value *v, int32_t *out) {
    if (v->tag == V_INT) { *out = v->i; return 1; }
    if (v->tag == V_BOOL) { *out = v->b; return 1; }
    if (v->tag == V_DOUBLE) { *out = (int32_t)v->d; return 1; }
    return 0;
}

/* ---- display ---- */
static void fmt_double(double f, char *out, size_t cap) {
    if (isfinite(f) && f == floor(f) && fabs(f) < 1e15) {
        snprintf(out, cap, "%lld", (long long)f);
    } else {
        for (int prec = 1; prec <= 17; prec++) {
            snprintf(out, cap, "%.*g", prec, f);
            if (strtod(out, NULL) == f) break;
        }
    }
}
/* dynamic string buffer */
typedef struct { char *p; size_t len, cap; } Buf;
static void buf_putc(Buf *b, char c) { if (b->len + 1 >= b->cap) { b->cap = b->cap ? b->cap * 2 : 64; b->p = realloc(b->p, b->cap); } b->p[b->len++] = c; }
static void buf_puts(Buf *b, const char *s, size_t n) { for (size_t k = 0; k < n; k++) buf_putc(b, s[k]); }
static void buf_cstr(Buf *b, const char *s) { buf_puts(b, s, strlen(s)); }
static void display(const Value *v, int nested, Buf *b);
static void display_scalar(const Value *v, Buf *b) {
    char tmp[64];
    switch (v->tag) {
        case V_INT: snprintf(tmp, sizeof tmp, "%d", (int)v->i); buf_cstr(b, tmp); break;
        case V_DOUBLE: fmt_double(v->d, tmp, sizeof tmp); buf_cstr(b, tmp); break;
        case V_STR: buf_puts(b, v->s, v->slen); break;
        case V_BOOL: buf_cstr(b, v->b ? "true" : "false"); break;
        default: break;
    }
}
static void display(const Value *v, int nested, Buf *b) {
    if (v->tag == V_ARRAY) {
        buf_putc(b, '[');
        for (size_t k = 0; k < v->alen; k++) { if (k) buf_cstr(b, ", "); display(&v->items[k], 1, b); }
        buf_putc(b, ']');
    } else if (v->tag == V_STRUCT) {
        buf_cstr(b, "struct:"); buf_cstr(b, v->sname);
    } else if (v->tag == V_VOID) {
        if (nested) buf_cstr(b, "void");
    } else display_scalar(v, b);
}
static char *to_display(const Value *v) { Buf b = {0}; display(v, 0, &b); buf_putc(&b, 0); return b.p ? b.p : xstrdup("", 0); }

/* ---- wire reader ---- */
typedef struct { const uint8_t *p; size_t pos, len; } Reader;
/* Bounds guard: a truncated/corrupt image (e.g. a bad flash block) must fail
 * loudly instead of reading past the buffer. */
static void rd_need(Reader *r, size_t n) {
    if (r->pos + n > r->len) { fprintf(stderr, "truncated image\n"); exit(2); }
}
static uint8_t rd_u8(Reader *r) { rd_need(r, 1); return r->p[r->pos++]; }
static uint16_t rd_u16(Reader *r) { rd_need(r, 2); uint16_t v = (uint16_t)(r->p[r->pos] | (r->p[r->pos + 1] << 8)); r->pos += 2; return v; }
static uint32_t rd_u32(Reader *r) { rd_need(r, 4); uint32_t v = (uint32_t)r->p[r->pos] | ((uint32_t)r->p[r->pos + 1] << 8) | ((uint32_t)r->p[r->pos + 2] << 16) | ((uint32_t)r->p[r->pos + 3] << 24); r->pos += 4; return v; }
static char *rd_str(Reader *r) { uint16_t n = rd_u16(r); rd_need(r, n); char *s = xstrdup((const char *)r->p + r->pos, n); r->pos += n; return s; }
static Value rd_value(Reader *r) {
    uint8_t t = rd_u8(r);
    switch (t) {
        case V_INT: return v_int((int32_t)rd_u32(r));
        case V_DOUBLE: { rd_need(r, 8); double d; memcpy(&d, r->p + r->pos, 8); r->pos += 8; return v_double(d); }
        case V_STR: { uint16_t n = rd_u16(r); rd_need(r, n); Value v = v_str((const char *)r->p + r->pos, n); r->pos += n; return v; }
        case V_BOOL: return v_bool(rd_u8(r));
        case V_VOID: return v_void();
        case V_ARRAY: { uint16_t n = rd_u16(r); Value v; memset(&v, 0, sizeof v); v.tag = V_ARRAY; for (uint16_t k = 0; k < n; k++) { Value e = rd_value(r); arr_push(&v, e); } return v; }
        case V_STRUCT: { Value v; memset(&v, 0, sizeof v); v.tag = V_STRUCT; v.sname = rd_str(r); uint16_t n = rd_u16(r); v.fields = xmalloc(n * sizeof(Field)); v.nfields = n; for (uint16_t k = 0; k < n; k++) { v.fields[k].name = rd_str(r); v.fields[k].val = xmalloc(sizeof(Value)); *v.fields[k].val = rd_value(r); } return v; }
        default: fprintf(stderr, "bad value tag %d\n", t); exit(2);
    }
}

/* ---- image ---- */
typedef struct { char *tname; int shape; uint16_t fixed; } FType;
typedef struct { char *name; FType type; } SFieldDef;
typedef struct { char *name; SFieldDef *fields; size_t nfields; } StructDef;
typedef struct { uint16_t arity, num_regs; const uint8_t *code; uint32_t ninstr; } Func;

static StructDef *g_structs; static size_t g_nstructs;
static Value *g_consts; static size_t g_nconsts;
static Func *g_funcs; static size_t g_nfuncs;
static Value *g_globals; static size_t g_nglobals;
static char **g_names; static size_t g_nnames;

/* RAND uses the C library rand() directly — no sequence alignment with the PC
 * host. The contract is the range [0, max), not a specific sequence. */

static int find_struct(const char *name) { for (size_t k = 0; k < g_nstructs; k++) if (strcmp(g_structs[k].name, name) == 0) return (int)k; return -1; }
static Value default_scalar(const char *tname);
static Value init_struct(int sid) {
    StructDef *d = &g_structs[sid];
    Value v; memset(&v, 0, sizeof v); v.tag = V_STRUCT; v.sname = xstrdup(d->name, strlen(d->name));
    v.fields = xmalloc(d->nfields * sizeof(Field)); v.nfields = d->nfields;
    for (size_t k = 0; k < d->nfields; k++) {
        v.fields[k].name = xstrdup(d->fields[k].name, strlen(d->fields[k].name));
        v.fields[k].val = xmalloc(sizeof(Value));
        FType *ft = &d->fields[k].type;
        if (ft->shape == 0) *v.fields[k].val = default_scalar(ft->tname);
        else if (ft->shape == 1) { Value a; memset(&a, 0, sizeof a); a.tag = V_ARRAY; *v.fields[k].val = a; }
        else { Value a; memset(&a, 0, sizeof a); a.tag = V_ARRAY; Value e = default_scalar(ft->tname); for (uint16_t j = 0; j < ft->fixed; j++) { Value c = value_copy(&e); arr_push(&a, c); } *v.fields[k].val = a; }
    }
    return v;
}
static Value default_scalar(const char *tname) {
    int sid = find_struct(tname);
    if (sid >= 0) return init_struct(sid);
    if (strcasecmp(tname, "INT") == 0 || strcasecmp(tname, "UINT") == 0 || strcasecmp(tname, "BYTE") == 0) return v_int(0);
    if (strcasecmp(tname, "DOUBLE") == 0) return v_double(0.0);
    if (strcasecmp(tname, "STRING") == 0) return v_str("", 0);
    if (strcasecmp(tname, "BOOL") == 0) return v_bool(0);
    return v_void();
}

/* ---- event recording (PRINT/ALERT are elided from MCU bytecode: no console) ---- */
typedef struct { int group; char *line; } Event;
static Event *g_events; static size_t g_nevents, g_evcap;
static void ev_push(int group, char *line) { if (g_nevents == g_evcap) { g_evcap = g_evcap ? g_evcap * 2 : 32; g_events = realloc(g_events, g_evcap * sizeof(Event)); } g_events[g_nevents].group = group; g_events[g_nevents].line = line; g_nevents++; }
static char *ev_fmt(const char *fmt, ...) { va_list ap; va_start(ap, fmt); char tmp[256]; vsnprintf(tmp, sizeof tmp, fmt, ap); va_end(ap); return xstrdup(tmp, strlen(tmp)); }

static void fail(const char *msg) { fprintf(stderr, "runtime: %s\n", msg); exit(3); }

/* Monotonic clock for the TIME syscall (elapsed ms since run() started). The PC
 * reference stub uses CLOCK_MONOTONIC; MCU firmware replaces this with its tick
 * source. Values are not sequence-aligned with the PC host (like RAND). */
static struct timespec g_start;
static int32_t elapsed_ms(void) {
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    int64_t ms = (int64_t)(now.tv_sec - g_start.tv_sec) * 1000
               + (now.tv_nsec - g_start.tv_nsec) / 1000000;
    return (int32_t)ms;
}

/* ---- frames (register files) ---- */
typedef struct { int func; uint32_t ip; Value *regs; uint8_t ret_dst; } Frame;
static Frame *g_frames; static size_t g_nf, g_fcap;
static Frame *top(void) { return &g_frames[g_nf - 1]; }
static void frame_push(int func, uint8_t ret_dst) {
    if (g_nf == g_fcap) { g_fcap = g_fcap ? g_fcap * 2 : 16; g_frames = realloc(g_frames, g_fcap * sizeof(Frame)); }
    Frame *f = &g_frames[g_nf++];
    f->func = func; f->ip = 0; f->ret_dst = ret_dst;
    f->regs = xmalloc(g_funcs[func].num_regs * sizeof(Value));
    for (uint16_t k = 0; k < g_funcs[func].num_regs; k++) f->regs[k] = v_void();
}
/* deep-copy read of a register (value semantics: reads clone, like the PC path) */
static Value reg_val(uint8_t r) { return value_copy(&top()->regs[r]); }
static int32_t reg_int(uint8_t r) { int32_t x; if (!as_int(&top()->regs[r], &x)) fail("expected int"); return x; }

/* binary op on two values (matches Interp::eval_binary) */
static Value binary(int op, Value l, Value r);
static Value float_binary(int op, double a, double b) {
    switch (op) {
        case 0: return v_double(a + b);
        case 1: return v_double(a - b);
        case 2: return v_double(a * b);
        case 3: if (b == 0.0) fail("division by zero"); return v_double(a / b);
        case 5: if (b == 0.0) fail("division by zero"); return v_double(fmod(a, b));
        case 11: return v_bool(a == b);
        case 12: return v_bool(a != b);
        case 13: return v_bool(a < b);
        case 14: return v_bool(a <= b);
        case 15: return v_bool(a > b);
        case 16: return v_bool(a >= b);
        default: fail("binary op not supported for DOUBLE"); return v_void();
    }
}
static int value_eq(const Value *a, const Value *b) {
    if (a->tag != b->tag) return 0;
    switch (a->tag) {
        case V_INT: return a->i == b->i;
        case V_DOUBLE: return a->d == b->d;
        case V_BOOL: return a->b == b->b;
        case V_STR: return a->slen == b->slen && memcmp(a->s, b->s, a->slen) == 0;
        case V_VOID: return 1;
        case V_ARRAY: if (a->alen != b->alen) return 0; for (size_t k = 0; k < a->alen; k++) if (!value_eq(&a->items[k], &b->items[k])) return 0; return 1;
        default: return 0;
    }
}
static Value binary(int op, Value l, Value r) {
    /* & on strings concatenates */
    if (op == 6 && (l.tag == V_STR || r.tag == V_STR)) {
        char *ls = to_display(&l), *rs = to_display(&r);
        Buf b = {0}; buf_cstr(&b, ls); buf_cstr(&b, rs); buf_putc(&b, 0);
        return v_str(b.p, b.len - 1);
    }
    if (op == 19) { /* in */
        if (l.tag == V_STR && r.tag == V_STR) return v_bool(memmem(r.s, r.slen, l.s, l.slen) != NULL);
        if (r.tag == V_ARRAY) { for (size_t k = 0; k < r.alen; k++) if (value_eq(&l, &r.items[k])) return v_bool(1); return v_bool(0); }
        fail("'in' not defined");
    }
    if (op == 0 && l.tag == V_ARRAY && r.tag == V_ARRAY) {
        Value v; memset(&v, 0, sizeof v); v.tag = V_ARRAY;
        for (size_t k = 0; k < l.alen; k++) { Value c = value_copy(&l.items[k]); arr_push(&v, c); }
        for (size_t k = 0; k < r.alen; k++) { Value c = value_copy(&r.items[k]); arr_push(&v, c); }
        return v;
    }
    if (l.tag == V_DOUBLE || r.tag == V_DOUBLE) {
        double a, b;
        if (l.tag == V_INT) a = l.i; else if (l.tag == V_DOUBLE) a = l.d; else if (l.tag == V_BOOL) a = l.b; else { fail("mixed numeric"); return v_void(); }
        if (r.tag == V_INT) b = r.i; else if (r.tag == V_DOUBLE) b = r.d; else if (r.tag == V_BOOL) b = r.b; else { fail("mixed numeric"); return v_void(); }
        return float_binary(op, a, b);
    }
    if (l.tag == V_INT && r.tag == V_INT) {
        int32_t a = l.i, b = r.i;
        switch (op) {
            case 0: return v_int((int32_t)((uint32_t)a + (uint32_t)b));
            case 1: return v_int((int32_t)((uint32_t)a - (uint32_t)b));
            case 2: return v_int((int32_t)((uint32_t)a * (uint32_t)b));
            case 3: if (b == 0) fail("division by zero"); return v_int(a / b);
            case 4: if (b == 0) fail("division by zero"); return v_int((a + b / 2) / b);
            case 5: if (b == 0) fail("division by zero"); return v_int(a % b);
            case 6: return v_int(a & b);
            case 7: return v_int(a | b);
            case 8: return v_int(a ^ b);
            case 9: return v_int((int32_t)((uint32_t)a << (b & 31)));
            case 10: return v_int((int32_t)((uint32_t)a >> (b & 31)));
            case 11: return v_bool(a == b);
            case 12: return v_bool(a != b);
            case 13: return v_bool(a < b);
            case 14: return v_bool(a <= b);
            case 15: return v_bool(a > b);
            case 16: return v_bool(a >= b);
            case 17: return v_bool(a != 0 && b != 0);
            case 18: return v_bool(a != 0 || b != 0);
            default: fail("'in' requires array/string"); return v_void();
        }
    }
    if (op == 11) return v_bool(value_eq(&l, &r));
    if (op == 12) return v_bool(!value_eq(&l, &r));
    fail("binary op not supported");
    return v_void();
}

static Value unary(int op, Value v) {
    if (op == 0) { if (v.tag == V_INT) return v_int((int32_t)(-(uint32_t)v.i)); if (v.tag == V_DOUBLE) return v_double(-v.d); fail("neg"); }
    if (op == 1) { if (v.tag == V_INT) return v_int(~v.i); fail("bitnot"); }
    if (op == 2) return v_bool(!truthy(&v));
    fail("unary"); return v_void();
}

/* index / slice (match Interp) */
static Value index_value(Value base, Value idx) {
    int32_t i; if (!as_int(&idx, &i)) fail("index must be int");
    if (base.tag == V_ARRAY) { if (i < 0 || (size_t)i >= base.alen) fail("index out of bounds"); return value_copy(&base.items[i]); }
    if (base.tag == V_STR) {
        if (i < 0) fail("string index out of bounds");
        /* nth char (UTF-8 aware) */
        size_t pos = 0; int32_t n = 0;
        while (pos < base.slen && n < i) { unsigned char c = base.s[pos]; pos += (c < 0x80) ? 1 : (c < 0xE0) ? 2 : (c < 0xF0) ? 3 : 4; n++; }
        if (pos >= base.slen) fail("string index out of bounds");
        unsigned char c = base.s[pos]; size_t cl = (c < 0x80) ? 1 : (c < 0xE0) ? 2 : (c < 0xF0) ? 3 : 4;
        return v_str(base.s + pos, cl);
    }
    fail("cannot index"); return v_void();
}
static Value slice_value(Value base, Value lo, Value hi) {
    if (base.tag != V_ARRAY) fail("cannot slice");
    int32_t len = (int32_t)base.alen, start = 0, end = len;
    if (lo.tag != V_VOID) { if (!as_int(&lo, &start)) fail("slice bound int"); }
    if (hi.tag != V_VOID) { if (!as_int(&hi, &end)) fail("slice bound int"); }
    if (start < 0 || end > len || start > end) fail("slice out of bounds");
    Value v; memset(&v, 0, sizeof v); v.tag = V_ARRAY;
    for (int32_t k = start; k < end; k++) { Value c = value_copy(&base.items[k]); arr_push(&v, c); }
    return v;
}

static size_t utf16_len(const char *s, size_t n) {
    size_t pos = 0, count = 0;
    while (pos < n) { unsigned char c = s[pos]; size_t cl; uint32_t cp;
        if (c < 0x80) { cl = 1; cp = c; } else if (c < 0xE0) { cl = 2; cp = c & 0x1F; } else if (c < 0xF0) { cl = 3; cp = c & 0x0F; } else { cl = 4; cp = c & 0x07; }
        for (size_t k = 1; k < cl && pos + k < n; k++) cp = (cp << 6) | (s[pos + k] & 0x3F);
        count += (cp >= 0x10000) ? 2 : 1; pos += cl; }
    return count;
}

/* INT conversion (matches Rust to_int: trim + strict i32 parse for strings) */
static int32_t c_to_int(Value v) {
    if (v.tag == V_INT) return v.i;
    if (v.tag == V_DOUBLE) return (int32_t)v.d;
    if (v.tag == V_BOOL) return v.b;
    if (v.tag == V_STR) {
        size_t start = 0, end = v.slen;
        while (start < end && isspace((unsigned char)v.s[start])) start++;
        while (end > start && isspace((unsigned char)v.s[end - 1])) end--;
        if (start == end) fail("INT cannot parse");
        size_t p = start; int neg = 0;
        if (v.s[p] == '+' || v.s[p] == '-') { neg = v.s[p] == '-'; p++; }
        if (p == end) fail("INT cannot parse");
        int64_t acc = 0;
        for (; p < end; p++) {
            char ch = v.s[p];
            if (ch < '0' || ch > '9') fail("INT cannot parse");
            acc = acc * 10 + (ch - '0');
            if (acc > 2147483648LL) fail("INT overflow");
        }
        int64_t val = neg ? -acc : acc;
        if (val < INT32_MIN || val > INT32_MAX) fail("INT overflow");
        return (int32_t)val;
    }
    fail("INT not defined"); return 0;
}

/* field lookup helpers */
static Value *find_field(Value *s, const char *name) {
    if (s->tag != V_STRUCT) fail("field on non-struct");
    for (size_t j = 0; j < s->nfields; j++) if (strcmp(s->fields[j].name, name) == 0) return s->fields[j].val;
    fail("no field"); return NULL;
}

/* ---- main executor (register-based) ---- */
static void run(void) {
    frame_push(0, 0);
    clock_gettime(CLOCK_MONOTONIC, &g_start);
    uint64_t steps = 0;
    for (;;) {
        if (g_nf == 0) return;
        Frame *f = top();
        Func *fn = &g_funcs[f->func];
        if (f->ip >= fn->ninstr) {
            /* fell off a function without RETURN: void return to caller */
            uint8_t rd = f->ret_dst; g_nf--;
            if (g_nf > 0) top()->regs[rd] = v_void();
            continue;
        }
        const uint8_t *ins = fn->code + (size_t)f->ip * 4;
        uint8_t op = ins[0], a = ins[1], b = ins[2], c = ins[3];
        f->ip++;
        if (++steps > 50000000ULL) fail("instruction budget exceeded");
        if (op >= 32 && op < 52) {           /* binary: dst=a, operands b,c */
            top()->regs[a] = binary(op - 32, reg_val(b), reg_val(c));
            continue;
        }
        if (op >= 56 && op < 59) {           /* unary: dst=a, src=b */
            top()->regs[a] = unary(op - 56, reg_val(b));
            continue;
        }
        if (op >= 61 && op <= 60 + ECS_SYSCALL_MAX) {   /* syscall: num=op-60 */
            uint8_t num = (uint8_t)(op - 60);
            switch (num) {
                /* ev_push group 5 = AMIIBO event domain (golden order), NOT the syscall num. */
                case ECS_SYS_AMIIBO: { int32_t slot = reg_int(a); if (slot >= 0 && slot <= 19) ev_push(5, ev_fmt("AMIIBO %d", slot)); break; }
                case ECS_SYS_TIME: top()->regs[a] = v_int(elapsed_ms()); break;   /* TIME -> elapsed ms */
                default: fail("bad syscall");
            }
            continue;
        }
        switch (op) {
            case 0: { uint16_t k = (uint16_t)(b | (c << 8)); top()->regs[a] = value_copy(&g_consts[k]); break; }
            case 1: top()->regs[a] = reg_val(b); break;
            case 2: { uint16_t g = (uint16_t)(b | (c << 8)); if (g_globals[g].tag == V_VOID) fail("undefined global"); top()->regs[a] = value_copy(&g_globals[g]); break; }
            case 3: { uint16_t g = (uint16_t)(a | (b << 8)); g_globals[g] = reg_val(c); break; }
            case 4: { uint16_t t = (uint16_t)(a | (b << 8)); f->ip = t; break; }
            case 5: { uint16_t t = (uint16_t)(b | (c << 8)); if (!truthy(&top()->regs[a])) f->ip = t; break; }
            case 6: { uint16_t t = (uint16_t)(b | (c << 8)); if (truthy(&top()->regs[a])) f->ip = t; break; }
            case 7: {                        /* Call func=a, src=b, dst=c */
                Func *cf = &g_funcs[a]; int ar = cf->arity;
                Value *args = xmalloc((ar ? ar : 1) * sizeof(Value));
                for (int k = 0; k < ar; k++) args[k] = reg_val((uint8_t)(b + k));
                frame_push(a, c);
                for (int k = 0; k < ar; k++) top()->regs[k] = args[k];
                free(args);
                break;
            }
            case 8: { Value v = reg_val(a); uint8_t rd = top()->ret_dst; g_nf--; if (g_nf > 0) top()->regs[rd] = v; break; }
            case 9: { uint8_t rd = top()->ret_dst; g_nf--; if (g_nf > 0) top()->regs[rd] = v_void(); break; }
            case 10: {                       /* Array dst=a, src=b, n=c */
                Value v; memset(&v, 0, sizeof v); v.tag = V_ARRAY;
                for (uint8_t k = 0; k < c; k++) { Value e = reg_val((uint8_t)(b + k)); arr_push(&v, e); }
                top()->regs[a] = v; break;
            }
            case 11: top()->regs[a] = index_value(reg_val(b), reg_val(c)); break;
            case 12: {                       /* Slice dst=a, base=b, pair=c */
                Value bounds = reg_val(c);
                if (bounds.tag != V_ARRAY || bounds.alen != 2) fail("slice bounds must be a 2-array");
                top()->regs[a] = slice_value(reg_val(b), bounds.items[0], bounds.items[1]);
                break;
            }
            case 13: { uint16_t s = (uint16_t)(b | (c << 8)); top()->regs[a] = init_struct(s); break; }
            case 14: {                       /* GetField dst=a, src=b, name=c */
                Value base = reg_val(b);
                Value *fv = find_field(&base, g_names[c]);
                top()->regs[a] = value_copy(fv);
                break;
            }
            case 15: {                       /* SetField dst=a, name=b, src=c */
                Value v = reg_val(c);
                Value base = reg_val(a);
                Value *fv = find_field(&base, g_names[b]);
                *fv = v;
                top()->regs[a] = base;
                break;
            }
            case 16: {                       /* SetIndex dst=a, idx=b, src=c */
                Value v = reg_val(c);
                int32_t i = reg_int(b);
                Value base = reg_val(a);
                if (base.tag != V_ARRAY) fail("index assignment on non-array");
                if (i < 0 || (size_t)i >= base.alen) fail("index out of bounds");
                base.items[i] = v;
                top()->regs[a] = base;
                break;
            }
            case 17: { Value v = reg_val(b); size_t n = v.tag == V_STR ? utf16_len(v.s, v.slen) : v.tag == V_ARRAY ? v.alen : (fail("LEN"), 0); top()->regs[a] = v_int((int32_t)n); break; }
            case 18: { Value v = reg_val(b); if (v.tag != V_ARRAY) fail("APPEND expects array"); Value item = reg_val(c); arr_push(&v, item); top()->regs[a] = v; break; }
            case 19: top()->regs[a] = v_int(c_to_int(reg_val(b))); break;
            case 20: { Value v = reg_val(b); char *s = to_display(&v); top()->regs[a] = v_str(s, strlen(s)); break; }
            case 21: { int32_t ms = reg_int(a); ev_push(4, ev_fmt("WAIT %d", ms)); break; }
            case 31: { int32_t max = reg_int(b); if (max < 0) fail("RAND argument must be non-negative"); int32_t v = (max == 0) ? 0 : (int32_t)(rand() % max); top()->regs[a] = v_int(v); break; }
            case 22: { int32_t code2 = reg_int(a), dur = reg_int(b); ev_push(0, ev_fmt("KEY %d %d", code2, dur)); break; }
            case 23: { int32_t code2 = reg_int(a); int down = truthy(&top()->regs[b]); ev_push(1, ev_fmt("KEYST %d %d", code2, down)); break; }
            case 24: { int32_t s = reg_int(a), x = reg_int(b), y = reg_int(c); ev_push(2, ev_fmt("STICK %d %d %d", s, (int)(uint8_t)x, (int)(uint8_t)y)); break; }
            case 25: { int32_t s = reg_int(a), x = reg_int((uint8_t)(a + 1)), y = reg_int((uint8_t)(a + 2)), dur = reg_int((uint8_t)(a + 3)); ev_push(3, ev_fmt("STICKC %d %d %d %d", s, (int)(uint8_t)x, (int)(uint8_t)y, dur)); break; }
            case 30: g_nf--; break;          /* Halt */
            default: fail("bad opcode");
        }
    }
}

/* ---- image loading ----
 * Parses an ECL2 image from a plain memory buffer. On the MCU this buffer is
 * the dedicated flash block (memory-mapped, or copied to RAM first); on the PC
 * main() reads the .ecl file into memory. Function code stays pointed into the
 * buffer (XIP-friendly: instructions are fetched in place, never copied). */
static void load_image(const uint8_t *buf, size_t len) {
    Reader r = { buf, 0, len };
    rd_need(&r, 4);
    if (memcmp(buf, "ECL2", 4) != 0) { fprintf(stderr, "bad magic\n"); exit(2); }
    r.pos = 4;
    uint16_t ng = rd_u16(&r), nc = rd_u16(&r), ns = rd_u16(&r), nn = rd_u16(&r), nf = rd_u16(&r);
    g_nglobals = ng; g_globals = xmalloc(ng * sizeof(Value)); for (uint16_t k = 0; k < ng; k++) g_globals[k] = v_void();
    g_nconsts = nc; g_consts = xmalloc(nc * sizeof(Value)); for (uint16_t k = 0; k < nc; k++) g_consts[k] = rd_value(&r);
    g_nstructs = ns; g_structs = xmalloc(ns * sizeof(StructDef));
    for (uint16_t k = 0; k < ns; k++) {
        g_structs[k].name = rd_str(&r); uint16_t nfields = rd_u16(&r);
        g_structs[k].fields = xmalloc(nfields * sizeof(SFieldDef)); g_structs[k].nfields = nfields;
        for (uint16_t j = 0; j < nfields; j++) { g_structs[k].fields[j].name = rd_str(&r); g_structs[k].fields[j].type.tname = rd_str(&r); uint8_t sh = rd_u8(&r); g_structs[k].fields[j].type.shape = sh; g_structs[k].fields[j].type.fixed = sh == 2 ? rd_u16(&r) : 0; }
    }
    g_nnames = nn; g_names = xmalloc(nn * sizeof(char *)); for (uint16_t k = 0; k < nn; k++) g_names[k] = rd_str(&r);
    g_nfuncs = nf; g_funcs = xmalloc(nf * sizeof(Func));
    for (uint16_t k = 0; k < nf; k++) {
        g_funcs[k].arity = rd_u8(&r); g_funcs[k].num_regs = rd_u16(&r); uint16_t ni = rd_u16(&r);
        rd_need(&r, (size_t)ni * 4);
        g_funcs[k].code = buf + r.pos; g_funcs[k].ninstr = ni; r.pos += (size_t)ni * 4;
    }
}

/* ---- event sink (PC harness; firmware replaces this with its own hooks) ---- */
static void emit_output(void) {
    static const int order[6] = { 0, 1, 2, 3, 4, 5 };
    for (int g = 0; g < 6; g++) for (size_t k = 0; k < g_nevents; k++) if (g_events[k].group == order[g]) printf("E\t%s\n", g_events[k].line);
}

int main(int argc, char **argv) {
    if (argc < 2) { fprintf(stderr, "usage: ecs_lean <image.ecl>\n"); return 1; }
    FILE *fp = fopen(argv[1], "rb");
    if (!fp) { fprintf(stderr, "cannot open %s\n", argv[1]); return 1; }
    fseek(fp, 0, SEEK_END); long sz = ftell(fp); fseek(fp, 0, SEEK_SET);
    uint8_t *buf = xmalloc(sz); if (fread(buf, 1, sz, fp) != (size_t)sz) { fprintf(stderr, "read fail\n"); return 1; } fclose(fp);
    load_image(buf, (size_t)sz);
    run();
    emit_output();
    return 0;
}
