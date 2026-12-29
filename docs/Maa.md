# Maa 架构

> 状态：✅ 已实施。本文描述 `src/EasyCon.Core/Maa/` 的当前代码结构。
> 相关：[Framework.md](Framework.md)、[Script.md](Script.md)、[Functions.md](Functions.md)。

EasyCon 通过 [MaaFramework](https://github.com/MaaXYZ/MaaFramework) 提供 ECS 标签识别、OCR 和设备协调能力。
所有 Maa 代码位于 `src/EasyCon.Core/Maa/`，原生版本固定 **6.0.0**，C# binding **5.10.0**。

## 1. 组合根：MaaHostSession

`MaaHostSession` 是应用级组合根，并列持有输入、采集和运行协调三块，GUI/CLI/Flow 共用同一宿主：

```
MaaHostSession
  ├─ FrameHub Frames        — 独立采集连接、帧存储
  ├─ IControllerSession Controller  — 独立手柄连接、输入所有者
  └─ HostRunCoordinator Runs       — 统一停止域
```

输入模块（`PadSession`）和采集模块（`FrameHub`）互不引用，各自管理连接生命周期。`MaaControllerBinding` 只在运行期借用端口，不拥有连接。

## 2. 模块独立性

模块边界由 `MaaBoundaryTests` 强制：

| 模块 | 拥有 | 不引用 |
|---|---|---|
| `PadSession` | 串口协议连接、连接代次、输入所有者 | `EasyCon.Capture` / `IFrameHub` / `MaaFramework.Binding` |
| `FrameHub` | 采集连接、帧存储、来源代次 | `PadSession` / `NintendoSwitch` / `IControllerSession` |
| `MaaControllerBinding` | 自身的 native 对象（Tasker/Resource/Controller） | 对方模块的私有类型 |

选择手柄端口不改变采集源，选择采集源不重置手柄。连接状态、断开、重连、错误和释放各自归属本模块。

## 3. 输入与手柄协议

### 3.1 MaaControllerSession

`MaaControllerSession` 是手柄模块公开门面，包装 `PadSession`。每次运行持有独立的 `MaaControllerBinding`；手动输入使用单独的绑定（null owner）。

- **`TryConnect`**：排空活动运行、续约手动绑定、发送 `device.connect`、启动 `LinkStart`。
- **`BeginRun`**：校验 epoch、排空手动队列、释放中性报告、转移输入所有权、创建 `MaaControllerBinding`、返回 `ControllerRunLease`。
- **`EndRun`**：取消、停止绑定、释放输入、所有权转回 null、续约手动绑定。
- 手动输入通过 `ManualInputQueue` 异步投递，容量上限 **256**；满队列时清掉待执行项并执行中性收尾。

### 3.2 MaaControllerBinding

Maa 原生句柄的独立停止域。只借用所绑模块，不连接/销毁另一模块。

- **输入绑定**：`pad` + `owner` + 可选 `frames`。创建 `MaaCustomController`，设置 `ScreenshotUseRawSize=true`，加载 bootstrap 资源，创建 `MaaTasker`。
- **仅采集绑定**：`MaaControllerBinding.CaptureOnly(frames)`，无手柄，只取帧租约。
- **`Send`**：校验所有权，序列化命令为 JSON，调用 `Native.Shell`，反序列化应答，校验 requestId 和 accepted。
- **`Screenshot`**：调用 `Native.Screencap`，从 `MaaImageBuffer` 取缓存 PNG。
- **`ReleaseInput`**：调用 `Native.Inactive`，写出中性报告。
- **`Stop`**：`_tasker.Stop().Wait()` 后获取锁。

**Callbacks**（`IMaaCustomController`）：名称 `EasyCon.Controller`，`GetFeatures` 返回 `UseKeyboardDownAndUpInsteadOfClick`。`Screencap` 从 FrameHub 取最新帧；`Shell` 反序列化 `ControllerCommand`（协议 `easycon.controller/1`），校验 requestId，通过 `_seenRequests`（上限 1024）去重，委托 `PadSession.Execute`。Touch/Click/Swipe/StartApp 均返回 false（纯键盘控制器）。

### 3.3 MaaPadInput

ECS 六输入操作的 Maa 适配器。延迟和释放在同一可取消的 Shell 回调中完成：

| ECS 操作 | Maa 协议命令 |
|---|---|
| `ClickButtons` | `input.pulse` |
| `PressButtons` | `input.down` |
| `ReleaseButtons` | `input.up` |
| `ClickStick` | `input.pulse` |
| `SetStick` | `input.down`（非中心）/ `input.up`（中心） |
| `ChangeAmiibo` | `amiibo.index` |

### 3.4 停止序列

停止先取消业务入口，再停止当前绑定的 Tasker、排空回调、经 Inactive 释放输入并确认中性报告写出，最后转交 epoch。写出确认来自实际连接的 `BytesSent`，不表示游戏已执行。掉线记录 `ReleaseUnconfirmed`，重连成功并确认中性报告后才恢复输入。

## 4. 采集与帧

### 4.1 FrameHub

独立采集模块。连接级唯一生产者，重连保留同一 `FrameStore`。

- **帧规格**：BGR8、**1920×1080**；像素与元数据在同一槽发布，整帧 PNG 按槽缓存。
- **帧超时**：5 秒。健康检查定时器：250 ms。
- **`AcquireLatest`**：校验 epoch + 新鲜度。
- **`AcquireUsage`**：返回 `CaptureUsageLease`，允许多消费者；来源变更/断开/超时时全部取消。
- **平台枚举**：Windows DirectShow（DevicePath/moniker 身份），macOS AVFoundation（uniqueID 升序），Linux V4L2（`/dev/v4l/by-id`）。同名项不覆盖；未知/消失来源不回退 0 号。未提供可核实枚举映射的 GUI 后端明确失败。

### 4.2 SourceOwnership

进程间独占来源锁。使用 `FileStream`（`FileShare.None`），不使用有线程亲和性的 Mutex。锁文件位于 `{TempPath}/EasyCon/ownership/{SHA256}.lock`。

## 5. 运行协调

### 5.1 HostRunCoordinator

顶层统一停止域。模块按需登记依赖，不从另一模块的状态推断连接。

`Run(entryKind, source, requiresInput, token, execute, requiresCapture, ...)` 创建 `HostRunScope`，按需调用 `RequireInput`/`RequireCapture`，执行动作，捕获状态（Succeeded/Failed/Cancelled），写诊断 JSON 到 `{LocalAppData}/EasyCon/run-reports/run-{runId}.json`，最多保留 **128** 份。

### 5.2 HostRunScope

单次运行按需借用两个模块。纯计算不取硬件租约；已有图片的 OCR 不登记采集依赖。

- `RequireInput` → `controller.BeginRun`，注册取消回调 → `DeviceLost`。
- `RequireCapture` → `frames.AcquireUsage`，注册取消 → `CaptureLost`/`HostShutdown`；可选等待首帧（FrameTimeout 截止）。
- `Finish`：停止输入租约、释放采集租约。检测运行中连接变更。

## 6. 标签转换

### 6.1 LegacyLabelCatalog

从 `.IL` 文件发现标签。按有序来源扫描，第一个成功解析的同名标签胜出（坏 JSON 不占名，shadowed → 警告）。每文件计算 SHA256 摘要。

### 6.2 MaaLabelConverter

将旧 `.IL` 标签转换为版本化 Maa 派生资源。转换器版本 `"easycon.labels/3"`。**不改写源文件**。

```powershell
# 参数是 ImgLabel 目录本身，不再追加 ImgLabel
ezcon labels convert ./ImgLabel --output ./.easycon/maa-cache --compatibility LegacyGui
ezcon labels convert ./project --recursive --output ./converted
```

**模板标签**：校验搜索方法（SqDiffNormed / CCorrNormed / CCoeffNormed / MaskedSqDiffNormed / EdgeDetectXY / EdgeDetectLaplacian），校验模板 ≤ ROI，通道归一化为 BGR。

**编译期格式校验**：结构规则集中在 `EasyCon.Capture/ImgLabelFormat`（纯 OpenCV，不加载 Maa），转换与编译共用。server 运行编译（`ScriptRunService.Compile`）与 CLI `run`/`compile`/`modules` 经 `MaaLabelConverter.FormatChecker(discovery)` 注入 `CompileOptions.LabelFormatCheck`，绑定器在 `@label` 引用处直接报 **ECX0119**（`ImageLabelInvalid`，带行号），不再等到运行期转换才失败。OCR 标签编译期只查 ROI/内容（模型校验需要 profile，在转换期执行）。GUI 本地编辑器编译不引用 Core、不做格式校验；权威校验在提交 server 后的编译阶段。

| 旧方法 | 分数转换 | 执行策略 |
|---|---|---|
| SqDiffNormed | `100*(1-r)` | Maa TemplateMatch 后同帧兼容确认 |
| CCorrNormed | `100*r` | 同上 |
| CCoeffNormed | `50*(r+1)` 即 `((r+1)/2)*100` | 同上 |
| MaskedSqDiffNormed（透明匹配） | `100*(1-r)` | CustomRecognition 使用原 alpha 掩码 |
| EdgeDetectXY / EdgeDetectLaplacian（边缘匹配） | `((r+1)/2)*100` | CustomRecognition 使用原预处理 |

路由策略：`native-with-integer-verification`（原生可执行）、`mask-semantics`（掩码）、`preprocess-semantics`（边缘）、`ocr-profile-pilot`（文字标签）。取整：LegacyGui 截断，LegacyCli 向上取整。

**生成产物**：`pipeline/{legacy.native.json, legacy.compat.json, bootstrap.json}`、`image/legacy/{digest}.png`、`easycon/{labels.index.json, conversion.report.json, manifest.json}`。缓存根 `{LocalAppData}/EasyCon/maa-cache/{项目路径摘要}`。同转换器版本最多保留 **8** 份。写临时目录、真实 Maa 装载预检后再原子发布。

`ScoreCondition(entry, comparison, threshold, profile)` 生成 `EasyCon.LegacyScoreCondition` 的 Custom 参数，用于复刻旧整数条件。

### 6.3 GenerationLease

派生目录的活跃引用计数。旧运行不会在退出时删除自己的版本。`Prune` 保留 8 份，只删除有有效 manifest 的目录。

### 6.4 MaaResourceBundleLease

原生会话拥有的短路径元数据/模型副本。图像经内存加载，不在此复制。创建临时目录 `ec-maa-{guid}`。Windows 拒绝路径 ≥ 240 字符。释放时校验边界、拒绝 reparse point、递归删除。

## 7. 识别架构

### 7.1 MaaRecognitionSession

专用识别 Tasker。显式图像始终由调用方提供（优先原始 BGR Mat，也支持 PNG），不绑定控制器，不在内部重新截图。

- 每个识别会话使用独立无硬件 Tasker（`MaaController.Null`），串行执行，等待队列上限 **32**。
- **标签在会话构造时一次性读入内存**（标签 JSON + 解码后的模板 Mat），请求期不再 `ReadLabel`/重复解码；会话释放时统一Dispose。
- 原始图像经 `MaaImageBuffer.TrySetRawData` 上传（原生内部 clone，CV_8UC3 连续内存）；兼容回调经 `TryGetRawData` 零拷贝借用原生像素，仅回调期间有效。PNG 路径保留为兼容回退。
- 每张不同的原生模板执行一次真实 `TemplateMatch` 自匹配探针，确认模板已装入同一资源。缺失/损坏/解码/探针失败阻止启动。
- 每次请求完成后提取托管结果、清原生历史。
- Pipeline 元数据与模型复制到会话拥有的短 TEMP 目录；源 generation 保留。Windows 装载路径超出保守预算时明确失败。

### 7.2 MaaVisionService

旧标签查询的 Maa 入口。一次查询固定一帧；native 和 compat 结果经同一分数适配器。

`MatchImage` 流程：
1. 预检标签（`generation.Preflight`）。
2. 校验图像尺寸（必须 1920×1080）。Mat 入口直接校验；PNG 入口先解码一次。
3. `native-with-integer-verification` 路由：查询 native TemplateMatch，解析 best box/score；再查询 compat Custom recognition，找到 raw 元素，计算旧整数。两次查询都传原始 Mat，避免原生侧重复 PNG 解码。
4. 路由判定：`native-no-candidate`（无 native hit）、`integer-boundary`（native int ≠ compat int）、`best-box-semantics`（框不同）、`native-verified`（一致）。

`MatchLabel` 与 Server 识别 API 直接使用 `FrameLease.Mat`，不触发整帧懒 PNG 编码。`ImageDigest` 为调用方提供字节的 SHA256（PNG 入口哈希 PNG，Mat 入口哈希原始像素）。

### 7.3 MaaOcrService

显式模型 profile 的 Maa OCR 试点。已有图片不借用采集或输入。

- `Backend = "maa"`。`LastConfidence`（int，原始均值×100 截断），`LastRawConfidence`（double）。
- `Recognize`：解码图像，ROI 宽高 ≤0 时从收敛坐标到图片边界，空区域返回 `OCR ARGS ERR!`；无效图片/失败返回空串并记日志；取消单独传播。
- 成功结果更新 `LastConfidence`；提前返回/失败/仅 Init 保留先前置信度。
- 每次独立 ECS 调用有新 OCR 状态；Flow 的 `script.run` 也创建独立状态。

## 8. OCR 试点

```powershell
# 唯一联网步骤：下载固定 SHA-256 的官方中英 PP-OCR v4
ezcon maa models install ./maa-ocr-pilot
ezcon maa doctor --ocr-profile ./maa-ocr-pilot/ocr-profile.json
ezcon run ./script.ecs --ocr-profile ./maa-ocr-pilot/ocr-profile.json
# GUI：设置页填 OCR profile 路径；CLI 用 --ocr-profile 传入
```

- `MaaModelInstaller` 下载固定摘要的 det.onnx / rec.onnx / keys.txt，生成 `ocr-profile.json`。
- `MaaOcrProfile`（schema `easycon.maa-ocr/1`）校验模型 ID、语言、PSM、SHA256。试点 profile 只声明 `chi_sim` / `eng`、DEFAULT 引擎、SINGLE_LINE 页面模式、`only_rec`。其它语言/路径/选项无唯一映射时初始化失败。`.traineddata` 不当作 ONNX 模型加载。
- 文字标签使用相同 profile 的 chi_sim 映射，在 Custom 回调内调用当前 Context 的 OCR 节点，保留 Trim、编辑距离及置信度相乘逻辑。
- **中英模型仅为试点，PP-OCR 与 Tesseract 的文本/置信度数值等价尚未证明；日文模型未配置。** 未显式启用 profile 时保留原 OCR 默认后端。

## 9. 环境与诊断

### 9.1 MaaEnvironment

固定版本原生运行时，首次 Maa 操作时惰性加载。根目录 `{LocalAppData}/EasyCon/maa/6.0.0`。

- 创建 `host-bootstrap-v1/pipeline/host.json`（`DirectHit` + `DoNothing`），不含模型。
- 断言 `MaaGlobal.Shared.Version == "6.0.0"`。
- `LoadBootstrap`：设置 `InferenceDevice=CPU` + `InferenceExecutionProvider=CPU`，避免每个短任务触发 GPU 推理设备初始化。

### 9.2 MaaHostDiagnostics

无硬件发行目录自检（`ezcon maa doctor`）：

- **`CheckRuntime`**：加载 bootstrap，创建 Null Tasker，检查 IsInitialized，PNG 往返（OpenCvSharp `Mat` ↔ `MaaImageBuffer`），DirectHit 识别，Windows 枚举已加载 Maa*/OpenCvSharpExtern 模块路径。
- **`CheckOcr`**：加载 OCR profile，Init eng，渲染 "12345" 图像，识别并校验。

### 9.3 运行报告

运行报告写入本机应用数据目录 `EasyCon/run-reports/`，最多保留 128 份，包含业务状态、native 状态、错误、兼容 profile、有效配置和清理结果。Maa binding 的 `GetInfo` 中未绑定模块状态为 null，绑定能力与就绪状态单独列出，不能用作应用总连接开关。

## 10. CLI 命令

| 命令 | 用途 |
|---|---|
| `ezcon maa doctor [--ocr-profile]` | 检查发行目录的 Maa 原生依赖、bootstrap、显式图像及 PNG 桥接；不连接硬件 |
| `ezcon maa models install <dir>` | 下载固定摘要的中英 PP-OCR v4 模型，生成 OCR profile |
| `ezcon labels convert <dir> [--output] [--recursive] [--compatibility] [--ocr-profile]` | 将 ImgLabel 目录转换为独立 Maa 资源；不改写源文件 |

## 11. 所有权与借用模型

| 对象 | 所有权 |
|---|---|
| `PadSession` | 独占物理协议连接、连接代次及输入所有者 |
| `FrameHub` | 独立采集连接、生产者和帧存储 |
| `MaaControllerBinding` | 固定输入所有者/epoch 和可选帧源代次；只拥有自己的 native 对象 |
| `HostRunScope` | 按需登记输入/实时采集依赖；已有图片的计算不登记采集依赖 |
| `CapabilityLease` | 逐项管理 OCR/推理资源；新建默认资源始终由创建方释放 |
| `GenerationLease` | 派生目录引用计数；旧运行退出不删除自己的版本 |
| `MaaResourceBundleLease` | 会话拥有的短路径元数据/模型副本 |
| `SourceOwnership` | 进程间来源独占锁 |