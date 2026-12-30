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
| [Maa.md](Maa.md) | Maa 架构：组合根、模块独立性、输入/采集/运行协调、标签转换、识别、OCR 试点、CLI 命令 |
| [ServerArchitecture.md](ServerArchitecture.md) | 前台 UI + 后台 server 架构：进程边界、HTTP/SSE/WS/MJPEG 协议、脚本运行模型 |
| [OwnerLeaseArchitecture.md](OwnerLeaseArchitecture.md) | 多前端 GUI owner 临时租约契约：双因子鉴权、按 owner 设备分片、pad WS 命令帧、远端音频识别与流通道 |
| [Pipeline.md](Pipeline.md) | 源码 → EcxImage 统一编译链路、链接期行为、单一事实源落点表 |
| [ModuleImportRules.md](ModuleImportRules.md) | 模块导入规则 R1–R5/R7、自动边收敛、编译序与常见误区 |
| [ModuleSystem.md](ModuleSystem.md) | 接口式独立编译、Merkle 缓存键、接口完备性清单、缓存 GC |
| [Flow.md](Flow.md) | 节点编排（`*.flow.json`）：图格式、节点目录与语义、执行模型（看门狗/计时/停止/慢感知）、HTTP + MCP 接口、Python 画布（`frontend/`）、已知挂账 |

## ⚙️ 虚拟机与字节码（改 VM/格式/双端前必读）

| 文档 | 内容 |
|---|---|
| [VMNext.md](VMNext.md) | ✅ 现状规格：VMN1 8B 容器、RV32I+M + PAD/SYS 指令域、寄存器/栈 ABI、投影门禁与独立 CVM；.NET 与 Rust 两侧编译器库均输出 VMN1 |

## 📐 设计思路与方案

| 文档 | 状态 | 内容 |
|---|---|---|
| [Cleanroom.md](Cleanroom.md) | 📋 重建规格 | 功能、模块架构与 Cleanroom 重建规格（含源码证据索引） |
| [QQ_BOT_SETUP.md](QQ_BOT_SETUP.md) | ✅ 现状 | QQ 机器人推送配置与内置教程说明 |
| [NextGenBytecode.md](NextGenBytecode.md) | 🗄️ 历史存档 | ECL2 精简格式与 C99 lean VM 的原设计记录；ECL2 现仅留作对比测试 |
| [NextGenIR.md](NextGenIR.md) | 🗄️ 历史存档 | 独立 Rust 工作区的编排 IR v0.1 设计规范 |
| [NextGenPrimitivesStatus.md](NextGenPrimitivesStatus.md) | 🗄️ 历史存档 | 2026-10-24 对照编排 IR 的 Rust 原语完成度核对 |

## 📎 其他

- `架构图drawio.drawio` — 分层架构图源文件

## 阅读路径

- **写脚本**：GETTING_STARTED → Script → Functions
- **改编译器/VM**：Pipeline → ModuleSystem → VMNext（`test/EasyCon.Tests/Bytecode/` 与 `nextgen/ecs-run/tests/`）
- **改宿主/UI**：Framework → `AGENTS.md` 分层规则
- **改 Maa/识别**：Maa → Functions（标签/OCR 函数）
- **做编排/画布**：Flow（＋ `frontend/README.md`；改节点必须同时改 `FlowNodeCatalog` 与 `FlowNodeRuntime`）

## 维护规则

- 每份文档头部标**状态**（现状 / 已实施·含实施记录 / 方案·未实施）；改代码同步改文档。
- 格式/指令/契约改动遵循 [VMNext.md](VMNext.md) 规格；ABI/语义以 `test/EasyCon.Tests/Bytecode/` 与 `nextgen/ecs-run/tests/` 的测试期望为准。
- 历史文档不保留在 docs/（v1 设计、旧格式规格、已并入的调研均在 git 历史）。
