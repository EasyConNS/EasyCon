#nullable enable

using EasyCon.Core.Capabilities;

namespace EasyCon.Python;

/// <summary>将宿主装配好的 <see cref="CapabilitySet"/> 映射为 Python 端口字典（null 端口保持不可用）。</summary>
public static class PythonPorts
{
    public static Dictionary<string, object?> FromCapabilitySet(CapabilitySet capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["pad"] = capabilities.Input,
            ["capture"] = capabilities.Capture,
            ["vision"] = capabilities.Vision,
            ["ocr"] = capabilities.Ocr,
            ["inference"] = capabilities.Inference,
            ["audio"] = capabilities.Audio,
            ["console"] = capabilities.Console,
        };
    }
}