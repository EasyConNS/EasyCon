# 伊机控 EasyCon 文档中心

文档分四类。改代码前先读对应类；所有文档以**现状**为准——描述与代码冲突时，改文档或改代码，
不留"两说"。

## 📖 使用（面向脚本作者/用户）

| 文档 | 内容 |
|---|---|
| [GETTING_STARTED.md](GETTING_STARTED.md) | 安装、`ezcon init` / `ezcon initpy` 项目初始化、GUI/CLI 运行脚本、采集画面来源（含 OBS 虚拟摄像头） |
| [DeviceConnections.md](DeviceConnections.md) | 通用串口协议注册、TCP / 蓝牙桥接配置、协议扩展与端点占用规则 |
| [Pokeldn.md](Pokeldn.md) | pokeldn-pad 固件分析、ESP32 串口 / ESP32-S3 BLE 服务连接、能力范围与验证 |
| [Script.md](Script.md) | ECS 脚本语言完整语法：变量/常量/类型/流程控制/函数/结构体/数组/按键语句/识图标签/IMPORT |
| [Functions.md](Functions.md) | 内置函数手册（按功能域；速查表含桌面/单片机可用性） |
| [Python.md](Python.md) | Python 脚本与插件（Python.NET 嵌入式 CPython）：`ezcon py`/`pyi`/`initpy`、`easycon` 能力端口、定时器、插件生命周期与安全边界 |
| [AudioSource.md](AudioSource.md) | 连接 Windows 游戏音频输入、查看电平及连接排查 |
| [AudioLabels.md](AudioLabels.md) | 声音标签制作、ECS 目录、LOAD/SCORE/UNLOAD 后台识别示例、0～100 整数分数校准与排错 |
| [DrawingBoard.md](DrawingBoard.md) | 喷射战士画板：图片处理（适配/明暗/抖动/去杂点/轮廓）、绘制设置、橡皮擦模式、框选区域、耗时估算与常见问题 |

## 🏗️ 架构与编译管线（改编译器/宿主前必读）

| 文档 | 内容 |
|---|---|
| [Framework.md](Framework.md) | 工程依赖图、宿主能力装配与资源所有权、统一编译、桌面执行和单片机导出 |
| [ServerArchitecture.md](ServerArchitecture.md) | 前台 UI + 后台 server 架构：进程边界、HTTP/SSE/WS/MJPEG 协议、脚本运行模型、实施与验收 |
| [Pipeline.md](Pipeline.md) | 源码 → EcxImage 统一编译链路、链接期行为、单一事实源落点表 |
| [ModuleImportRules.md](ModuleImportRules.md) | 模块导入规则 R1–R5/R7、自动边收敛、编译序与常见误区 |
| [ModuleSystem.md](ModuleSystem.md) | 接口式独立编译、Merkle 缓存键、接口完备性清单、缓存 GC |
| [Flow.md](Flow.md) | 节点编排（`*.flow.json`）：图格式、节点目录与语义、执行模型（看门狗/计时/停止/慢感知）、HTTP + MCP 接口、Python 画布（`frontend/`）、已知挂账 |

## ⚙️ 虚拟机与字节码（改 VM/格式/双端前必读）

| 文档 | 内容 |
|---|---|
| [VM2.md](VM2.md) | 现役 VM 规格：L0-L3 分层、值模型、指令表、宿主 ABI、调用约定、能力降级（§6.3）。双端语义一致性由 corpus/FullChain/ABI 对拍测试锁定（`test/EasyCon.Tests/Bytecode/`），产物容器位级规格见 `EcsContainer`/链接器测试 |
| [VMNext.md](VMNext.md) | 🗄️ 架构存档：VMN1（32 位寄存器式 MCU ISA）设计与回退经验存档；现行 MCU 烧录导出为 10 字节大端定长 ECX 指令流（`EcxBytecodeExportService`） |

## 📐 设计思路与方案

| 文档 | 状态 | 内容 |
|---|---|---|
| [McuBytecodeDelivery.md](McuBytecodeDelivery.md) | 📋 方案（未实施） | MCU 下发链路：McuImageBuilder/预检/能力查询 0x8A/四条件判定/标签不脱机硬门 |
| [Maa-EasyCon-dev维护与v2设计大纲-20261020.md](Maa-EasyCon-dev维护与v2设计大纲-20261020.md) | ✅ 部分实施·含实施记录 | dev 维护边界、已落地的编译错误闸门/GUI ECX 导出，以及尚未实施的 Maa v2 信息/决策/执行工作流大纲 |
| [QQ_BOT_SETUP.md](QQ_BOT_SETUP.md) | ✅ 现状 | QQ 机器人推送配置与内置教程说明 |

## 📎 其他

- `架构图drawio.drawio` — 分层架构图源文件

## 阅读路径

- **写脚本**：GETTING_STARTED → Script → Functions
- **改编译器/VM**：Pipeline → ModuleSystem → VM2（双端语义以对拍测试为准绳，见 `test/EasyCon.Tests/Bytecode/`）
- **改宿主/UI**：Framework → `AGENTS.md` 分层规则
- **做编排/画布**：Flow（＋ `frontend/README.md`；改节点必须同时改 `FlowNodeCatalog` 与 `FlowNodeRuntime`）

## 维护规则

- 每份文档头部标**状态**（现状 / 已实施·含实施记录 / 方案·未实施）；改代码同步改文档。
- 格式/指令/契约改动遵循各文档内的 checklist（VM2 新增指令流程；ABI/语义以对拍测试期望为准）。
- 历史文档不保留在 docs/（v1 设计、旧格式规格、已并入的调研均在 git 历史）。
