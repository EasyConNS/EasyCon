# ECS 脚本前端（词法 + 语法）

状态：2026-12-11。`easycon-ecs` 是 `.NET` 版 `src/EasyCon.Script/Syntax` 的 Rust 移植，只做分词和建树：不解析名字、不做类型检查、不执行、不读写文件。默认配置与现有脚本完全兼容；历史语法可逐项关闭。

## 模块边界

```text
源文本 ──► lexer ──► Token[] ──► parser ──► Unit（嵌套 AST）
                     │                        │
                     └──── Diagnostic[] ◄─────┘
```

- 输入是整份源文本，输出是 `ParseResult { source, tokens, unit, diagnostics }`。
- 行是语法单位：每个 `NEWLINE` 结束一条语句，块由关键字开启／关闭（`IF`/`ENDIF`、`FOR`/`NEXT`、`FUNC`/`ENDFUNC`、`STRUCT`/`END`、`WHILE`/`UNTIL`+`END`）。
- 出错时仍然建树：缺失处填 `ExprKind::Error`，多余语句填 `StmtKind::Empty`，因此调用方可以继续做后续分析。
- 没有依赖之外的 I/O：`IMPORT` 的目标是否存在、`__FILE__` 是否能解析到真实目录之外，全部交给宿主。

## 用法

```rust
use easycon_ecs::{parse, parse_with_options, SyntaxOptions};

let result = parse("$n = 1\nPRINT 计数 & $n");
assert!(!result.has_errors());
assert_eq!(result.unit.statements.len(), 2);

// 严格模式：只接受规范拼写。
let strict = parse_with_options("AUDIO_LOAD \"track\"", &SyntaxOptions::strict());
assert!(strict.has_errors());
```

`parse_named(name, text)` / `parse_named_with_options(...)` 记录文件名，只影响诊断里的位置前缀（`__FILE__` 折叠出的也是它的目录部分）。

## 兼容开关

`SyntaxOptions` 默认等于 `SyntaxOptions::compatible()`（全部开启）。配置可直接反序列化，未出现的字段保留兼容默认值，未知字段报错：

```json
{ "legacy": { "implicit_wait": false, "print_word_arguments": false } }
```

| 开关 | 开启时接受 | 关闭后 |
|---|---|---|
| `lenient_keyword_case` | `if`／`ENDIF`／`a`／`ls up`（整词全大写或全小写） | 关键字必须全大写、逻辑词与布尔必须全小写、手柄词必须全大写；其余按普通标识符处理 |
| `equals_in_condition` | `IF $a = 1` 视为比较 | `=` 一律是赋值，条件里需写 `==` |
| `print_word_arguments` | `PRINT 共 & $n` 的整行原样扫描 | `PRINT`/`ALERT` 只吃普通表达式，未加引号的文字按标识符报错 |
| `implicit_wait` | 单独一行整数等于 `WAIT n` | 裸整数行报错，需写 `WAIT 100` |
| `bare_call_statements` | `AUDIO_LOAD "track"`、`greet "World"` | 语句级调用必须带括号 |

`SyntaxOptions::strict()` 等价于全部关闭。

核心语法不受开关影响，始终接受：`WAIT n`、`CALL f`、`PRINT x`／`ALERT x` 的语句写法、手柄语句（`A 100`、`A DOWN`、`LS UP, 100`、`RS 90`）、切片、`_ = f()` 丢弃赋值、`__TIME__` 等运行期常量。

`STEP` 是保留字但解析器从不消费它：`FOR $i = 0 TO 4 STEP 2` 合法且按步长 1 执行，与 `.NET` 行为一致（有意保留，不补 `MatchEOF`）。

## 与 .NET 前端的差异

移植时刻意保留原有行为，只有下列几处不同，都是"更大方"或"更准确上报"：

| 差异 | .NET | 本 crate |
|---|---|---|
| 行结束符 | 只认 `\r\n`／`\n`（`\r` 单独出现时行为不定） | `\r\n`、`\n`、`\r`、U+2028、U+2029 都算换行 |
| 未闭合字符串 | 一直吃到行尾并把换行附进 token | 在换行处结束，token 不含换行，仍报 `ECX0003` |
| 单独的 `!` | 静默丢弃 | 报 `ECX0001` 并保留一个 `Bad` token |
| `WAIT(100)` | 报 `ECX0004` + `ECX0008`（但 `docs/Functions.md` 写作可调用） | 接受，等价于 `WAIT 100` |
| 语句级多参数括号调用 | `greet("a", "b")` 报 `ECX0004` + `ECX0008`（`CALL f()` 同样） | 接受，正常生成两个参数 |
| `IMPORT` 目标存在性 | 解析期查文件，缺失报 `ECX0005` | 不查；`codes::INVALID_IMPORT` 预留给宿主 |
| 名称 sigil | AST 保留 `$a`／`_C`／`@img` 原文，下游各自 `[1..]` 去前缀 | AST 只存裸名（`a`、`C`、`img`），节点种类已区分变量／常量／外部变量 |

`PRINT 共 & $n` 里的 `&` 在 AST 中仍是 `BinaryOp::BitAnd` 链（与 `.NET` 相同）；语义层要按字符串拼接处理。

## 结构

| 文件 | 职责 |
|---|---|
| `src/source.rs` | 源文本、行/列换算、`Span` |
| `src/token.rs` | `TokenKind`、关键字／手柄词表、优先级 |
| `src/lexer.rs` | 分词，含 `PRINT`/`ALERT` 行首原样扫描、`IF` 后 `=` 改写 |
| `src/ast.rs` | 语句／表达式树、类型子句、数组形状 |
| `src/parser.rs` | 逐行解析、块栈装配、错误恢复 |
| `src/diagnostic.rs` | `ECX` 诊断码与渲染 |
| `src/options.rs` | `SyntaxOptions` / `LegacySyntax`（serde） |

## 验证

```bash
cd nextgen
cargo fmt --all --check
cargo clippy --locked -p easycon-ecs --all-targets -- -D warnings
cargo test --locked -p easycon-ecs
```

测试分工：

| 测试 | 内容 |
|---|---|
| `tests/lexer.rs` | 关键字大小写、`PRINT` 原样扫描、数字／字符串、运算符、行结束符、BOM |
| `tests/parser.rs` | 每条语句形式、块嵌套与错误嵌套、表达式优先级、类型子句、恢复路径 |
| `tests/options.rs` | 5 个开关各自独立，以及 serde 默认值／未知字段 |
| `tests/dotnet_parity.rs` | `.NET` 探测得到的接受／拒绝样例，作为回归契约 |
| `tests/compat_scripts.rs` | `test/EasyCon.Tests/Bytecode/corpus/*.ecs`、`examples/**/*.ecs`、`vscode-plugin/samples/main.ecs` 必须零错误解析，且换行 token 数与原文件行数一致 |
