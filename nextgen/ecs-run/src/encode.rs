//! Binary serialization of the MCU lean [`Image`] — **register-based, fixed-length**
//! (ECL2). Every instruction is exactly 4 bytes `[opcode, a, b, c]`; jump targets
//! are instruction indices (no byte-offset conversion needed).

use easycon_ecs::{ArrayShape, BinaryOp, StructField, UnaryOp};

use crate::lean::{FuncCode, Image, Op, StructDef, syscall};
use crate::value::Value;

const MAGIC: &[u8; 4] = b"ECL2";
pub const INSTR_BYTES: usize = 4;

// opcode tags (binary = 32 + tag, unary = 56 + tag)
const OP_CONST: u8 = 0;
const OP_MOVE: u8 = 1;
const OP_LOADG: u8 = 2;
const OP_STOREG: u8 = 3;
const OP_JUMP: u8 = 4;
const OP_JZ: u8 = 5;
const OP_JNZ: u8 = 6;
const OP_CALL: u8 = 7;
const OP_RET: u8 = 8;
const OP_RETVOID: u8 = 9;
const OP_ARRAY: u8 = 10;
const OP_INDEX: u8 = 11;
const OP_SLICE: u8 = 12;
const OP_NEWSTRUCT: u8 = 13;
const OP_GETFIELD: u8 = 14;
const OP_SETFIELD: u8 = 15;
const OP_SETINDEX: u8 = 16;
const OP_LEN: u8 = 17;
const OP_APPEND: u8 = 18;
const OP_INT: u8 = 19;
const OP_STR: u8 = 20;
const OP_WAIT: u8 = 21;
const OP_KEYCLICK: u8 = 22;
const OP_KEYSTATE: u8 = 23;
const OP_STICKSET: u8 = 24;
const OP_STICKCLICK: u8 = 25;
// tags 26-29 are reserved (formerly AMIIBO/BEEP/PRINT/ALERT; AMIIBO is now a
// syscall, BEEP/PRINT/ALERT are elided from MCU bytecode).
const OP_HALT: u8 = 30;
const OP_RAND: u8 = 31;
const BIN_BASE: u8 = 32;
const UN_BASE: u8 = 56;
// Builtin syscall opcodes: SYSCALL_BASE + num (see lean::syscall; TIME=1, AMIIBO=2).
// The valid range is derived from syscall::MAX so appending a syscall needs no
// guard edit here.
const SYSCALL_BASE: u8 = 60;

const V_INT: u8 = 0;
const V_DOUBLE: u8 = 1;
const V_STR: u8 = 2;
const V_BOOL: u8 = 3;
const V_VOID: u8 = 4;
const V_ARRAY: u8 = 5;
const V_STRUCT: u8 = 6;

fn bin_tag(op: BinaryOp) -> u8 {
    match op {
        BinaryOp::Add => 0,
        BinaryOp::Sub => 1,
        BinaryOp::Mul => 2,
        BinaryOp::Div => 3,
        BinaryOp::IntDiv => 4,
        BinaryOp::Rem => 5,
        BinaryOp::BitAnd => 6,
        BinaryOp::BitOr => 7,
        BinaryOp::Xor => 8,
        BinaryOp::Shl => 9,
        BinaryOp::Shr => 10,
        BinaryOp::Eq => 11,
        BinaryOp::Ne => 12,
        BinaryOp::Lt => 13,
        BinaryOp::Le => 14,
        BinaryOp::Gt => 15,
        BinaryOp::Ge => 16,
        BinaryOp::LogicAnd => 17,
        BinaryOp::LogicOr => 18,
        BinaryOp::In => 19,
    }
}

fn bin_from(tag: u8) -> Result<BinaryOp, String> {
    Ok(match tag {
        0 => BinaryOp::Add,
        1 => BinaryOp::Sub,
        2 => BinaryOp::Mul,
        3 => BinaryOp::Div,
        4 => BinaryOp::IntDiv,
        5 => BinaryOp::Rem,
        6 => BinaryOp::BitAnd,
        7 => BinaryOp::BitOr,
        8 => BinaryOp::Xor,
        9 => BinaryOp::Shl,
        10 => BinaryOp::Shr,
        11 => BinaryOp::Eq,
        12 => BinaryOp::Ne,
        13 => BinaryOp::Lt,
        14 => BinaryOp::Le,
        15 => BinaryOp::Gt,
        16 => BinaryOp::Ge,
        17 => BinaryOp::LogicAnd,
        18 => BinaryOp::LogicOr,
        19 => BinaryOp::In,
        _ => return Err(format!("bad binary tag {tag}")),
    })
}

fn un_tag(op: UnaryOp) -> u8 {
    match op {
        UnaryOp::Neg => 0,
        UnaryOp::BitNot => 1,
        UnaryOp::Not => 2,
    }
}

fn un_from(tag: u8) -> Result<UnaryOp, String> {
    Ok(match tag {
        0 => UnaryOp::Neg,
        1 => UnaryOp::BitNot,
        2 => UnaryOp::Not,
        _ => return Err(format!("bad unary tag {tag}")),
    })
}

struct Writer {
    buf: Vec<u8>,
}

impl Writer {
    fn new() -> Self {
        Self { buf: Vec::new() }
    }
    fn u8(&mut self, v: u8) {
        self.buf.push(v);
    }
    fn u16(&mut self, v: u16) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }
    fn str(&mut self, s: &str) {
        self.u16(s.len() as u16);
        self.buf.extend_from_slice(s.as_bytes());
    }
    fn instr(&mut self, op: u8, a: u8, b: u8, c: u8) {
        self.buf.extend_from_slice(&[op, a, b, c]);
    }
    fn value(&mut self, v: &Value) {
        match v {
            Value::Int(n) => {
                self.u8(V_INT);
                self.buf.extend_from_slice(&(*n as u32).to_le_bytes());
            }
            Value::Double(f) => {
                self.u8(V_DOUBLE);
                self.buf.extend_from_slice(&f.to_le_bytes());
            }
            Value::Str(s) => {
                self.u8(V_STR);
                self.str(s);
            }
            Value::Bool(b) => {
                self.u8(V_BOOL);
                self.u8(u8::from(*b));
            }
            Value::Void => self.u8(V_VOID),
            Value::Array(items) => {
                self.u8(V_ARRAY);
                self.u16(items.len() as u16);
                for it in items {
                    self.value(it);
                }
            }
            Value::Struct { name, fields } => {
                self.u8(V_STRUCT);
                self.str(name);
                self.u16(fields.len() as u16);
                for (n, fv) in fields {
                    self.str(n);
                    self.value(fv);
                }
            }
        }
    }
}

fn emit_instr(w: &mut Writer, op: &Op) {
    match op {
        Op::Const { dst, k } => w.instr(OP_CONST, *dst, *k as u8, (*k >> 8) as u8),
        Op::Move { dst, src } => w.instr(OP_MOVE, *dst, *src, 0),
        Op::LoadG { dst, g } => w.instr(OP_LOADG, *dst, *g as u8, (*g >> 8) as u8),
        Op::StoreG { g, src } => w.instr(OP_STOREG, *g as u8, (*g >> 8) as u8, *src),
        Op::Jump { t } => w.instr(OP_JUMP, *t as u8, (*t >> 8) as u8, 0),
        Op::Jz { reg, t } => w.instr(OP_JZ, *reg, *t as u8, (*t >> 8) as u8),
        Op::Jnz { reg, t } => w.instr(OP_JNZ, *reg, *t as u8, (*t >> 8) as u8),
        Op::Call { func, src, dst } => w.instr(OP_CALL, *func, *src, *dst),
        Op::Ret { src } => w.instr(OP_RET, *src, 0, 0),
        Op::RetVoid => w.instr(OP_RETVOID, 0, 0, 0),
        Op::Array { dst, src, n } => w.instr(OP_ARRAY, *dst, *src, *n),
        Op::Index { dst, base, idx } => w.instr(OP_INDEX, *dst, *base, *idx),
        Op::Slice { dst, base, pair } => w.instr(OP_SLICE, *dst, *base, *pair),
        Op::NewStruct { dst, s } => w.instr(OP_NEWSTRUCT, *dst, *s as u8, (*s >> 8) as u8),
        Op::GetField { dst, src, name } => w.instr(OP_GETFIELD, *dst, *src, *name),
        Op::SetField { dst, name, src } => w.instr(OP_SETFIELD, *dst, *name, *src),
        Op::SetIndex { dst, idx, src } => w.instr(OP_SETINDEX, *dst, *idx, *src),
        Op::Len { dst, src } => w.instr(OP_LEN, *dst, *src, 0),
        Op::Append { dst, arr, item } => w.instr(OP_APPEND, *dst, *arr, *item),
        Op::Int { dst, src } => w.instr(OP_INT, *dst, *src, 0),
        Op::Str { dst, src } => w.instr(OP_STR, *dst, *src, 0),
        Op::Syscall { num, a, b, c } => w.instr(SYSCALL_BASE + *num, *a, *b, *c),
        Op::Wait { src } => w.instr(OP_WAIT, *src, 0, 0),
        Op::Rand { dst, src } => w.instr(OP_RAND, *dst, *src, 0),
        Op::KeyClick { code, dur } => w.instr(OP_KEYCLICK, *code, *dur, 0),
        Op::KeyState { code, down } => w.instr(OP_KEYSTATE, *code, *down, 0),
        Op::StickSet { stick, x, y } => w.instr(OP_STICKSET, *stick, *x, *y),
        Op::StickClick { base } => w.instr(OP_STICKCLICK, *base, 0, 0),
        Op::Halt => w.instr(OP_HALT, 0, 0, 0),
        Op::Bin { op, dst, a, b } => w.instr(BIN_BASE + bin_tag(*op), *dst, *a, *b),
        Op::Un { op, dst, src } => w.instr(UN_BASE + un_tag(*op), *dst, *src, 0),
    }
}

/// Serializes an image to the ECL2 wire format.
pub fn encode(image: &Image) -> Vec<u8> {
    let mut w = Writer::new();
    w.buf.extend_from_slice(MAGIC);
    w.u16(image.num_globals as u16);
    w.u16(image.consts.len() as u16);
    w.u16(image.structs.len() as u16);
    w.u16(image.names.len() as u16);
    w.u16(image.funcs.len() as u16);
    for c in &image.consts {
        w.value(c);
    }
    for s in &image.structs {
        w.str(&s.name);
        w.u16(s.fields.len() as u16);
        for f in &s.fields {
            w.str(&f.name);
            w.str(&f.field_type.name);
            match &f.field_type.shape {
                ArrayShape::None => w.u8(0),
                ArrayShape::Dynamic => w.u8(1),
                ArrayShape::Fixed(n) => {
                    w.u8(2);
                    w.u16(n.parse::<u16>().unwrap_or(0));
                }
            }
        }
    }
    for n in &image.names {
        w.str(n);
    }
    for f in &image.funcs {
        w.u8(f.arity);
        w.u16(f.num_regs);
        w.u16(f.code.len() as u16);
        for op in &f.code {
            emit_instr(&mut w, op);
        }
    }
    w.buf
}

struct Reader<'a> {
    buf: &'a [u8],
    pos: usize,
}

impl<'a> Reader<'a> {
    fn new(buf: &'a [u8]) -> Self {
        Self { buf, pos: 0 }
    }
    fn take(&mut self, n: usize) -> Result<&'a [u8], String> {
        if self.pos + n > self.buf.len() {
            return Err("unexpected end of image".into());
        }
        let s = &self.buf[self.pos..self.pos + n];
        self.pos += n;
        Ok(s)
    }
    fn u8(&mut self) -> Result<u8, String> {
        Ok(self.take(1)?[0])
    }
    fn u16(&mut self) -> Result<u16, String> {
        let b = self.take(2)?;
        Ok(u16::from_le_bytes([b[0], b[1]]))
    }
    fn str(&mut self) -> Result<String, String> {
        let n = self.u16()? as usize;
        let b = self.take(n)?;
        String::from_utf8(b.to_vec()).map_err(|_| "invalid utf8".into())
    }
    fn value(&mut self) -> Result<Value, String> {
        Ok(match self.u8()? {
            V_INT => {
                let b = self.take(4)?;
                Value::Int(u32::from_le_bytes([b[0], b[1], b[2], b[3]]) as i32)
            }
            V_DOUBLE => {
                let b = self.take(8)?;
                Value::Double(f64::from_le_bytes([
                    b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
                ]))
            }
            V_STR => Value::Str(self.str()?),
            V_BOOL => Value::Bool(self.u8()? != 0),
            V_VOID => Value::Void,
            V_ARRAY => {
                let n = self.u16()?;
                let mut items = Vec::with_capacity(n as usize);
                for _ in 0..n {
                    items.push(self.value()?);
                }
                Value::Array(items)
            }
            V_STRUCT => {
                let name = self.str()?;
                let n = self.u16()?;
                let mut fields = Vec::with_capacity(n as usize);
                for _ in 0..n {
                    let fn_ = self.str()?;
                    let fv = self.value()?;
                    fields.push((fn_, fv));
                }
                Value::Struct { name, fields }
            }
            t => return Err(format!("bad value tag {t}")),
        })
    }
}

/// Deserializes ECL2 back into an image.
pub fn decode(bytes: &[u8]) -> Result<Image, String> {
    let mut r = Reader::new(bytes);
    if r.take(4)? != MAGIC {
        return Err("bad magic".into());
    }
    let num_globals = r.u16()? as u32;
    let nc = r.u16()?;
    let ns = r.u16()?;
    let nn = r.u16()?;
    let nf = r.u16()?;
    let mut consts = Vec::with_capacity(nc as usize);
    for _ in 0..nc {
        consts.push(r.value()?);
    }
    let mut structs = Vec::with_capacity(ns as usize);
    for _ in 0..ns {
        let name = r.str()?;
        let nfields = r.u16()?;
        let mut fields = Vec::with_capacity(nfields as usize);
        for _ in 0..nfields {
            let fname = r.str()?;
            let tname = r.str()?;
            let shape = match r.u8()? {
                0 => ArrayShape::None,
                1 => ArrayShape::Dynamic,
                2 => ArrayShape::Fixed(r.u16()?.to_string()),
                t => return Err(format!("bad shape tag {t}")),
            };
            fields.push(StructField {
                name: fname,
                field_type: easycon_ecs::FieldType { name: tname, shape },
                span: Default::default(),
            });
        }
        structs.push(StructDef { name, fields });
    }
    let mut names = Vec::with_capacity(nn as usize);
    for _ in 0..nn {
        names.push(r.str()?);
    }
    let mut funcs = Vec::with_capacity(nf as usize);
    for _ in 0..nf {
        let arity = r.u8()?;
        let num_regs = r.u16()?;
        let ninstr = r.u16()? as usize;
        let mut code = Vec::with_capacity(ninstr);
        for _ in 0..ninstr {
            let b = r.take(INSTR_BYTES)?;
            code.push(decode_instr(b[0], b[1], b[2], b[3])?);
        }
        funcs.push(FuncCode {
            arity,
            num_regs,
            code,
        });
    }
    Ok(Image {
        consts,
        num_globals,
        structs,
        names,
        funcs,
    })
}

fn decode_instr(op: u8, a: u8, b: u8, c: u8) -> Result<Op, String> {
    let u16bc = u16::from_le_bytes([b, c]);
    Ok(match op {
        OP_CONST => Op::Const { dst: a, k: u16bc },
        OP_MOVE => Op::Move { dst: a, src: b },
        OP_LOADG => Op::LoadG { dst: a, g: u16bc },
        OP_STOREG => Op::StoreG {
            g: u16::from_le_bytes([a, b]),
            src: c,
        },
        OP_JUMP => Op::Jump {
            t: u16::from_le_bytes([a, b]) as u32,
        },
        OP_JZ => Op::Jz {
            reg: a,
            t: u16bc as u32,
        },
        OP_JNZ => Op::Jnz {
            reg: a,
            t: u16bc as u32,
        },
        OP_CALL => Op::Call {
            func: a,
            src: b,
            dst: c,
        },
        OP_RET => Op::Ret { src: a },
        OP_RETVOID => Op::RetVoid,
        OP_ARRAY => Op::Array {
            dst: a,
            src: b,
            n: c,
        },
        OP_INDEX => Op::Index {
            dst: a,
            base: b,
            idx: c,
        },
        OP_SLICE => Op::Slice {
            dst: a,
            base: b,
            pair: c,
        },
        OP_NEWSTRUCT => Op::NewStruct { dst: a, s: u16bc },
        OP_GETFIELD => Op::GetField {
            dst: a,
            src: b,
            name: c,
        },
        OP_SETFIELD => Op::SetField {
            dst: a,
            name: b,
            src: c,
        },
        OP_SETINDEX => Op::SetIndex {
            dst: a,
            idx: b,
            src: c,
        },
        OP_LEN => Op::Len { dst: a, src: b },
        OP_APPEND => Op::Append {
            dst: a,
            arr: b,
            item: c,
        },
        OP_INT => Op::Int { dst: a, src: b },
        OP_STR => Op::Str { dst: a, src: b },
        OP_WAIT => Op::Wait { src: a },
        OP_RAND => Op::Rand { dst: a, src: b },
        OP_KEYCLICK => Op::KeyClick { code: a, dur: b },
        OP_KEYSTATE => Op::KeyState { code: a, down: b },
        OP_STICKSET => Op::StickSet {
            stick: a,
            x: b,
            y: c,
        },
        OP_STICKCLICK => Op::StickClick { base: a },
        OP_HALT => Op::Halt,
        o if (SYSCALL_BASE + 1..=SYSCALL_BASE + syscall::MAX).contains(&o) => Op::Syscall {
            num: o - SYSCALL_BASE,
            a,
            b,
            c,
        },
        o if (BIN_BASE..BIN_BASE + 20).contains(&o) => Op::Bin {
            op: bin_from(o - BIN_BASE)?,
            dst: a,
            a: b,
            b: c,
        },
        o if (UN_BASE..UN_BASE + 3).contains(&o) => Op::Un {
            op: un_from(o - UN_BASE)?,
            dst: a,
            src: b,
        },
        _ => return Err(format!("bad opcode {op}")),
    })
}
