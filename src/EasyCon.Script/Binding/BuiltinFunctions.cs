using EasyCon.Script.Bytecode;
using EasyCon.Script.Runtime;
using EasyCon.Script.Symbols;

namespace EasyCon.Script.Binding;

public static class BuiltinFunctions
{
    // --- 保留内置（注册 callable + root scope）---

    public static readonly FunctionSymbol Wait = new("WAIT", [new("duration", ScriptType.Int, hasDefault: true, defaultValue: 50)], ScriptType.Void);
    public static readonly FunctionSymbol Print = new("PRINT", [new("message", ScriptType.String, hasDefault: true, defaultValue: "")], ScriptType.Void);
    public static readonly FunctionSymbol Alert = new("ALERT", [new("message", ScriptType.String)], ScriptType.Void);
    public static readonly FunctionSymbol Rand = new("RAND", [new("max", ScriptType.Int, hasDefault: true, defaultValue: 100)], ScriptType.Int);
    public static readonly FunctionSymbol Time = new("TIME", [], ScriptType.Int);
    public static readonly FunctionSymbol Amiibo = new("AMIIBO", [new("index", ScriptType.Int)], ScriptType.Void);
    public static readonly FunctionSymbol Beep = new("BEEP", [new("freq", ScriptType.Int), new("duration", ScriptType.Int)], ScriptType.Void);
    public static readonly FunctionSymbol Reboot = new("REBOOT", [], ScriptType.Void);
    public static readonly FunctionSymbol Env = new("ENV", [new("name", ScriptType.String)], ScriptType.String);
    // --- 实用工具（std 实现，热路径打洞加速：std 定 API/语义，宿主只做加速器） ---
    public static readonly FunctionSymbol StrEncode = new("ENCODE",
        [new("array", ScriptType.ArrayOf(ScriptType.Byte)), new("type", ScriptType.String, hasDefault: true, defaultValue: "utf8")],
        ScriptType.String);
    public static readonly FunctionSymbol Jq = new("JQ",
        [new("json", ScriptType.String), new("query", ScriptType.String)],
        ScriptType.String);
    /// <summary>ENCODE 打洞：UTF-8/UTF-16 多字节解码语义与性能由宿主保证（std 无 CHR 原语不可自实现）。</summary>
    public static readonly FunctionSymbol EncodeHole = new("__ENCODE__",
        [new("array", ScriptType.ArrayOf(ScriptType.Byte)), new("type", ScriptType.String)],
        ScriptType.String);
    /// <summary>JQ 打洞：JSON 解析加速核；查询语法演化走 std JQ 层。</summary>
    public static readonly FunctionSymbol JqHole = new("__JQ__",
        [new("json", ScriptType.String), new("query", ScriptType.String)],
        ScriptType.String);

    // --- 文件 IO（低级句柄） ---
    public static readonly FunctionSymbol FOpen = new("FOPEN", [new("path", ScriptType.String), new("mode", ScriptType.String)], ScriptType.Ptr);
    public static readonly FunctionSymbol FRead = new("FREAD", [new("handle", ScriptType.Ptr), new("count", ScriptType.Int)], ScriptType.String);
    public static readonly FunctionSymbol FWrite = new("FWRITE", [new("handle", ScriptType.Ptr), new("data", ScriptType.String)], ScriptType.Int);
    public static readonly FunctionSymbol FClose = new("FCLOSE", [new("handle", ScriptType.Ptr)], ScriptType.Void);
    public static readonly FunctionSymbol FEof = new("FEOF", [new("handle", ScriptType.Ptr)], ScriptType.Bool);

    // --- 文件 IO（高级便捷：std 组合实现 READFILE/WRITEFILE/APPENDFILE，见 lib/std.ecs） ---
    public static readonly FunctionSymbol ReadFile = new("READFILE", [new("path", ScriptType.String)], ScriptType.String);
    public static readonly FunctionSymbol WriteFile = new("WRITEFILE", [new("path", ScriptType.String), new("data", ScriptType.String)], ScriptType.Void);
    public static readonly FunctionSymbol AppendFile = new("APPENDFILE", [new("path", ScriptType.String), new("data", ScriptType.String)], ScriptType.Void);
    public static readonly FunctionSymbol FileExists = new("FILE_EXISTS", [new("path", ScriptType.String)], ScriptType.Bool);

    // --- 编译器内联伪函数（保留符号供 binder，不注册 callable）---

    public static readonly FunctionSymbol Append = new("APPEND",
        [new("array", ScriptType.Any), new("value", ScriptType.Any)],
        ScriptType.Any);
    public static readonly FunctionSymbol Length = new("LEN",
        [new("var", ScriptType.Any)],
        ScriptType.Int);
    public static readonly FunctionSymbol StrConvert = new("STRING",
        [new("var", ScriptType.Any)],
        ScriptType.String);
    public static readonly FunctionSymbol IntConvert = new("INT",
        [new("var", ScriptType.Any)],
        ScriptType.Int);

    // --- 脚本参数 ---
    public static readonly FunctionSymbol Arg = new("ARG", [new("index", ScriptType.Int)], ScriptType.String);

    // --- OCR 置信度查询（普通 callable，注册到 root scope）---
    public static readonly FunctionSymbol OcrConf = new("OCR_CONF", [], ScriptType.Int);

    public static readonly FunctionSymbol AudioLoad = new("AUDIO_LOAD", [new("labelName", ScriptType.String)], ScriptType.Void);
    public static readonly FunctionSymbol AudioScore = new("AUDIO_SCORE", [new("labelName", ScriptType.String)], ScriptType.Int);
    public static readonly FunctionSymbol AudioUnload = new("AUDIO_UNLOAD", [new("labelName", ScriptType.String)], ScriptType.Void);

    // --- ONNX 推理函数（L3 名表，宿主能力 IInference；Vision 特征位）。
    //     纯标量协议：原生边界（EcxNativeContext）不携带数组，大数组驻留宿主，输出经 NET_OUT 逐元素读取。
    public static readonly FunctionSymbol NetLoad = new("NET_LOAD", [new("path", ScriptType.String)], ScriptType.Ptr);
    public static readonly FunctionSymbol NetOut = new("NET_OUT", [new("index", ScriptType.Int)], ScriptType.Double);

    // --- NET 句柄族：大数组驻留宿主侧，脚本只见句柄（原生边界纯标量协议不变）。
    //     __NET_IMAGE__ 为洞（入参 base64 图像，由标准库包装出采集/显式两种形态）；
    //     __NET_IMAGE_FILE__ 为洞（入参本地文件路径，由标准库包装 NET_IMAGE_FILE）。
    public static readonly FunctionSymbol NetImageHole = new("__NET_IMAGE__",
        [new("image", ScriptType.String), new("width", ScriptType.Int), new("height", ScriptType.Int), new("mode", ScriptType.String)],
        ScriptType.Ptr);
    public static readonly FunctionSymbol NetImageFileHole = new("__NET_IMAGE_FILE__",
        [new("path", ScriptType.String), new("width", ScriptType.Int), new("height", ScriptType.Int), new("mode", ScriptType.String)],
        ScriptType.Ptr);
    public static readonly FunctionSymbol NetRunH = new("NET_RUNH",
        [new("net", ScriptType.Ptr), new("tensor", ScriptType.Ptr)], ScriptType.Int);
    public static readonly FunctionSymbol NetScale = new("NET_SCALE",
        [new("tensor", ScriptType.Ptr), new("scale", ScriptType.Double), new("offset", ScriptType.Double)], ScriptType.Ptr);
    public static readonly FunctionSymbol NetFree = new("NET_FREE", [new("handle", ScriptType.Ptr)], ScriptType.Int);
    public static readonly FunctionSymbol NetUnload = new("NET_UNLOAD", [new("net", ScriptType.Ptr)], ScriptType.Int);
    public static readonly FunctionSymbol NetArgMax = new("NET_ARGMAX", [new("row", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol NetRows = new("NET_ROWS", [], ScriptType.Int);
    /// <summary>逐通道归一化：(x - mean[c]) / std[c]，通道号由宿主按张量形状推断。
    /// /255 量程折叠留给 NET_SCALE 链式组合——每步都是通用原语，预处理策略留在脚本层。</summary>
    public static readonly FunctionSymbol NetNorm = new("NET_NORM",
        [new("tensor", ScriptType.Ptr), new("mean", ScriptType.ArrayOf(ScriptType.Double)), new("std", ScriptType.ArrayOf(ScriptType.Double))],
        ScriptType.Ptr);
    /// <summary>标签表：分类结果下标 → 类别名（纯字符串处理，不挂 Vision 特征位）。</summary>
    public static readonly FunctionSymbol NetLabels = new("NET_LABELS", [new("path", ScriptType.String)], ScriptType.Int);
    public static readonly FunctionSymbol NetLabel = new("NET_LABEL", [new("index", ScriptType.Int)], ScriptType.String);

    // --- YOLO26 端到端检测（输出协议 [1,300,6] = x1,y1,x2,y2,conf,cls，letterbox 空间；
    //     argmax 已由模型内部完成）。配方在 std YOLO_DETECT；访问器读最近解码缓存。
    /// <summary>YOLO 解码洞：按置信度过滤 + letterbox→屏幕逆映射 + 内容区裁剪
    /// （Ultralytics predict 同约定；几何参数由 std 配方传入，内容区尺寸取自最近
    /// "letter" 模式 __NET_IMAGE__ 线程槽），缓存命中列表。输出缺失或形状非 [·,·,6] 返回 -1。</summary>
    public static readonly FunctionSymbol YoloDecodeHole = new("__YOLO_DECODE__",
        [new("thresh", ScriptType.Double), new("scale", ScriptType.Double), new("padX", ScriptType.Double),
         new("padY", ScriptType.Double), new("roiX", ScriptType.Int), new("roiY", ScriptType.Int)],
        ScriptType.Int);
    public static readonly FunctionSymbol YoloCount = new("YOLO_COUNT", [], ScriptType.Int);
    public static readonly FunctionSymbol YoloCls = new("YOLO_CLS", [new("index", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol YoloScore = new("YOLO_SCORE", [new("index", ScriptType.Int)], ScriptType.Double);
    public static readonly FunctionSymbol YoloX1 = new("YOLO_X1", [new("index", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol YoloY1 = new("YOLO_Y1", [new("index", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol YoloX2 = new("YOLO_X2", [new("index", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol YoloY2 = new("YOLO_Y2", [new("index", ScriptType.Int)], ScriptType.Int);

    // --- PP-OCR det 文本找框（det 全图一次 → 概率图 → 连通域 → 框；配方 std PP_DET_FIND）。
    /// <summary>det 找框洞：阈值二值化 + 连通域外轮廓，逆映射 screen = det/scale + roi 后
    /// ±2px unclip，阅读序（y 优先 x）缓存。宿主不做形状假设——概率图几何 (mapW×mapH)
    /// 由 std 配方传入；数据不足（输出与几何不符）返回 -1。</summary>
    public static readonly FunctionSymbol DetBoxesHole = new("__DET_BOXES__",
        [new("thresh", ScriptType.Double), new("scale", ScriptType.Double),
         new("roiX", ScriptType.Int), new("roiY", ScriptType.Int),
         new("mapW", ScriptType.Int), new("mapH", ScriptType.Int)],
        ScriptType.Int);
    public static readonly FunctionSymbol DetCount = new("DET_COUNT", [], ScriptType.Int);
    public static readonly FunctionSymbol DetX = new("DET_X", [new("index", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol DetY = new("DET_Y", [new("index", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol DetW = new("DET_W", [new("index", ScriptType.Int)], ScriptType.Int);
    public static readonly FunctionSymbol DetH = new("DET_H", [new("index", ScriptType.Int)], ScriptType.Int);


    // --- 采集卡打洞函数（lib-only scope 可见，不放入 root scope）---

    public static readonly FunctionSymbol CaptureHole = new("__CAPTURE__",
        [new("x", ScriptType.Int), new("y", ScriptType.Int), new("width", ScriptType.Int), new("height", ScriptType.Int)],
        ScriptType.String);
    /// <summary>Tesseract OCR 洞（脚本 OCR 能力面对接的唯一引擎；ppocr 走 NET 族 + std 配方）。</summary>
    public static readonly FunctionSymbol TesseractHole = new("__TESSERACT__",
        [new("x", ScriptType.Int), new("y", ScriptType.Int), new("width", ScriptType.Int), new("height", ScriptType.Int), new("lang", ScriptType.String)],
        ScriptType.String);
    public static readonly FunctionSymbol RoiHole = new("__ROI__",
        [new("image", ScriptType.String), new("x", ScriptType.Int), new("y", ScriptType.Int), new("width", ScriptType.Int), new("height", ScriptType.Int)],
        ScriptType.String);
    /// <summary>Tesseract 初始化洞（tessdata 目录语义随签名，Tesseract 专属）。</summary>
    public static readonly FunctionSymbol TesseractInitHole = new("__TESSERACT_INIT__",
        [new("lang", ScriptType.String), new("dataPath", ScriptType.String), new("engineMode", ScriptType.String), new("psmode", ScriptType.String)],
        ScriptType.Bool);
    /// <summary>CTC 贪心折叠洞：读最近一次 NET_RUNH 输出 [1,T,C]，逐帧 argmax 后按
    /// blank 重置 + 连续去重 + charset 窗口过滤折叠为字符串。通用原语（不感知 ppocr），
    /// 配方语义（ppocr 字典下标/数字子集）由 std CTC_FOLD 传入。</summary>
    public static readonly FunctionSymbol CtcFoldHole = new("__CTC_FOLD__",
        [new("blank", ScriptType.Int), new("charset", ScriptType.String), new("base", ScriptType.Int)],
        ScriptType.String);

    // --- 路由分类（内置函数实现的单一事实源，docs/VM2.md §7） ---

    /// <summary>内置函数的实现路由。</summary>
    public enum BuiltinRoute
    {
        /// <summary>SSA 内联：编译为域指令/纯指令，无宿主调用（WAIT/LEN/APPEND/STRING/INT/@采集洞）。</summary>
        Intrinsic,
        /// <summary>L2 平台 syscall：CallN 编号直传（EcsSyscall），语义在宿主参考实现
        /// （C# EcxHost.ReferenceSyscall / C ecs_main 桩）。</summary>
        Syscall,
        /// <summary>L3 名表原生：CallN 按名分发，语义在宿主 Native（BuiltinMap：ENCODE/JQ）。</summary>
        NativeName,
        /// <summary>stdlib ECS 源码函数：符号仅供 binder，实现在 lib/std.ecs。</summary>
        StdlibSource,
    }

    /// <summary>
    /// 内置函数能力清单条目（VM2.md §7 路由总表 + §9.1 特征位 + MCU 可用性的单一事实源）。
    /// binder/encoder 消费 <see cref="Routes"/>，链接器特征扫描消费 <see cref="FeatureBit"/>，
    /// 离线导出消费 <see cref="McuAvailable"/>。
    /// </summary>
    /// <param name="FeatureBit">镜像特征位需求（EcsImageFeatures；0 = 无）。
    /// CAPTURE/IL 为结构位（链接器按入口可达性/NeedIL 计算），不经本清单。</param>
    /// <param name="McuAvailable">C 参考桩（ecs_main.c h_syscall / native=NULL）能否执行该函数；
    /// 该标志用于离线导出校验。</param>
    /// <param name="IsRuntimeValue">用于运行时值的 ABI 条目，不属于脚本可调用的函数。</param>
    public sealed record BuiltinDescriptor(
        FunctionSymbol Symbol,
        BuiltinRoute Route,
        uint FeatureBit = 0,
        bool McuAvailable = false,
        bool IsRuntimeValue = false,
        int SyscallId = 0,
        bool RequiresCapture = false,
        string Description = "内建函数",
        bool AcceptsBareText = false)
    {
        public bool LibraryOnly => Symbol.Name.StartsWith("__", StringComparison.Ordinal);
        public bool InRootScope => !IsRuntimeValue && !LibraryOnly && Route != BuiltinRoute.StdlibSource;
    }

    /// <summary>
    /// 能力清单。新增内置函数在此登记一行（路由 + 特征位 + MCU 标记）。
    /// </summary>
    public static readonly IReadOnlyList<BuiltinDescriptor> Manifest =
    [
        // L1 内联（单片机域指令直出）
        new(Wait, BuiltinRoute.Intrinsic, McuAvailable: true, Description: "等待指定毫秒数（默认50ms）"),
        new(Append, BuiltinRoute.Intrinsic, McuAvailable: true, Description: "向数组末尾添加元素"),
        new(Length, BuiltinRoute.Intrinsic, McuAvailable: true, Description: "获取数组长度"),
        new(StrConvert, BuiltinRoute.Intrinsic, McuAvailable: true, Description: "将变量转换为字符串类型"),
        new(IntConvert, BuiltinRoute.Intrinsic, McuAvailable: true, Description: "将变量转换为数字类型"),
        new(CaptureHole, BuiltinRoute.NativeName, RequiresCapture: true),
        new(TesseractHole, BuiltinRoute.NativeName, RequiresCapture: true),
        new(RoiHole, BuiltinRoute.NativeName, RequiresCapture: true),
        new(TesseractInitHole, BuiltinRoute.NativeName, RequiresCapture: true),
        new(CtcFoldHole, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        // L2 平台 syscall（McuAvailable = ecs_main.c h_syscall 实测语义：
        // FWRITE 行断协议 / FREAD 空串 / ALERT-BEEP-AMIIBO-REBOOT no-op / ARG-ENV 可用 / APP-TIME 恒默认；
        // 未实现的 OCR_CONF/文件族其余 → S-21 缺省值表降级，strict_caps 恢复 ERR）
        new(Print, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Print, Description: "按 & 拼接文本、变量和常量并输出；函数调用按原文显示", AcceptsBareText: true),
        new(Alert, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Alert, Description: "按 & 拼接文本、变量和常量并发送提醒；函数调用按原文显示", AcceptsBareText: true),
        new(Rand, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Rand, Description: "生成随机整数（0 ≤ 结果 < max，默认上限 100）"),
        new(Time, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Time, Description: "返回脚本运行时间（毫秒）"),
        new(Beep, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Beep, Description: "发出蜂鸣声"),
        new(Amiibo, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Amiibo, Description: "模拟Amiibo扫描"),
        new(Arg, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Arg, Description: "读取脚本启动参数"),
        new(Env, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Env, Description: "读取环境变量"),
        new(Reboot, BuiltinRoute.Syscall, McuAvailable: true, SyscallId: EcsSyscall.Reboot, Description: "重启设备（当前不实现，静默跳过）"),
        // APP 由运行时值 __APP__ 发射；没有对应的根作用域函数。
        new(new FunctionSymbol("APP", [], ScriptType.String), BuiltinRoute.Syscall, McuAvailable: true, IsRuntimeValue: true, SyscallId: EcsSyscall.App),
        new(OcrConf, BuiltinRoute.Syscall, SyscallId: EcsSyscall.OcrConf, Description: "读取 OCR 置信度"),
        new(FOpen, BuiltinRoute.Syscall, EcsImageFeatures.File, SyscallId: EcsSyscall.FOpen, Description: "打开文件，返回句柄"),
        new(FRead, BuiltinRoute.Syscall, EcsImageFeatures.File, McuAvailable: true, SyscallId: EcsSyscall.FRead, Description: "从文件句柄读取内容"),
        new(FWrite, BuiltinRoute.Syscall, EcsImageFeatures.File, McuAvailable: true, SyscallId: EcsSyscall.FWrite, Description: "向文件句柄写入，返回写入长度"),
        new(FClose, BuiltinRoute.Syscall, EcsImageFeatures.File, SyscallId: EcsSyscall.FClose, Description: "关闭文件句柄"),
        new(FEof, BuiltinRoute.Syscall, EcsImageFeatures.File, SyscallId: EcsSyscall.FEof, Description: "文件是否已读到末尾"),
        new(FileExists, BuiltinRoute.Syscall, EcsImageFeatures.File, SyscallId: EcsSyscall.FileExists, Description: "文件是否存在"),
        // L3 名表原生（准入：能力洞 + std 加速洞；MCU native=NULL → 不可用）
        new(EncodeHole, BuiltinRoute.NativeName),
        new(JqHole, BuiltinRoute.NativeName),
        new(AudioLoad, BuiltinRoute.NativeName, EcsImageFeatures.Audio, Description: "从入口脚本旁 audiolabel 加载标签并开始后台识别；按键和 WAIT 期间持续运行；同名重复加载需先 AUDIO_UNLOAD"),
        new(AudioScore, BuiltinRoute.NativeName, EcsImageFeatures.Audio, Description: "非阻塞读取本次加载以来的累计最高相似度 0～100（INT，百分制向下取整）；首个完整结果前为 0，读取不清零；未加载、断线或后台异常时报错"),
        new(AudioUnload, BuiltinRoute.NativeName, EcsImageFeatures.Audio, Description: "停止指定标签的后台识别并释放本轮分数；重新 AUDIO_LOAD 开始新一轮；脚本结束、出错或停止也会自动清理"),
        new(NetLoad, BuiltinRoute.NativeName, EcsImageFeatures.Vision, Description: "加载 ONNX 模型，返回网络句柄"),
        new(NetOut, BuiltinRoute.NativeName, EcsImageFeatures.Vision, Description: "读取输出张量元素"),
        new(NetImageHole, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetRunH, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetScale, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetFree, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetUnload, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetArgMax, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetRows, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetNorm, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetImageFileHole, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(NetLabels, BuiltinRoute.NativeName),
        new(NetLabel, BuiltinRoute.NativeName),
        new(YoloDecodeHole, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(YoloCount, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(YoloCls, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(YoloScore, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(YoloX1, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(YoloY1, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(YoloX2, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(YoloY2, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(DetBoxesHole, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(DetCount, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(DetX, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(DetY, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(DetW, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        new(DetH, BuiltinRoute.NativeName, EcsImageFeatures.Vision),
        // stdlib 源码（实用工具 std 实现——JQ/ENCODE 打洞、文件便捷件组合）
        new(StrEncode, BuiltinRoute.StdlibSource, Description: "将byte数组转换为字符串(可选type: unicode, utf8)"),
        new(Jq, BuiltinRoute.StdlibSource, Description: "使用JQ查询语法解析JSON字符串并返回结果"),
        new(ReadFile, BuiltinRoute.StdlibSource, EcsImageFeatures.File, Description: "读取整个文本文件"),
        new(WriteFile, BuiltinRoute.StdlibSource, EcsImageFeatures.File, Description: "覆盖写入文本文件"),
        new(AppendFile, BuiltinRoute.StdlibSource, EcsImageFeatures.File, Description: "追加写入文本文件"),
    ];

    /// <summary>符号 → 路由（由清单派生，binder/encoder 消费）。</summary>
    public static readonly IReadOnlyDictionary<FunctionSymbol, BuiltinRoute> Routes =
        Manifest.Where(d => !d.IsRuntimeValue).ToDictionary(d => d.Symbol, d => d.Route);

    public static BuiltinRoute RouteOf(FunctionSymbol fn) =>
        Routes.TryGetValue(fn, out var route) ? route : BuiltinRoute.NativeName;

    private static readonly HashSet<string> McuSyscalls = Manifest
        .Where(d => d.Route == BuiltinRoute.Syscall && d.McuAvailable)
        .Select(d => d.Symbol.Name).ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> McuNatives = Manifest
        .Where(d => d.Route == BuiltinRoute.NativeName && d.McuAvailable)
        .Select(d => d.Symbol.Name).ToHashSet(StringComparer.Ordinal);

    public static bool IsMcuSyscallAvailable(string name) => McuSyscalls.Contains(name);

    public static bool IsMcuNativeAvailable(string name) => McuNatives.Contains(name);

    // --- 内联伪函数判断（由路由表派生） ---

    public static bool IsIntrinsic(FunctionSymbol fn) => RouteOf(fn) == BuiltinRoute.Intrinsic;

    // --- 采集卡能力追踪 ---

    private static readonly HashSet<FunctionSymbol> CaptureRequiringFunctions = Manifest
        .Where(d => d.RequiresCapture).Select(d => d.Symbol).ToHashSet();
    public const string CapturePlaceholder = "__capture__";
    public static bool RequiresCapture(FunctionSymbol fn) => CaptureRequiringFunctions.Contains(fn);

    private static readonly FunctionSymbol[] All = Manifest.Where(d => d.InRootScope).Select(d => d.Symbol).ToArray();
    private static readonly FunctionSymbol[] LibOnlyHoles = Manifest.Where(d => d.LibraryOnly).Select(d => d.Symbol).ToArray();
    private static readonly Dictionary<string, BuiltinDescriptor> ByName = Manifest.Where(d => d.InRootScope)
        .ToDictionary(d => d.Symbol.Name, StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<FunctionSymbol> GetAll() => All;
    internal static IReadOnlyList<FunctionSymbol> GetLibOnlyHoles() => LibOnlyHoles;
    internal static string CanonicalName(string name) => ByName.TryGetValue(name, out var item) ? item.Symbol.Name : name;
    internal static bool IsReserved(string name) => ByName.ContainsKey(name);
    internal static bool AcceptsBareText(string name) => ByName.TryGetValue(name, out var item) && item.AcceptsBareText;
    internal static bool CanOmitArguments(string name) => ByName.TryGetValue(name, out var item) && item.Symbol.Parameters.All(p => p.HasDefaultValue);
    public static bool IsBuiltin(FunctionSymbol fn) => ByName.TryGetValue(fn.Name, out var item) && item.Symbol.Equals(fn);
}