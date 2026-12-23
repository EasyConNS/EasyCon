//! ECL2 syscall ABI contract (mirrors the intent of .NET `AbiContractTests`):
//! dense append-only numbering, registry ↔ wire consistency, and loud rejection
//! of unallocated numbers. Renumbering or recycling a syscall breaks the ECL2
//! wire ABI, so these allocations are pinned.

use easycon_ecs_run::{FuncCode, Image, Op, decode, encode, syscall};

fn image_with(op: Op) -> Image {
    Image {
        consts: Vec::new(),
        num_globals: 0,
        structs: Vec::new(),
        names: Vec::new(),
        funcs: vec![FuncCode {
            arity: 0,
            num_regs: 1,
            code: vec![op, Op::Halt],
        }],
    }
}

#[test]
fn numbering_is_dense_and_append_only() {
    // Stable allocations — changing these breaks the ECL2 wire ABI.
    assert_eq!(syscall::TIME, 1);
    assert_eq!(syscall::AMIIBO, 2);
    assert_eq!(syscall::MAX, 2);
    assert_eq!(syscall::NAMES, ["", "TIME", "AMIIBO"]);
    // Dense: every number 1..=MAX has a name; 0 and MAX+1 do not.
    for n in 1..=syscall::MAX {
        assert!(syscall::name(n).is_some(), "gap at syscall {n}");
    }
    assert_eq!(syscall::name(0), None);
    assert_eq!(syscall::name(syscall::MAX + 1), None);
    assert_eq!(syscall::name(syscall::AMIIBO), Some("AMIIBO"));
    assert_eq!(syscall::name(syscall::TIME), Some("TIME"));
}

#[test]
fn every_allocated_syscall_round_trips_through_wire() {
    for n in 1..=syscall::MAX {
        let img = image_with(Op::Syscall {
            num: n,
            a: 0,
            b: 0,
            c: 0,
        });
        let back = decode(&encode(&img)).expect("decode allocated syscall");
        assert_eq!(back, img, "syscall {n} did not round-trip");
    }
}

#[test]
fn unallocated_syscall_number_is_rejected() {
    // MAX+1 sits outside the decode guard derived from syscall::MAX: it must fail
    // loudly rather than decode into a silent no-op instruction.
    let img = image_with(Op::Syscall {
        num: syscall::MAX + 1,
        a: 0,
        b: 0,
        c: 0,
    });
    let err = decode(&encode(&img)).expect_err("unallocated syscall must not decode");
    assert!(err.contains("bad opcode"), "unexpected error: {err}");
}
