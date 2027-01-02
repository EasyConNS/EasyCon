namespace EasyCon.Script.Syntax;

/// <summary>IMPORT 路径解析错误（docs/ModuleImportRules.md R2）。</summary>
internal enum ImportError
{
    None,
    /// <summary>无 lib/ 基准（内存单文件无项目根）。</summary>
    NoBase,
    /// <summary>绝对路径：IMPORT 必须是相对路径。</summary>
    NotRelative,
    /// <summary>规范化后逃出 lib/ 目录（如 ../）。</summary>
    OutsideLib,
    /// <summary>lib/ 下文件不存在。</summary>
    NotFound,
}

/// <summary>IMPORT 路径解析（docs/ModuleImportRules.md R2）：只允许相对路径，
/// 基准 = 项目 lib/ 目录；lib/ 顶层 *.ecs 经 R3 自动导入，子目录需显式 IMPORT。</summary>
internal static class ImportPath
{
    /// <summary>项目 lib/ 基准目录；无项目根（内存单文件）时为 null。</summary>
    public static string? LibBase(string? scriptDir)
        => scriptDir == null ? null : Path.Combine(scriptDir, "lib");

    /// <summary>由源文件路径推导 lib 基准：优先 &lt;所在目录&gt;/lib（项目根场景）；
    /// 文件位于 lib/ 内（含子目录）时取所在的 lib 目录；其余退化为 &lt;所在目录&gt;/lib。</summary>
    public static string? DeriveLibBase(string fileName)
    {
        if (fileName.Length == 0)
            return null;
        var dir = Path.GetDirectoryName(Path.GetFullPath(fileName));
        if (dir == null)
            return null;
        var candidate = Path.Combine(dir, "lib");
        if (Directory.Exists(candidate))
            return candidate;
        for (var d = dir; d != null; d = Path.GetDirectoryName(d))
            if (string.Equals(Path.GetFileName(d), "lib", StringComparison.OrdinalIgnoreCase))
                return d;
        return candidate;
    }

    /// <summary>把 IMPORT 路径解析为 lib/ 下的绝对路径；失败返回 null 并给出原因。</summary>
    public static string? Resolve(string? libBase, string lib, out ImportError error)
    {
        error = ImportError.None;
        if (libBase == null)
        {
            error = ImportError.NoBase;
            return null;
        }
        if (Path.IsPathRooted(lib))
        {
            error = ImportError.NotRelative;
            return null;
        }
        var root = Path.GetFullPath(libBase);
        var full = Path.GetFullPath(Path.Combine(root, lib));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            error = ImportError.OutsideLib;
            return null;
        }
        if (!File.Exists(full))
        {
            error = ImportError.NotFound;
            return null;
        }
        return full;
    }
}