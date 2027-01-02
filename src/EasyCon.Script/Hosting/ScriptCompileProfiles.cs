#nullable enable
using EasyCon.Script;
using System.Collections.Immutable;

namespace EasyCon.Core.Hosting;

/// <summary>
/// GUI 和 CLI 共用的编译选项。执行与离线导出消费同一份完整操作数指令计划。
/// </summary>
public static class ScriptCompileProfiles
{
    /// <summary>GUI 和 CLI 共用的编译选项（编译恒现编，无缓存）。</summary>
    /// <param name="extVars">外部变量名集合（识图标签名等），null = 无。</param>
    /// <param name="optimize">false 时跳过 SSA 优化（IR 观测用）。</param>
    /// <param name="labelFormatCheck">编译期标签格式校验（标签名 → 错误消息，null = 合格）；null = 不校验。</param>
    public static CompileOptions Interactive(IEnumerable<string>? extVars = null, bool optimize = true,
        Func<string, string?>? labelFormatCheck = null) => new()
        {
            ExtVars = ToSet(extVars),
            Optimize = optimize,
            LabelFormatCheck = labelFormatCheck,
        };

    static ImmutableHashSet<string>? ToSet(IEnumerable<string>? extVars)
        => extVars is null ? null : [.. extVars];
}