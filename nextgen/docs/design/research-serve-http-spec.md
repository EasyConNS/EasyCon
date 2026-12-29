# .NET serve HTTP / MCP / Flow 接口规格（调研存档，代码核实版）

来源：serve-mcp-surface 子代理报告（2026-12-29），基线 ng worktree。设计对照用原始规格，勿改。

## 0. 重点结论

1. CLI `serve` 只有 Flow HTTP，没有任何 MCP。`src/EasyCon2.CLI/ServeCommand.cs:31-32` 只构造 `FlowServiceState()`（无桥、自持设备）+ `FlowServiceHttp(state, port)`。MCP loopback HTTP 端点 `/mcp` 只存在于 GUI（`src/EasyCon2.Avalonia/App.axaml.cs:294-322`，端口 `EC_MCP_PORT` 默认 19390）；CLI `--mcp` 是纯 stdio（`Program.cs:29` args[0]=="--mcp"，:625-653 独立装配另一个 FlowServiceState，不启 HTTP）。Rust 对齐 serve 只需 `/api/*` 一个监听器；无鉴权、仅 127.0.0.1。
2. 采集卡预览没有任何专用 HTTP 端点——全仓 HttpListener 只有 FlowServiceHttp.cs 与 McpServerHost.cs；无 MJPEG/WebSocket/snapshot/静态文件。HTTP 客户端取像素唯一通道 = `POST /api/node/run`（type=capture.frame）→ `outputs.image` = Base64 PNG，客户端自行轮询。MCP get_frame/capture_frame 内部生成半分辨率 JPEG，但 MCP 导出桥把图片降级为提示文本不传字节（McpServerHost.cs:267-269）——MCP 也不是预览通道。
3. serve --port 默认 19391；appDir = AppDomain.CurrentDomain.BaseDirectory（可执行文件目录，不是 cwd），用于 /api/flow/run 相对 path、image.file/script.run 相对路径，经 GET /api/options 的 appDir 暴露（FlowServiceHttp.cs:144,218）。CLI --mcp 工作区根则是 Directory.GetCurrentDirectory()（Program.cs:629）。

## 1. HTTP API 全表（FlowServiceHttp，CLI serve 与 GUI 内嵌共用）

宿主 `src/EasyCon.Core/Flow/FlowServiceHttp.cs`。HttpListener 前缀 `http://127.0.0.1:{port}/`（:38），无鉴权。响应统一 application/json、camelCase、不缩进（:18-22,:262-269）。

通用行为：
- 路由 (method,path) 精确匹配 switch（:87-242）；未匹配 → 404 空 body（:240）。
- 未处理异常 → 500 `{"error":"<ex.Message>"}`（:72-75）。
- 空/空白 body 按 `{}` 处理（:245-252）；非法 JSON 大多数端点直接抛 JsonException → 500，只有 /api/node/run 显式捕获 → 400。
- GetInt 只认 JSON number 且可转 int32 否则缺省（:254-256）；GetString 只认 string 否则 null（:258-260）。
- 无 SSE/WebSocket/流式；进度靠轮询 GET /api/flow/status。

| # | 方法+路径 | 请求 | 成功响应 | 失败 |
|---|---|---|---|---|
| 1 | GET /api/health (:89) | — | 200 `{"ok":true,"service":"easycon-flow"}` | — |
| 2 | GET /api/nodes (:93) | — | 200 节点目录原始 JSON（§4.1） | — |
| 3 | GET /api/device/video (:97) | — | 200 `{connected,sources[],error}` | 枚举异常仍 200，error 带消息 |
| 4 | POST /api/device/video/connect (:101) | `{"index":int=-1,"api":int=0}` | 200 `{"ok":true}` | 400 `{"ok":false,"error":"视频源打开失败: [{index}]"}` |
| 5 | POST /api/device/video/disconnect (:112) | 忽略 body | 200 `{"ok":true}` | 采集循环未退出 → 500 `{"error":"视频源仍在停止中"}`（FlowServiceState.cs:98） |
| 6 | GET /api/device/mcu (:117) | — | 200 `{"connected":bool,"ports":["COM3",...]}`（ECCore.GetDeviceNames()，FlowServiceState.cs:107-111） | — |
| 7 | POST /api/device/mcu/connect (:121) | `{"port":string="mock"}` | 200 `{"ok":true}` | 400 `{"ok":false,"error":"单片机连接失败: {port}"}`（异常追加 `": {ex.Message}"`，FlowServiceState.cs:137-139） |
| 8 | POST /api/device/mcu/disconnect (:131) | 忽略 body | 200 `{"ok":true}` | — |
| 9 | POST /api/flow/run (:136) | `{"path":string}` 优先于 `{"json":string}` | 200 `{"runId":"run-001"}`（run-{seq:000}，FlowServiceState.cs:295） | 400 `{"error":"图文件不存在: {full}"}` / `{"error":"需要 path 或 json 字段"}` / `{"error":"<FlowParseException.Message>"}` |
| 10 | POST /api/flow/stop (:176) | `{"runId":string}`（缺省 ""） | 恒 200 `{"ok":true}`，未知 runId 静默 no-op（FlowServiceState.cs:333-337） | 仅非法 JSON → 500 |
| 11 | GET /api/flow/status?runId= (:184) | query 可选；空=列全部 | 200 `{runs:[...]}`；未知 runId → `{"runs":[]}` | — |
| 12 | POST /api/node/run (:191) | FlowNodeRunRequest | 200 FlowNodeRunResult(ok=true) | 400 同形状(ok=false)；非法 JSON → 400 `{"error":"请求体解析失败: {msg}"}`；反序列化 null → 400 `{"error":"请求体为空"}` |
| 13 | GET /api/options (:215) | — | 200 `{"appDir":"<BaseDirectory>","ocr":{...}}` | — |
| 14 | POST /api/options (:223) | `{"ocrBackend":string必填,"ocrModelDir":string?}` | 200 `{"ok":true,"ocr":{...}}` | 400 `{"error":"需要 ocrBackend 字段"}` 或 `{"ok":false,"error":"<原因>"}` |

GET /api/device/video（FlowServiceState.cs:61-73）：
```json
{"connected":false,
 "sources":[{"index":0,"name":"USB Video","id":"V4L2:/dev/v4l/by-id/...","backend":"V4L2","temporary":false}],
 "error":null}
```
- id：持久设备 `"{backend}:{stableId}"`；无稳定 id `"temporary:{枚举会话Guid}:{backend}:{revision}:{index}"`（CaptureSourceCatalog.cs:70-72）；temporary=!Persistent。
- 枚举：Windows DSHOW、Linux 读 /sys/class/video4linux（+/dev/v4l/by-id 稳定链接）、macOS AVFOUNDATION（CaptureSourceCatalog.cs:34-63）；backend=VideoCaptureAPIs 枚举名字符串。
- api=OpenCV VideoCaptureAPIs 数值，0=ANY → 按 OS 解析（Win DSHOW/Linux V4L2/mac AVFOUNDATION，CaptureSourceCatalog.cs:29-32）。CLI 独立模式透传 api；GUI 桥接忽略 api（FlowServiceState.cs:75-87、FlowDeviceBridge.cs:22-23）。

GET /api/flow/status（FlowServiceState.cs:340-375）：
```json
{"runs":[{
  "runId":"run-001","name":"图名","status":"running",
  "steps":12,"totalMs":3456,
  "error":null,"errorNode":null,
  "events":["nodeEnd n1 capture.frame 31ms","nodeReuse n2 ocr.text 0ms"],
  "records":[{"id":"n1","type":"capture.frame","count":3,"reused":1,"lastMs":31.0,"totalMs":95.0}]
}]}
```
- status ∈ running|completed|error|watchdog|stopped（:316-322,:507；stopped=外部取消）。
- events 文法（FlowExecutor.cs:91,97,113-115,131 + FlowServiceState.cs:327）：`nodeEnd {id} {type} {ms}ms`、`nodeReuse {id} {type} {ms}ms`、`watchdog maxSteps`、`watchdog timeout`、`error {id} {msg}`、`fatal {msg}`。
- 运行句柄常驻内存字典不清理——status 缺省返回进程生命周期内全部运行。

POST /api/node/run 请求（FlowServiceState.cs:482-487，FlowGraph.JsonOpts 反序列化：允许注释与尾逗号，camelCase）：
```json
{"type":"capture.frame","params":{"waitForNew":true,"timeoutMs":2000},
 "inputs":{"x":100,"y":200,"w":640,"h":480}}
```
或图模式 `{"graph":"<图JSON字符串>","nodeId":"n2"}`。响应（:493-498 camelCase）：
```json
{"ok":true,"ms":31.4,"reused":false,"error":null,"port":null,
 "outputs":{"image":"<Base64 PNG>","frameIndex":123}}
```
失败：`{"ok":false,"ms":0.0,"reused":false,"error":"<原因>","port":null,"outputs":{}}`（超时/异常 ms 为实际耗时）。错误文案全集（FlowServiceState.cs:394-458）：
- `"graph 模式需要 nodeId"` / `"图中不存在节点: {id}"` / `"需要 type，或 graph + nodeId"` / FlowParseException 消息
- `"节点类型 {type} 属于 actuation 层（会驱动设备），不支持单节点试跑"`
- `"试跑不得执行 {type}（actuation 层，会驱动设备）"`（ExecuteGuard 兜数据边间接驱动，:440-444）
- `"试跑超时（15 秒）"`（硬编码 timeoutSec=15，:394；HTTP 不可调）
- 节点运行时错误（§4.3）。
port=exec 出口："true"/"false"（compare、text.contains、vision.changed）、"out"/"done"（state.step）、null（单出口）。

GET/POST /api/options 的 ocr 对象（FlowServiceState.cs:197-212）：
```json
{"backend":"none","modelDir":null,"engineCreated":false,"error":null,
 "options":["none","tesseract","ppocr","maa"]}
```
POST 错误文案（:170-194）：`"未知 OCR 后端: {backend}（可选 none | tesseract | ppocr | maa）"`、`"ppocr 后端需要 modelDir（PP-OCR ONNX 模型与字典目录）"`、`"maa 后端需要 modelDir 指向 OCR profile JSON"`、`"OCR profile 无效: {msg}"`、`"busy: OCR 后端仍由运行/试跑借用"`（活跃运行上下文时拒切）。backend 归一 trim+lower。引擎懒建：tesseract 用 {BaseDirectory}/Tessdata（:241-243），ppocr=PaddleOnnxOcr(modelDir)，maa=MaaOcrService(MaaOcrProfile.Load(modelDir))；装配失败记入 error（:247-250）。

## 2. 采集卡预览专节

结论：轮询式 Base64 PNG，唯一通道 POST /api/node/run。无 MJPEG/快照/流端点、无帧率参数、无专用 preview 路由。

- 取帧请求 `{"type":"capture.frame","params":{...},"inputs":{...}}`。
  - inputs.x/y/w/h（number，可数据边）：缺省 -1=整帧（FlowNodeRuntime.cs:215-218）。任一为负 → 整帧 Base64 PNG（FrameHub.cs:237）；否则 ROI 裁剪（FrameDelegateFactory.CropToBase64）；0 尺寸 ROI 收敛 null → 节点抛 `"采集源未返回画面"`（ICaptureSource.cs:9-13）。
  - params.waitForNew（bool 默认 false）：等帧号推进再抓；params.timeoutMs（int 默认 2000 最小 1）：等待上限，超时按当前帧继续并写警告日志，5ms 轮询帧号，可被停止令牌打断（FlowNodeRuntime.cs:484-504）。源不提供帧号直接取当前帧。
  - 输出 outputs.image=Base64 PNG（整帧 1920×1080 或 ROI），outputs.frameIndex=long|null（单调累计帧号）。
- 图像规格：采集管线恒定归一化 1920×1080 BGR。相机打开请求 1920×1080+FourCC MJPG+30fps（src/EasyCon.Capture/CVCapture.cs:38-42）；FrameNormalization（FrameNormalization.cs:8-53）裁剪/旋转(0/90/180/270)/缩放，非 16:9 直接抛 `"采集画面不是 16:9，请明确配置裁剪或旋转"`（:40）不隐式拉伸。CLI serve 连接不传 normalization（默认无裁剪）。PNG 帧槽懒编码（FrameStore.cs:28）。
- 帧管线：FrameHub（src/EasyCon.Core/Maa/FrameHub.cs）连接级单生产者；FrameProducer LongRunning 线程阻塞 Read（FrameProducer.cs:53-101）；FrameStore 最新帧+原子引用计数租约 AcquireLatest 无锁（FrameStore.cs:107-121）。新鲜度门 FrameTimeout=5s（FrameHub.cs:34），帧龄超 5s 或 SourceEpoch 不符 → AcquireLatest null（:55-65）→ 节点报 `"采集源未返回画面"`；250ms 健康定时器触发 Unavailable(TimedOut)（:32,:104-115）。
- 多客户端：任意并发 /api/node/run 共享最新帧（租约引用计数），每次试跑独立装配能力租约（BuildRunContext，FlowServiceState.cs:250-288），OCR 引擎跨运行共享。无客户端数限制、无按客户端帧率控制——客户端自决轮询频率。
- 无采集卡/未连接：connect 打开失败 → 400 `{"ok":false,"error":"视频源打开失败: [{index}]"}`；未连接跑 capture.frame → 400 result error `"视频源未连接，capture.frame 不可用"`（FlowNodeRuntime.cs:212）；GET /api/device/video connected:false，枚举失败 error 带消息 sources:[]。
- MCP 帧工具不是预览通道：get_frame/capture_frame 走 ModelFrame（全帧 PNG → 半分辨率 JPEG q80，ModelFrame.cs:19-55），AiToolAIFunction 把 AttachedMessage 降级文本 `"[提示] 本工具还产生了图片附加内容，HTTP MCP 通道不支持图片，请改用 GUI 内置 Agent 查看。"`（McpServerHost.cs:267-269）——stdio 与 HTTP MCP 都拿不到图像字节。GUI 内置 Agent 是唯一能"看"图的消费者。

## 3. MCP 面

### 3.1 三个宿主形态

| 形态 | transport | 名称/版本 | 端点 | 危险工具 |
|---|---|---|---|---|
| CLI serve | 无 MCP | — | 仅 /api/*（19391） | — |
| CLI --mcp（必须 args[0]） | stdio（C# SDK StdioServerTransport，JSON-RPC 2.0 行分隔；横幅走 stderr） | easycon-cli / 1.0（Program.cs:645-646） | — | 默认过滤；--allow-dangerous（args.Contains，:640）开启 |
| GUI（App.axaml.cs:294-322） | loopback streamable HTTP 无状态 | easycon-gui / 1.0 | http://127.0.0.1:{EC_MCP_PORT|19390}/mcp（前缀 /mcp/） | 恒过滤（fail-closed） |

### 3.2 HTTP MCP 协议细节（McpServerHost.cs:68-227，对齐 GUI 面才需要）

- 无状态：每 POST 新建 StreamableHttpServerTransport{Stateless=true}+McpServer（:174-177）；无会话管理、无 Mcp-Session-Id。
- POST /mcp：body 单条 JSON-RPC；有响应 → 200 application/json 单条 JSON（非 SSE）；通知无响应 → 202 空 body；JSON 解析失败 → 400 空 body（:154-193）。
- GET /mcp → 405 text/plain 固定文案 `"text/event-stream not supported in stateless mode; use POST"`（:196-204）。
- DELETE → 200 空；其他方法 → 405 空；处理异常 → 500 空（:127-147）。
- 无鉴权仅 127.0.0.1。只注册 ToolCollection，无 resources/prompts（:37-41,:206-210）。
- 工具导出 ExportTools 过滤 RequiresConfirmation（:25-35）；schema 原样透传 IAiTool.Parameters；结果非 Success 文本追加 `"\n[状态] {Error|Retryable}"`（:263-266）；图片降级见 §2。

### 3.3 工具清单

CLI --mcp 导出集合（Program.cs:627-639；--allow-dangerous 才含 †）：

| 工具 | 输入 schema | 输出 | 标记 |
|---|---|---|---|
| glob_files | {pattern:string必}（** 递归，排除 .easycon/，≤200 条） | 文本"共 N 个匹配文件："+相对路径行 | Parallel |
| read_file | {path:string必}（工作区相对，拒绝对路径/..） | UTF-8 全文，>40000 字符截断 | Parallel |
| write_file | {path,content:string必}（≤200000 字符；写前快照 {root}/.easycon/history/） | `[成功] …已覆盖/已创建，共 N 字符。` | Parallel |
| edit_file | {path,old_string,new_string必,replace_all:bool=false} | `[成功] {path} 已替换 N 处。`；0 匹配/多匹配不唯一报错 | Parallel |
| list_skills | 无参 | 技能名+描述(≤300字)+关联工具+参考文档列表 | Parallel |
| read_skill | {skill_name必,reference?} | 技能正文或参考文档 | Parallel |
| flow_device_query | {kind:"video"|"mcu"|"nodes"，缺省 video} | JSON 字符串：VideoInfo/McuInfo/节点目录（与 HTTP 同形状；此处默认 JsonSerializer PascalCase，FlowServiceTools.cs:51-53） | Parallel |
| flow_device_connect † | {target:"video"|"mcu"必,action:"connect"|"disconnect"必,index:int,port:string} | `[成功] video connect（video 已连接=True，mcu 已连接=False）` | RequiresConfirmation |
| flow_run † | {graph:string|path:string}（path 相对 BaseDirectory） | `[成功] 已启动，runId=run-001（用 flow_control status 查询）` | RequiresConfirmation |
| flow_node_run | {type,params:object,inputs:object} 或 {graph:string,nodeId} | JSON {ok,ms(1位小数),reused,port,outputs}（FlowServiceTools.cs:200-207） | Exclusive |
| flow_control | {action:"status"|"stop"必,runId?}（stop 必填 runId） | status→FlowStatus JSON；stop→`[成功] 已请求停止 {runId}` | Parallel |

（FlowServiceTools.cs:14-21 注册 5 个 flow 工具；WorkspaceFileTools.cs:23；ListSkillsTool/ReadSkillTool。CLI 没有 execute_skill、编辑器工具、get_frame、eval_ecs、原子按键工具。）

GUI HTTP MCP（19390/mcp）额外导出（SharedTools 全集减 5 个 RequiresConfirmation）：
- 编辑器 6：read_script（start_line/end_line，16000 字符截断）、write_script（content,mode=replace|append）、edit_script（old_string/new_string/count=0全部）、grep_script（pattern 正则,context=2,ignore_case,max_results=50）、compile_script、format_script（DefaultTools.cs:13-46）。
- 运行观测 4：stop_script、get_device_status（四行状态文本）、get_logs（lines=20）、get_project_tree。
- 视觉/原子：get_frame（RequiresVision+ReturnsImage 无参；MCP 图片降级文本）、capture_frame（同）、ocr_frame（x/y/width/height/language，全帧 PNG 不压缩，输出 `[OCR {backend} 置信度 {n}%]\n{text}`）、eval_ecs（code，15s 超时，PRINT ≤200 行，无 Pad 天然只读）。
- 技能：execute_skill（skill_name+message，fork 子 Agent）。
- MCP 客户端适配器（GUI 消费外部服务器工具+resources/prompts，McpTools.cs:18-36）——动态、GUI 专属。
- 被 fail-closed 过滤的 5 个：run_script、press_button（key/duration_ms=100/times=1/interval_ms=100）、set_stick（key=LS|RS/x/y 0-255/duration_ms=300，0=保持）、flow_device_connect、flow_run。
- RequiresVision/ReturnsImage 是 IAiTool 契约（IAiTool.cs:54-60），编排器按模型能力门控；MCP 导出只按 RequiresConfirmation 过滤，视觉工具照常导出（结果降级文本）。

## 4. Flow 执行模型

### 4.1 *.flow.json 格式（src/EasyCon.Core/Flow/FlowGraph.cs）

```json
{"version":1,"name":"示例","maxSteps":3000,"timeoutSec":1800,
 "nodes":[{"id":"n1","type":"capture.frame","params":{"waitForNew":false},
           "inputs":{"x":0,"y":0,"w":640,"h":480},
           "slow":{"everyFrames":5,"onChange":true,"intervalMs":200}}],
 "exec":[["start","n1"],["n1","n2"],{"from":"chk.true","to":"hit"}]}
```
- camelCase；解析允许注释/尾逗号（JsonOpts :78-84）。缺省 version=1、maxSteps=3000、timeoutSec=1800（:12-20）。
- exec 边双形态：数组 ["from","to"] 或对象 {"from","to"}；from 可带出口后缀 "nodeId.true"（FlowExecEdgeConverter :157-204）。
- inputs 值=字面量（string/int/double/bool/null）或引用 {"node":"id","port":"name"}；引用惰性求值+当次运行 memo，exec 路径节点每次执行刷新输出；数据边成环抛 `"数据入边存在环，节点被重复求值: {id}"`（FlowNodeRuntime.cs:67-68,:148-172）。
- 校验（FlowGraph.cs:58-76）：id 重复/空图/start>1/exec 引用不存在节点 → FlowParseException。起点：显式 start → 唯一无 exec 入边节点 → 全环图取第一个节点 → 否则抛错（FlowExecutor.cs:156-169）。

### 4.2 节点目录（GET /api/nodes 载荷，FlowNodeCatalog.cs:229-236）

`{"version":1,"nodes":[…],"slow":[…],"keys":[…],"ocrBackends":["none","tesseract","ppocr","maa"]}`。
node 项：{type,layer,summary,ports:[{name,kind,type,description}],params:[{name,type,description,default,options}]}（kind ∈ exec-in/exec-out/data-in/data-out；type ∈ exec/image/text/number/bool/any；null 字段照常输出）。slow 字段说明：everyFrames(int)/onChange(bool)/intervalMs(int)（:204-209）。keys=GamePadKey 枚举名去 None（A/B/X/Y/L/R/ZL/ZR/PLUS/MINUS/HOME/CAPTURE/TOP/DOWN/LEFT/RIGHT/LS/RS）。

13 个节点（layer：flow/sense/decision/actuation；actuation 禁试跑）：

| type | layer | params（缺省） | 语义要点 |
|---|---|---|---|
| start | flow | — | 入口 |
| end | flow | — | 正常结束（runtime 还接受未登记的 stop 别名，FlowNodeRuntime.cs:318） |
| wait | flow | ms=100 | clamp 1..60000，可被停止打断（runtime 缺参回落 0=不等待，:311） |
| capture.frame | sense | waitForNew=false,timeoutMs=2000 | 见 §2；outputs image(Base64 PNG),frameIndex |
| image.file | sense | path（相对按 appDir） | Cv2.ImRead → PNG；outputs image |
| ocr.text | sense | lang="eng",x/y/w/h=0（0=到边界） | inputs.image 必需；outputs text,conf(0-100)；ROI 入边优先于 params |
| compare | decision | op="=="（==,!=,>,<,>=,<=） | inputs a/b；数值优先否则字符串序；出口 true/false 无数据输出 |
| text.contains | decision | mode="contains"(contains/startsWith/endsWith/equals/regex),pattern="",ignoreCase=true | inputs text/pattern（入边优先）；regex 200ms 超时按未命中；outputs hit(1/0),text（目录未列 text 代码有，:432）；出口 true/false |
| state.step | decision | name="step",op="inc"(inc/set/reset),value=1,max=0 | 运行内计数器；value 入边优先；max>0 且 current>=max → done 否则 out；outputs value,name |
| vision.changed | sense | — | 与运行内上次指纹比较（image 入边优先否则整帧 Base64）；首次建基线=false；outputs changed(1/0)；出口 true/false；不要配 slow |
| script.run | actuation | script（内联优先） | file（相对 appDir 保留 lib/ 导入）；ECS 现编现跑（Interactive 档）；ARG=["flow",arg1,arg2,arg3]；PRINT 捕获 ≤500 行；outputs ok=1,logs("\n"连接)；能力借用语义 |
| pad.key | actuation | key="A",durationMs=100,times=1,intervalMs=100 | duration/interval clamp 1..10000；键名忽略大小写，↑↓←→ 归一 TOP/DOWN/LEFT/RIGHT |
| pad.sequence | actuation | seq（"A,100; ↓,200"） | 每步后固定 30ms 间隔；时长缺省 100 clamp 1..10000 |

### 4.3 执行语义（FlowExecutor.cs / FlowNodeRuntime.cs / FlowServiceState.cs）

- 看门狗：每步检查 steps>=min(maxSteps,100000硬上限) 与 elapsed>=timeoutSec → WatchdogTriggered，事件 watchdog maxSteps|timeout（FlowExecutor.cs:74,:88-99）。
- 停止：每运行独立 CTS；POST /api/flow/stop 协作取消；节点内 wait/按键循环/等帧均检查 token；取消 → status=stopped。
- 边选择：出口端口精确匹配优先，其次无标签边（FlowExecutor.cs:144-154）；无边可走 → Completed。
- 慢感知 slow：任一已配条件判"必须重算"就重算；全部判"可复用"且有缓存才复用；帧号不可知按必须重算（FlowNodeRuntime.cs:96-124）。指纹=image 入边值或整帧 Base64（:130-134）。复用事件 nodeReuse，records.reused 计数。
- 并发：多 runId 并行（各自 Task.Run）；设备连接/OCR 切换由 _gate 锁串行；非 mock 运行经 HostRunCoordinator 取控制器租约（FlowServiceState.cs:312-315）；OCR 后端活跃上下文非零时拒切（"busy"）。
- 能力装配：每次运行/试跑经 ScriptHostAssembler.Assemble 唯一装配点，OCR 借用（BorrowOcr=true,EnableOcr=false），按次释放租约（FlowServiceState.cs:265-287）。
- 状态查询：仅轮询 GET /api/flow/status，无推送。

## 5. 设备/手柄控制 HTTP 面

只有连接管理，没有直接按键/摇杆 HTTP 端点。按键/摇杆只能经：① 整图运行 pad.key/pad.sequence/script.run（POST /api/flow/run）；② GUI MCP press_button/set_stick（默认 fail-closed 过滤）。port:"mock"（忽略大小写）→ MockFlowPad 全 no-op 恒成功（FlowServiceState.cs:118-124,:514-527），connected 恒 true；mock 断开不误断宿主真实串口（:153-158）。真实串口失败文案见 §1#7；ports 来自 ECCore.GetDeviceNames()。

## 6. 文档滞后与代码内部差异（以代码为准）

1. docs/Flow.md:118,210 ocrBackends 只列 none/tesseract/ppocr；代码含 maa（FlowNodeCatalog.cs:216，需 modelDir 指向 OCR profile JSON）。
2. docs/Flow.md:211 video sources 只写 {index,name}；代码还返回 id/backend/temporary 与顶层 error（FlowServiceState.cs:70-72）。
3. runtime 接受 stop 节点类型（end 别名）但目录未登记（FlowNodeRuntime.cs:318）。
4. text.contains 实际还输出 text 端口，目录只列 hit（FlowNodeRuntime.cs:432 vs FlowNodeCatalog.cs:134）。
5. wait 目录缺省 100ms，runtime 缺参回落 0（不等待）——前端按目录填参才一致。
6. Flow.md 未写预览端点——与代码一致（确实不存在）；MCP get_frame 图片降级文本行为文档未强调。
7. flow_device_query/flow_control 的 JSON 输出用默认 JsonSerializer（PascalCase 如 Connected），与 HTTP 端点 camelCase 不一致（FlowServiceTools.cs:51-53,:240-241 vs FlowServiceHttp.cs:18-22）——Rust 对齐按各自原样。

## 7. 关键文件索引

- src/EasyCon.Core/Flow/FlowServiceHttp.cs（289行）：路由 :87-242，错误 :66-80，JSON 选项 :18-22
- src/EasyCon.Core/Flow/FlowServiceState.cs（528行）：VideoInfo :61，ConnectVideo :76，McuInfo :107，ConnectMcu :114，SetOcrBackend :170，OcrInfo :197，BuildRunContext :250，StartFlow :292，FlowStatus :340，RunNode :394，请求/结果 record :482-498
- src/EasyCon.Core/Flow/FlowNodeCatalog.cs（237行）：节点表 :61-201，Payload :229
- src/EasyCon.Core/Flow/FlowNodeRuntime.cs（589行）：slow :96-124，节点本体 :202-324，script.run :331-368，等帧 :484-504
- src/EasyCon.Core/Flow/FlowExecutor.cs（170行）：看门狗 :88-99，边选择 :144，起点 :156
- src/EasyCon.Core/Flow/FlowGraph.cs（187行）：格式/校验/边转换器
- src/EasyCon.Core/LLM/Agent/Mcp/McpServerHost.cs（271行）：导出过滤 :25，stdio :44，HTTP :56，无状态 POST :154-194，GET 405 :196，图片降级 :267-269
- src/EasyCon2.CLI/ServeCommand.cs（75行）：--port :15-19，装配 :31-32，退出 :61-73
- src/EasyCon2.CLI/Program.cs：--mcp 判定 :29，stdio 装配 :625-653，serve 注册 :622
- src/EasyCon2.Avalonia/App.axaml.cs：GUI Flow :239-292（EC_FLOW_PORT 19391），GUI MCP :294-322（EC_MCP_PORT 19390）
- src/EasyCon.Core/Maa/FrameHub.cs（272行）：新鲜度 :34-65，FrameHubCaptureSource :230-240
- src/EasyCon.Capture/CVCapture.cs:38-42（MJPG/30fps/1920×1080）、FrameNormalization.cs:8-53、FrameStore.cs、FrameProducer.cs、CaptureSourceCatalog.cs:29-63
- src/EasyCon.Core/Capabilities/ICaptureSource.cs（Base64 PNG 契约、负值哨兵、FrameIndex）

Rust 对齐 serve 最小面：14 个 /api/* 端点（§1）+ 轮询式 capture.frame 预览（§2）+ 图执行/看门狗/慢感知（§4）+ 设备连接管理（§5）；不需要 MCP（serve 本就没有），未来兼容 GUI /mcp 才参照 §3.2 无状态协议。