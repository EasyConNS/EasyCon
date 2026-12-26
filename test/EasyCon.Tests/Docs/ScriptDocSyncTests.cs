#nullable enable
using EasyCon.Script.Binding;
using EasyCon.Script.Bytecode;
using EasyCon.Script.Symbols;
using EasyCon.Script.Syntax;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace EasyCon.Tests.Docs;

/// <summary>
/// docs/Script.md 附录 A（关键字）/ 附录 B（内置函数）与代码的同步契约。
/// 两个附录的表体位于 <c>&lt;!-- BEGIN/END GENERATED: ... --&gt;</c> 标记之间，由本测试生成；
/// 标记之外的手写散文不受影响。两个同步测试只做集合比对，漂移即红并列出缺失/多余条目。
/// 重新生成：<c>EASYCON_REGEN_SCRIPT_DOC=1 dotnet test test/EasyCon.Tests/EasyCon.Tests.csproj -c Release --filter "FullyQualifiedName~ScriptDocSyncTests.Regenerate_DocAppendices"</c>
/// </summary>
[TestFixture]
public class ScriptDocSyncTests
{
    private const string KeywordsBegin = "<!-- BEGIN GENERATED: keywords -->";
    private const string KeywordsEnd = "<!-- END GENERATED: keywords -->";
    private const string BuiltinsBegin = "<!-- BEGIN GENERATED: builtins -->";
    private const string BuiltinsEnd = "<!-- END GENERATED: builtins -->";
    private const string RegenSwitch = "EASYCON_REGEN_SCRIPT_DOC";

    [Test]
    public void Keywords_AppendixMatchesLexerWordLists()
    {
        List<string> documented = KeywordEntries(Section(File.ReadAllText(ScriptDocPath()), KeywordsBegin, KeywordsEnd));

        List<string> expected = [];
        foreach (KeyValuePair<string, IReadOnlyList<string>> group in KeywordGroups())
            expected.AddRange(group.Value);

        (List<string> missing, List<string> extra) = Diff(expected, documented);

        Assert.That(Problems(missing, extra), Is.Empty, RebuildHint("附录 A（关键字完整列表）"));
    }

    [Test]
    public void Builtins_AppendixMatchesBuiltinManifest()
    {
        List<string> documented = BuiltinEntries(Section(File.ReadAllText(ScriptDocPath()), BuiltinsBegin, BuiltinsEnd));

        List<string> expected = [];
        foreach (BuiltinFunctions.BuiltinDescriptor descriptor in BuiltinFunctions.Manifest)
            expected.Add(descriptor.Symbol.Name);

        (List<string> missing, List<string> extra) = Diff(expected, documented);

        Assert.That(Problems(missing, extra), Is.Empty, RebuildHint("附录 B（内置函数速查）"));
    }

    /// <summary>把两个标记之间的表体重写为当前代码派生的内容（默认只读，需显式开关）。</summary>
    [Test]
    public void Regenerate_DocAppendices()
    {
        if (Environment.GetEnvironmentVariable(RegenSwitch) != "1")
            Assert.Pass($"只读运行；设置 {RegenSwitch}=1 才重写 docs/Script.md 的附录 A/B 表体");

        string path = ScriptDocPath();
        string text = File.ReadAllText(path);
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        string updated = ReplaceSection(text, KeywordsBegin, KeywordsEnd, RenderKeywords(), newline);
        updated = ReplaceSection(updated, BuiltinsBegin, BuiltinsEnd, RenderBuiltins(), newline);

        File.WriteAllText(path, updated);
        Assert.Pass("已重写 docs/Script.md 附录 A/B 表体");
    }

    // ---- 代码侧事实源 ----

    /// <summary>Lexer 词表分组（唯一事实源：src/EasyCon.Script/Syntax/Lexer.cs 的导出属性）。</summary>
    private static List<KeyValuePair<string, IReadOnlyList<string>>> KeywordGroups()
    {
        return
        [
            new("关键字", [.. Lexer.KeywordNames]),
            new("逻辑词", [.. Lexer.LogicWordNames]),
            new("按键", [.. Lexer.GamepadKeywordNames]),
            new("摇杆", [.. Lexer.StickKeywordNames]),
            new("方向", [.. Lexer.DirectionKeywordNames]),
        ];
    }

    // ---- 渲染 ----

    private static List<string> RenderKeywords()
    {
        List<string> lines = [];
        lines.Add("| 类别 | 关键字 |");
        lines.Add("|------|--------|");

        foreach (KeyValuePair<string, IReadOnlyList<string>> group in KeywordGroups())
        {
            IEnumerable<string> quoted = group.Value.Select(name => $"`{name}`");
            lines.Add($"| {group.Key} | {string.Join(" / ", quoted)} |");
        }

        return lines;
    }

    private static List<string> RenderBuiltins()
    {
        List<string> lines = [];
        lines.Add("| 符号 | 参数 | 返回 | 路由 | 特征位 | MCU | 备注 |");
        lines.Add("|------|------|------|------|--------|-----|------|");

        foreach (BuiltinFunctions.BuiltinDescriptor descriptor in BuiltinFunctions.Manifest)
        {
            FunctionSymbol symbol = descriptor.Symbol;
            string parameters = string.Join(", ", symbol.Parameters.Select(FormatParameter));
            string mcu = descriptor.McuAvailable ? "✓" : string.Empty;
            string note = descriptor.IsRuntimeValue ? "运行时值" : string.Empty;

            List<string> cells =
            [
                $"`{symbol.Name}`",
                Escape(parameters),
                Escape(symbol.ReturnType.ToString()),
                descriptor.Route.ToString(),
                Escape(FeatureName(descriptor.FeatureBit)),
                mcu,
                note,
            ];
            lines.Add($"| {string.Join(" | ", cells)} |");
        }

        return lines;
    }

    private static string FormatParameter(ParamSymbol parameter)
    {
        string text = $"{parameter.Name}: {parameter.Type}";
        if (parameter.HasDefaultValue)
            text += $" = {FormatDefault(parameter.DefaultValue)}";
        return text;
    }

    private static string FormatDefault(object? value)
    {
        return value switch
        {
            null => "null",
            string text => $"\"{text}\"",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }

    private static string FeatureName(uint bit)
    {
        if (bit == 0)
            return string.Empty;

        foreach (FieldInfo field in typeof(EcsImageFeatures).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.IsLiteral && field.GetRawConstantValue() is uint value && value == bit)
                return field.Name;
        }

        return $"0x{bit:X}";
    }

    private static string Escape(string cell) => cell.Replace("|", "\\|", StringComparison.Ordinal);

    // ---- 文档侧解析 ----

    private static string ScriptDocPath()
    {
        DirectoryInfo? dir = new(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EasyCon2.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "从测试输出目录向上找不到 EasyCon2.slnx");

        string path = Path.Combine(dir!.FullName, "docs", "Script.md");
        Assert.That(File.Exists(path), Is.True, $"找不到 {path}");
        return path;
    }

    private static string Section(string text, string begin, string end)
    {
        int start = text.IndexOf(begin, StringComparison.Ordinal);
        int stop = text.IndexOf(end, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"docs/Script.md 缺少标记 {begin}");
        Assert.That(stop, Is.GreaterThan(start), $"docs/Script.md 缺少标记 {end}");
        return text[(start + begin.Length)..stop];
    }

    private static string ReplaceSection(string text, string begin, string end, List<string> lines, string newline)
    {
        int start = text.IndexOf(begin, StringComparison.Ordinal);
        int stop = text.IndexOf(end, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"docs/Script.md 缺少标记 {begin}");
        Assert.That(stop, Is.GreaterThan(start), $"docs/Script.md 缺少标记 {end}");

        string body = string.Join(newline, lines);
        return string.Concat(text[..(start + begin.Length)], newline, body, newline, text[stop..]);
    }

    /// <summary>表格数据行（跳过表头与分隔行）。</summary>
    private static List<string[]> TableRows(string section)
    {
        List<string[]> rows = [];

        foreach (string raw in section.Split('\n'))
        {
            string line = raw.Trim();
            if (!line.StartsWith('|') || !line.EndsWith('|'))
                continue;

            string[] cells = Regex.Split(line[1..^1], @"(?<!\\)\|")
                .Select(cell => cell.Trim().Replace("\\|", "|", StringComparison.Ordinal))
                .ToArray();

            if (cells.All(cell => cell.Length > 0 && cell.All(character => character == '-')))
                continue;

            rows.Add(cells);
        }

        if (rows.Count > 0)
            rows.RemoveAt(0);

        return rows;
    }

    private static List<string> KeywordEntries(string section)
    {
        List<string> entries = [];

        foreach (string[] row in TableRows(section))
        {
            if (row.Length < 2)
                continue;

            foreach (string part in row[1].Split(" / "))
            {
                string name = Unquote(part);
                if (name.Length > 0)
                    entries.Add(name);
            }
        }

        return entries;
    }

    private static List<string> BuiltinEntries(string section)
    {
        List<string> entries = [];

        foreach (string[] row in TableRows(section))
        {
            if (row.Length == 0)
                continue;

            string name = Unquote(row[0]);
            if (name.Length > 0)
                entries.Add(name);
        }

        return entries;
    }

    private static string Unquote(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '`' && trimmed[^1] == '`')
            return trimmed[1..^1];
        return trimmed;
    }

    // ---- 比对 ----

    private static (List<string> Missing, List<string> Extra) Diff(List<string> expected, List<string> documented)
    {
        Dictionary<string, int> expectedCounts = CountOf(expected);
        Dictionary<string, int> documentedCounts = CountOf(documented);

        List<string> missing = [];
        List<string> extra = [];

        foreach (KeyValuePair<string, int> pair in expectedCounts)
        {
            int lack = pair.Value - documentedCounts.GetValueOrDefault(pair.Key);
            for (int i = 0; i < lack; i++)
                missing.Add(pair.Key);
        }

        foreach (KeyValuePair<string, int> pair in documentedCounts)
        {
            int surplus = pair.Value - expectedCounts.GetValueOrDefault(pair.Key);
            for (int i = 0; i < surplus; i++)
                extra.Add(pair.Key);
        }

        missing.Sort(StringComparer.Ordinal);
        extra.Sort(StringComparer.Ordinal);
        return (missing, extra);
    }

    private static Dictionary<string, int> CountOf(List<string> names)
    {
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        foreach (string name in names)
            counts[name] = counts.GetValueOrDefault(name) + 1;
        return counts;
    }

    private static List<string> Problems(List<string> missing, List<string> extra)
    {
        List<string> problems = [];
        if (missing.Count > 0)
            problems.Add($"代码有、文档缺（{missing.Count}）：{string.Join(", ", missing)}");
        if (extra.Count > 0)
            problems.Add($"文档有、代码无（{extra.Count}）：{string.Join(", ", extra)}");
        return problems;
    }

    private static string RebuildHint(string what) =>
        $"docs/Script.md {what}与代码不同步；重新生成表体：{RegenSwitch}=1 dotnet test test/EasyCon.Tests/EasyCon.Tests.csproj -c Release --filter \"FullyQualifiedName~ScriptDocSyncTests.Regenerate_DocAppendices\"";
}