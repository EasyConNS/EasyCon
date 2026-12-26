# Python 脚本与插件（Python.NET 嵌入）

状态：现状

EasyCon 通过 Python.NET（包版本 `3.2.1`）在桌面进程内嵌入 CPython 3.11–3.13，提供与 ECS 并列的 Python 脚本入口和插件机制。
Python 与 ECS 共用同一套宿主能力装配（`ScriptHostAssembler`）与能力契约（`IPadInput` 等），**Python 脚本不能导出到单片机**，也不能在 CLI `compile` / `export` 中使用。

## 1. 快速开始

```bash
ezcon init myproj          # ECS 脚手架（main.ecs / lib/ / models/ / ImgLabel/）
ezcon initpy myproj        # Python 脚手架（main.py / plugins/ / typings/easycon/）
cd myproj
ezcon py main.py --port mock          # 无硬件虚拟手柄试跑
ezcon py main.py --port COM22         # 指定串口真实手柄
ezcon py -e "import easycon; easycon.console.print('hi')" --port mock
ezcon pyi -o typings                  # 重新生成 .pyi 存根与 python-api.md
```

`ezcon init` 生成 ECS 基础框架：`main.ecs`、`lib/mod1.ecs`、`models/`、`ImgLabel/`。
`ezcon initpy` 在生成 `main.py` 的同时生成：

- `main.py`：Python 脚本入口示例（含 `easycon.delay`、`easycon.pad` 按键常量示例；插件通过 CLI `--plugin` 加载）。
- `plugins/hello_ezcon/ezcon_plugin.toml` 与 `plugins/hello_ezcon/__init__.py`：示例插件。
- `typings/easycon/__init__.pyi`、`timers.pyi`、`errors.pyi`：由反射自动生成的类型存根，供 VS Code Pylance 补全（Pylance 默认读取工作区根下的 `typings` 目录作为存根路径；运行时不加载 `typings/`，运行期使用的是 `pylib/easycon` 实现）。

`ezcon py` 默认在脚本所在目录 `typings/` 下刷新存根（`--no-typings` 可关闭）。

### 常用选项（`ezcon py`）

| 选项 | 说明 |
|---|---|
| `--port/-p <串口或 mock>` | 联机手柄端口；`mock` 注入虚拟手柄 |
| `--plugin <目录或 toml>` | 显式预加载插件（可重复） |
| `--enable-plugins` | 开启项目 `plugins/` 目录自动扫描加载（默认关闭，对应 Blender autoexec 默认关闭原则） |
| `--python-dll <路径>` | 指定 CPython 共享库路径（同环境变量 `EZCON_PYTHON_DLL`） |
| `--drain-timers` | 主体结束后继续泵送非持久定时器（默认 true） |
| `--args <参数...>` | 传给脚本 `sys.argv`（`sys.argv[0]` 为脚本路径） |

## 2. CPython 共享库与内置库发现

解释器在进程内只初始化一次（CPython 不支持干净地重复 `Py_Finalize`/`Py_Initialize`），每次运行复用解释器但使用独立的 `__main__` 模块字典、独立 `sys.path` 前缀、`sys.argv` 与 `stdout/stderr` 重定向，并在会话结束时恢复现场、卸载插件、使桥对象失效。

查找顺序：
1. `PythonSessionOptions.PythonDllPath`（CLI `--python-dll`）
2. 环境变量 `EZCON_PYTHON_DLL`
3. `python3.13` → `python3.12` → `python3.11`（Windows 下含 `py -3.x` 启动器）解释器的 `sysconfig` 查询结果
4. `python3`（限版本 3.11–3.13；排除 free-threaded `libpython3.13t` / `python313t` 构建）
5. 平台常见安装路径（Homebrew、uv 管理的 CPython、Linux `/usr/lib`、Windows `%LocalAppData%\Programs\Python\Python313` 等）

内置 Python 支撑库位于 `src/EasyCon.Python/pylib/easycon/`（构建与发布时原样复制到产物旁的 `pylib/easycon/`，单文件发布也不打进 exe 内部），查找失败时抛出明确 `DirectoryNotFoundException`（也可用环境变量 `EZCON_PYTHON_LIB` 指定）。

## 3. `easycon` 模块 API 概览

精确签名以自动生成的 `typings/easycon/__init__.pyi` 与 `python-api.md` 为准。运行期 `easycon.<port>` 的成员直接由契约接口（`IPadInput`、`ICaptureSource` 等）反射投影，C# PascalCase 方法映射为 Python snake_case。

| 端口/入口 | 底层能力 | 示例 |
|---|---|---|
| `easycon.pad` | `IPadInput` | `easycon.pad.click_buttons(easycon.pad.A, 100)`、`press_buttons`、`release_buttons`；多按键用 `+` 相加（如 `easycon.pad.A + easycon.pad.B`） |
| `easycon.capture` | `ICaptureSource` | `capture_full_frame()`（返回 Base64 PNG 或 `None`）、`capture_frame` |
| `easycon.vision` | `IVisionService` | 模板匹配 / 图像处理契约方法 |
| `easycon.ocr` | `IOcrService` | `easycon.ocr.recognize(image, lang=None)` 等（支持自定义 binder） |
| `easycon.inference` | `IInference` | 本地模型推理契约方法 |
| `easycon.audio` | `IAudioService` | 音频标签识别契约方法 |
| `easycon.console` | `IConsoleIo` | `easycon.console.print(...)`、`alert(...)`（`print()` 也会重定向到宿主控制台） |
| `easycon.delay(seconds)` / `sleep` | 延时（泵送定时器并响应取消） | `easycon.delay(0.5)`（秒，支持小数） |
| `easycon.check_cancel()` | 协作式取消检查 | 取消时抛 `easycon.errors.CancelledError` |
| `easycon.quit()` | 请求提前退出 | 结束定时器循环并结束当前脚本主体（宿主按正常完成处理） |
| `easycon.run()` | 阻塞泵送定时器直到没有活动定时器或调用 `easycon.quit()` | `easycon.run()` |

`easycon.pad` 的按键/摇杆标识为模块预定义常量（`A`、`B`、`X`、`Y`、`L`、`R`、`ZL`、`ZR`、`MINUS`、`PLUS`、`LCLICK`、`RCLICK`、`HOME`、`CAPTURE`、`TOP`、`TOP_RIGHT`、`RIGHT`、`DOWN_RIGHT`、`DOWN`、`DOWN_LEFT`、`LEFT`、`TOP_LEFT`、`LS`、`RS`），每个常量占一个互斥二进制位，多个按键用 `+` 相加（如 `easycon.pad.A + easycon.pad.B`）。按键接口不再接受字符串；文件读写与环境信息请直接使用 Python 标准库（`open`、`os.environ`、`sys.argv` 等），`easycon` 不再重复导出 `files` / `env` 以及插件加载/卸载函数（插件由 CLI `--plugin` / `--enable-plugins` 或宿主 `PythonSessionOptions` 加载）。

当某个能力未装配（如 CLI 未连接采集卡时的 `capture`、未连接手柄时的 `pad`），访问对应端口方法会抛出明确异常提示该能力不可用，而不是空指针崩溃。

## 4. 定时器与线程模型

- 每次 Python 脚本在宿主创建的专用单线程（名为 `EasyCon.Python.Script`）上执行，使用 `Py.GIL()` 进入解释器。
- 定时器在 `easycon.timers` 中注册（`register(fn, interval, *args, persistent=False, repeat=True)` 返回整数 timer id，`unregister(timer_id)`，`unregister_all()`）。
- Python 回调由脚本线程在 `easycon.delay` / `easycon.run` / 结束泵送（drain）时统一驱动，**不创建 Python 后台线程**；因此脚本和插件代码不要直接触碰 GUI 控件（如需通知界面，通过 `easycon.console` / 宿主日志）。
- `persistent=True` 的定时器不会阻止 `drain` 自动结束，会话结束统一 `unregister_all()`。
- 协作式取消：宿主 `CancellationToken` 取消时，`easycon.check_cancel()` / `delay` 抛出 `CancelledError`，宿主映射为 `OperationCanceledException`。

## 5. 插件机制（参照 Blender Add-on 的 register/unregister）

### 目录与清单

每个插件是一个目录，内含 `ezcon_plugin.toml` 与入口 Python 文件（默认 `__init__.py`，可由 `entry` 指定）：

```toml
[plugin]
id = "hello_ezcon"
name = "Hello EasyCon"
version = "1.0.0"
api_version = "1.0"
entry = "__init__.py"
# dependencies = ["other_plugin"]   # 可选：先加载依赖
# permissions = ["input", "capture"] # 可选：仅声明，非沙箱强制
```

清单字段由 `PythonPluginManifest` 解析（`TomlLite` 支持双引号字符串与单引号字面量字符串、数组、注释）：
- `id` 必填且需合法；同一 `PythonPluginHost` 内不允许两个不同目录的同名 id。
- `api_version` 默认 `"1.0"`，仅接受 `"1"` / `"1.0"`。
- `entry` 必须解析在插件目录之内（拒绝 `../` 逃逸路径）。
- **`permissions` 只是用户可读的能力声明，不构成安全沙箱**；执行即拥有当前脚本全部宿主能力。

### 入口与生命周期

插件模块顶层必须定义可调用的 `register()`，建议定义 `unregister()`：

```python
_counter = {"n": 0}

def _on_tick():
    _counter["n"] += 1

def register():
    import easycon
    _counter["id"] = easycon.timers.register(_on_tick, 0.5)
    print("[plugin] loaded")

def unregister():
    import easycon
    if "id" in _counter:
        easycon.timers.unregister(_counter.pop("id"))
    print("[plugin] unloaded")
```

加载与卸载语义（`src/EasyCon.Python/Plugins/PythonPluginHost.cs`）：
- 使用独立的模块名 `_ezcon_plugin_<sanitized_id>_<counter>` 通过 `importlib.util.spec_from_file_location` 执行并加入 `sys.modules`，支持插件目录内 `import` 子模块。
- `register()` 抛异常时，宿主尽力调用已定义的部分 `unregister`，并从 `sys.modules` / `sys.path` 清理本次残留后抛出带 Python traceback 的异常。
- **依赖与顺序**：`dependencies` 中列出的兄弟插件目录（`../<dep>`）会先递归加载，循环依赖会被检测并拒绝；卸载按加载的逆序执行 `unregister`。
- **自动清理**：会话结束时宿主 `finally` 会卸载所有插件（脚本异常退出或调用 `easycon.quit()` 同样执行）。

### 安全边界（对应 Blender WITH_PYTHON_SECURITY）

- 项目 `plugins/` **不会默认自动执行**：只有 CLI 显式 `--plugin <目录>` / `--enable-plugins`、或 GUI/服务端会话设置 `PythonSessionOptions.PreloadPlugins` / `PythonSessionOptions.EnablePlugins = true` 时才会加载；`easycon` 模块不导出插件加载/卸载函数。
- Python 代码本身不是沙箱，运行不可信来源的 Python 脚本或插件前需用户自行确认。

## 6. GUI 与 Server 集成

- GUI（`MainWindowViewModel`）支持打开/另存为 `.py` 文件（文件树激活 `.py` 时以代码页打开）。保存对话框默认扩展名跟随当前 `.py` 文件。
- 运行时 GUI 将编辑器内容与文件名交给 `ScriptRunService`（经 Server `ScriptRunRequest`）：`EntryName` 或文件路径以 `.py` 结尾时走 `ScriptRunService` 的 Python 分支（复用宿主 `ScriptHostAssembler` 装配的 `CapabilitySet` 与 `PythonScriptRunner`），否则走 ECS 编译执行。`RemoteScriptService.CompileAsync` 对 `.py` 直接返回可运行，不走 ECS 语法编译。
- 桥对象生命周期：每次 `PythonSession.Execute` 的 `finally` 会卸载插件、解绑 `easycon._bridge` 并调用 `bridge.Invalidate()`；失效后残留的 Python 回调再访问 `easycon` 会得到 `ObjectDisposedException`，不会触碰已释放的宿主资源。

## 7. 相关源码位置

- 嵌入与桥接：`src/EasyCon.Python/`（`PythonEngine`、`PythonSession`、`PythonBridge`、`PythonPortCatalog`、`PythonStubGenerator`）
- 插件系统：`src/EasyCon.Python/Plugins/`（`PythonPluginHost`、`PythonPluginManifest`、`TomlLite`）
- 支撑 Python 包：`src/EasyCon.Python/pylib/easycon/`
- Core 入口与运行集成：`src/EasyCon.Core/Scripting/PythonScriptRunner.cs`、`src/EasyCon.Core/Scripting/ScriptRunService.cs`
- CLI 命令：`src/EasyCon2.CLI/PythonCommand.cs`（`py` / `pyi` / `initpy`）、`src/EasyCon2.CLI/InitCommand.cs`
- 单元测试：`test/EasyCon.Tests/Python/`
