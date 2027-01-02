#nullable enable

using System.Globalization;

namespace EasyCon.Python.Plugins;

/// <summary>极简 TOML 子集解析（仅支持插件清单所需的 section、字符串、数组、布尔和数字），零外部依赖。</summary>
internal static class TomlLite
{
    public static Dictionary<string, string> ParseFlat(string content, string sourcePath)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string section = "";

        string[] lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string raw = StripComment(lines[i]).Trim();
            if (raw.Length == 0) continue;

            if (raw.StartsWith('[') && raw.EndsWith(']'))
            {
                section = raw[1..^1].Trim();
                if (section.Length == 0)
                {
                    throw new FormatException($"{sourcePath}:{i + 1}: 空的 TOML section");
                }

                continue;
            }

            int eq = raw.IndexOf('=');
            if (eq <= 0)
            {
                throw new FormatException($"{sourcePath}:{i + 1}: 无法解析的行 '{raw}'");
            }

            string key = raw[..eq].Trim();
            string value = ParseValue(raw[(eq + 1)..].Trim(), sourcePath, i + 1);
            string fullKey = section.Length > 0 ? $"{section}.{key}" : key;
            result[fullKey] = value;
        }

        return result;
    }

    private static string StripComment(string line)
    {
        bool inQuotes = false;
        bool inSingle = false;
        bool escaped = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (c == '\\' && inQuotes)
            {
                escaped = true;
                continue;
            }

            if (inSingle)
            {
                if (c == '\'') inSingle = false;
                continue;
            }
            if (c == '"') inQuotes = !inQuotes;
            else if (c == '\'' && !inQuotes) inSingle = true;
            else if (c == '#' && !inQuotes) return line[..i];
        }

        return line;
    }

    private static string ParseValue(string token, string path, int line)
    {
        if (token.Length == 0) throw new FormatException($"{path}:{line}: 缺少值");
        if (token[0] == '"')
        {
            if (token.Length < 2 || token[^1] != '"')
            {
                throw new FormatException($"{path}:{line}: 未闭合的字符串");
            }

            return Unescape(token[1..^1]);
        }

        if (token[0] == '\'')
        {
            if (token.Length < 2 || token[^1] != '\'')
            {
                throw new FormatException($"{path}:{line}: 未闭合的字面量字符串");
            }

            return token[1..^1];
        }

        if (token[0] == '[')
        {
            if (token[^1] != ']') throw new FormatException($"{path}:{line}: 未闭合的数组");
            var parts = new List<string>();
            string inner = token[1..^1].Trim();
            if (inner.Length > 0)
            {
                foreach (string item in SplitArray(inner))
                {
                    parts.Add(ParseValue(item.Trim(), path, line));
                }
            }

            return string.Join(",", parts.Select(p => EscapeComma(p)));
        }

        return token;
    }

    private static IEnumerable<string> SplitArray(string inner)
    {
        bool inQuotes = false;
        bool inSingle = false;
        bool escaped = false;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (escaped) { escaped = false; continue; }
            if (c == '\\' && inQuotes) { escaped = true; continue; }
            if (inSingle)
            {
                if (c == '\'') inSingle = false;
            }
            else if (c == '"') inQuotes = !inQuotes;
            else if (c == '\'' && !inQuotes) inSingle = true;
            else if (c == ',' && !inQuotes && !inSingle)
            {
                yield return inner[start..i];
                start = i + 1;
            }
        }

        yield return inner[start..];
    }

    private static string EscapeComma(string s) => s.Replace("%", "%25", StringComparison.Ordinal).Replace(",", "%2C", StringComparison.Ordinal);

    public static IReadOnlyList<string> DecodeArray(string flatValue)
    {
        if (flatValue.Length == 0) return Array.Empty<string>();
        return flatValue.Split(',').Select(p => p.Replace("%2C", ",", StringComparison.Ordinal).Replace("%25", "%", StringComparison.Ordinal)).ToList();
    }

    private static string Unescape(string raw)
    {
        return raw.Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("\\t", "\t", StringComparison.Ordinal)
            .Replace("\\\"", "\"", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);
    }
}