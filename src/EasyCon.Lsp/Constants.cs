using EasyCon.Script.Syntax;
using Bf = EasyCon.Script.Binding.BuiltinFunctions;

namespace EasyCon.Lsp;

/// <summary>
/// 语言关键字与内建函数表——从 EasyCon.Script 的 Lexer 词表与 BuiltinFunctions.Manifest
/// 派生（单一事实源）。手抄副本曾发生双向漂移（提示不存在的 CALL、缺 UNTIL/STRUCT、
/// OCR 签名失真），因此这里禁止再写死任何关键字/函数名；新增语言元素只改 Script 侧。
/// </summary>
internal static class Constants
{
    public static readonly string[] Keywords =
    [
        .. Lexer.KeywordNames.Select(k => k.ToUpperInvariant()),
        .. Lexer.LogicWordNames.Select(k => k.ToUpperInvariant()),
    ];

    public static readonly (string Name, string Signature, string Doc)[] BuiltinFunctions =
    [
        .. Bf.Manifest
            .Where(d => !d.IsRuntimeValue && !d.LibraryOnly)
            .Select(d =>
            {
                var name = d.Symbol.Name;
                var ps = string.Join(", ", d.Symbol.Parameters.Select(p => p.HasDefaultValue ? $"{p.Name}?" : p.Name));
                var sig = ps.Length > 0 ? $"{name} {ps}" : d.Symbol.ReturnType == EasyCon.Script.Symbols.ScriptType.Void ? name : $"{name}()";
                return (name, sig, d.Description);
            }),
    ];

    public static readonly string[] FfiTypes = ["INT", "BOOL", "STRING", "VOID", "PTR", "DOUBLE", "BYTE", "UINT", "UINT64"];

    public static readonly string[] GamepadKeys = [.. Lexer.GamepadKeywordNames];
    public static readonly string[] StickKeys = [.. Lexer.StickKeywordNames];
    public static readonly string[] Directions = [.. Lexer.DirectionKeywordNames];
    public static readonly string[] KeyMods = ["UP", "DOWN"];
}