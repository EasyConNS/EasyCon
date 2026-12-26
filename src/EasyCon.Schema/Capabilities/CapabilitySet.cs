namespace EasyCon.Core.Capabilities;

/// <summary>
/// 宿主 = 能力实例集合；null = 不可用（对应脚本函数得到"不支持"语义）。
/// 宿主通过 ScriptHostAssembler 装配运行能力。
/// 能力模型纯属 PC 装配层：VM 核（EcxInterpreter / ecs_host / ecs_vm.c）不感知本类型。
/// </summary>
public sealed class CapabilitySet
{
    internal CapabilitySet() { }

    /// <summary>L1 键鼠摇杆（WAIT/KEY/KEYST/STICK/STICKC/AMIIBO）。</summary>
    public IPadInput? Input { get; internal init; }

    /// <summary>PRINT/ALERT。</summary>
    public IConsoleIo? Console { get; internal init; }

    /// <summary>ARG/APP。</summary>
    public IHostEnvironment? Environment { get; internal init; }

    /// <summary>文件族（FOpen/FRead/FWrite/...）。</summary>
    public IFileSystem? Files { get; internal init; }

    /// <summary>截屏帧（FRAME）。</summary>
    public ICaptureSource? Capture { get; internal init; }

    /// <summary>图像处理/标签匹配（IMG/ROI）。</summary>
    public IVisionService? Vision { get; internal init; }

    /// <summary>OCR（后端可换）。</summary>
    public IOcrService? Ocr { get; internal init; }

    /// <summary>ONNX 通用推理（P5）。</summary>
    public IInference? Inference { get; internal init; }

    /// <summary>Per-run game-audio matching; absence is an error, never a negative detection.</summary>
    public IAudioService? Audio { get; internal init; }
}