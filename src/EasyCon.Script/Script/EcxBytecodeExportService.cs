#nullable enable
using EasyCon.Script;
using EasyCon.Script.Bytecode.Ecx;
using System.Collections.Immutable;

namespace EasyCon.Core.Script;

public sealed record EcxBytecodeExportOptions
{
    /// <summary>兼容调用方保留的标题；SCS 原始流不写标题段。</summary>
    public string Title { get; init; } = "";
}

public sealed class EcxBytecodeExportResult
{
    internal EcxBytecodeExportResult(byte[]? bytes, IReadOnlyList<Diagnostic> diagnostics)
    {
        Bytes = bytes;
        Diagnostics = diagnostics;
    }

    public byte[]? Bytes { get; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; }
    public bool Success => Bytes is not null && !Diagnostics.HasErrors();
}

/// <summary>
/// 将 ECS 脚本源码直接导出为 SCS（10B ECX）字节流（10B 大端定长记录）。
/// 上位机交给独立 PSC 编辑器烧录时按 .scs 后缀保存/下发原始 SCS 内容。
/// 严格拒绝违反 SCS 限制的脚本：函数有参数或返回值、非全局变量、识图/OCR 等命令。
/// 下划线 `_NAME` 常量直接内联其值，不导出数值选项和标题段。
/// </summary>
public static class EcxBytecodeExportService
{
    public static EcxBytecodeExportResult Export(
        string source,
        string? sourcePath = null,
        IEnumerable<string>? externalLabels = null,
        EcxBytecodeExportOptions? options = null,
        Func<string, string?>? labelFormatCheck = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        ImmutableHashSet<string>? labelSet = externalLabels is null
            ? null
            : ImmutableHashSet.CreateRange(StringComparer.Ordinal, externalLabels);

        var result = new EcxBytecodeGenerator().Generate(source, sourcePath ?? "script.ecs", new EcxBytecodeGenerateOptions
        {
            ExternalVariables = labelSet,
            LabelFormatCheck = labelFormatCheck,
        });

        List<Diagnostic> diagnostics = result.Diagnostics.DistinctStable().ToList();
        return new EcxBytecodeExportResult(result.Success ? result.Bytes : null, diagnostics);
    }
}