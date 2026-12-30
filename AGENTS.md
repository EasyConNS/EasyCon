# AGENTS.md — EasyCon

Nintendo Switch automation tool: virtual controller, image recognition (OpenCV via OpenCvSharp5) and a custom ECS scripting language. .NET 10.0, C# (LangVersion=preview).
Entry points: `src/EasyCon2.Avalonia` (GUI), `src/EasyCon2.CLI` (CLI, published as `ezcon`; `ezcon init` scaffolds the canonical script project layout).

## Already enforced by automation — do not restate it in prose

`test/EasyCon.Tests/Architecture/RepoContractTests.cs` and `src/Directory.Build.targets` fail the build or the test run on: the project-reference layering matrix, leaf projects staying reference-free, central package management, NUnit-only tests, ViewModels not using Avalonia control types, tests not calling host-crashing APIs, `CapabilitySet` being constructed only by `Hosting/ScriptHostAssembler`, hosts compiling through `ScriptCompileProfiles.Interactive`, namespaces following folders, no host-supplied vision flags, no DI container package, and every path or link mentioned in prose and in `docs/README.md` resolving to a real file.
Formatting (indent, Allman braces, explicit types, `_camelCase` private fields, no final newline) is enforced by `dotnet format --verify-no-changes` via `.editorconfig`; line endings are normalized by `.gitattributes`.

## Commands

Build/test/publish scripts live in `ci/` (`test.bat`, `windows-x64.bat`, `macos-app.sh`, `build-vm.sh`); CI definitions in `.github/workflows/`. The solution file is `EasyCon2.slnx`.

## Layout facts that the tree does not tell you

- `src/EasyCon.Vm` (native C99 CVM in `native/`) executes the VMN1 `.vmn` format specified in `docs/VMNext.md` and is **not** in `EasyCon2.slnx`; `ci/build-vm.sh` and `test/EasyCon.Tests/Support/CvmRunner.cs` build it. It is intended for MCU porting and execution tests only — neither desktop path calls it.
- `frontend/` (Python, uv, PySide6 + NodeGraphQt) is the non-.NET code that matters for `*.flow.json`; nodes, types and params all come from the backend (`GET /api/nodes` ← `FlowNodeCatalog`), so no node logic lives there. The other non-.NET tree is `vscode-plugin/` (JavaScript + JSON: `vscode-plugin/src/extension.js`, `vscode-plugin/package.json`, `vscode-plugin/syntaxes/ecs.tmLanguage.json`), which only ships the ECS language grammar.
- `src/EasyCon.Core/Maa` holds Maa runtime initialization, controller and recognition sessions, and host run coordination.
- `src/EasyCon.Python` embeds CPython 3.11–3.13 via Python.NET (`pylib/easycon/` is the runtime Python package, reflected into `easycon` ports from `CapabilitySet` by `PythonPortCatalog` and `.pyi` stubs by `PythonStubGenerator`). `PythonScriptRunner` in `src/EasyCon.Core/Scripting` runs scripts on a dedicated single thread; `ezcon py`/`ezcon pyi`/`ezcon initpy` and `Python` project plugins are documented in `docs/Python.md`. Python is desktop-only (never MCU-exported); CPython stays initialized for the process lifetime and per-run state/bridge invalidation happens in `PythonSession`.
- `test/EasyCon2.Avalonia.UiTests` renders real controls headlessly; `test/EasyCon.SDLInput.Tests` uses fake connections, but `MaaControllerSession` still initializes Maa and writes to local app data.
- `docs/README.md` is the documentation index (kept honest by a contract test). `docs/Framework.md` is the softest doc.

## Judgment that no check can make

- `EasyCon.Core` is the **composition root**, not a leaf — the name misleads; the reference matrix in `src/Directory.Build.targets` is the truth. Hosts supply only raw material (`ScriptHostContext`: pad, frame/ROI/label delegates, console, args); adapter wrapping, defaults (Environment/Files/OCR/DNN) and teardown (`CapabilityLease`) belong to the assembler.
- Compilation produces one plan with full integer operands and the desktop interpreter executes it directly. VMN1 bytecode is emitted from the main script syntax tree by matching AST emitters on both sides (`.NET` `VmnExportService` → `Vmn1AstEmitter`, Rust `compile_vmn` → `vmn.rs`) and is what both `ezcon compile` subcommands write (default `.vmn`, byte-identical on shared sources, enforced by `test/EasyCon.Tests/Bytecode/VmnCrossCliTests.cs` and `nextgen/cli/tests/compile.rs`). The 10-byte big-endian ECX raw stream remains a separate GUI export path from `EcxBytecodeExportService`. Only `ezcon modules` opts into the `obj/` disk module cache.
- AI tool layer: tool constructors may depend only on Core vocabulary (capability ports such as `IPadInput`/`ICaptureSource`/`IOcrService`, LLM infra types, primitives, delegate providers) or a narrow GUI port. `IToolCallService` is a GUI-internal composition view — never a tool dependency. Editor-buffer tools stay in the GUI *by vocabulary* (Core has no concept of "editor"), not merely by consumer count. Tool contracts live in `IAiTool` metadata (`RequiresVision`/`ReturnsImage`); a missing capability (e.g. no Pad assembled) is what makes a tool read-only — `EvalEcsTool` is the reference pattern.
- MVVM: view resolution is explicit (axaml `DataContext` or `WindowService`); there is no `FooViewModel → FooView` name mapping. Code-behind is only for platform APIs, layout and visual-tree init. Custom controls use `AvaloniaProperty.Register*`.
- Device tests assert the **dequeue output** (the HID packet written to the MCU), not internal state; the write loop is asynchronous (30 ms minimum interval), so wait with a timeout. `SdlEventLoop` and `SdlKeyboardInputBinder` can be driven through `HandleKeyEvent` without native SDL — only `Start()` loads it.
- Headless screenshots: `WriteableBitmap.Save` goes through the SkiaSharp native PNG encoder and intermittently kills the test host (root cause still unidentified); use `SaveFrame` in `KeyMappingWindowRenderTests`. Screenshot tests carry `[Explicit]` + `[Category("Manual")]` so the default run stays green; CI re-enables two of them by name (`MainWindowSaveTests.CtrlS_SavesLatestEditorTextFromTheFocusedEditor` in both workflows, `MainWindowSaveTests.ConnectionPanels_Render` in `.github/workflows/ci-dev.yml`).
- Flow development is paused: the GUI does not start the flow interface and the CLI registers no flow/serve; `frontend/` keeps only its offline self-test.

## Backlog — do not re-solve

- Script run control still starts scripts from editor content through the GUI's `IScriptRunPort`. When the CLI needs it, introduce an assemblable Core run-control port over `IScriptEngine` and migrate `run_script`/`stop_script` onto it instead of duplicating the GUI path.
- `McpServerHost` (stdio + loopback HTTP) living in Core is an accepted wart; if it grows host-specific behavior, split the transports into a host-shared project and keep only the tool-catalog export in Core.
- `EasyCon2.UI.Common` is a vestigial resx-only project.
