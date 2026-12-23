//! Compiles an ECS script to MCU lean wire bytes: `dump_wire <in.ecs> <out.ecl>`.
fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() != 3 {
        eprintln!("usage: dump_wire <in.ecs> <out.ecl>");
        std::process::exit(1);
    }
    let src = std::fs::read_to_string(&args[1]).expect("read script");
    let bytes = easycon_ecs_run::compile_mcu_bytes(&src).expect("compile");
    std::fs::write(&args[2], bytes).expect("write image");
}
