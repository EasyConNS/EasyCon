using System.Collections.Immutable;

namespace EasyCon.Script.Modules;

/// <summary>
/// 编译选项指纹辅助。编译缓存（.ecm/.eci/.err 磁盘 + 进程缓存）已移除，编译恒现编；
/// 此处仅保留 <see cref="CompileOptions.ProductFingerprint"/> 所需的外部变量集规范化。
/// </summary>
internal static class ModuleCacheKeys
{
    /// <summary>规范化排序后的外部变量集（ExtVars 集合序不定，进指纹前排序保证稳定）。</summary>
    public static string ExtVarsKey(ImmutableHashSet<string>? extVars)
    {
        if (extVars == null || extVars.IsEmpty)
            return "";
        return string.Join("\u0001", extVars.OrderBy(v => v, StringComparer.Ordinal));
    }
}