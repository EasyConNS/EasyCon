#nullable enable

namespace EasyCon.Python.Plugins;

/// <summary>插件清单（<c>ezcon_plugin.toml</c>）。permissions 当前仅作声明，运行时一律不授予。</summary>
public sealed record PythonPluginManifest(
    string Id,
    string Version,
    string ApiVersion,
    string Entry,
    IReadOnlyList<string> Permissions,
    string DirectoryPath,
    string ManifestPath)
{
    /// <summary>声明依赖的其他插件 id（按顺序先于本插件注册）。</summary>
    public IReadOnlyList<string> Dependencies { get; init; } = Array.Empty<string>();

    public const string ManifestFileName = "ezcon_plugin.toml";
    public const string SupportedApiVersion = "1.0";

    public string EntryPath
    {
        get
        {
            string fullRoot = Path.GetFullPath(DirectoryPath);
            string fullEntry = Path.GetFullPath(Path.Combine(fullRoot, Entry));
            string rootWithSep = fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullEntry.StartsWith(rootWithSep, StringComparison.Ordinal) &&
                !string.Equals(fullEntry, fullRoot, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"插件 '{Id}' 的 entry 不能指向插件目录之外：{Entry}");
            }

            return fullEntry;
        }
    }

    public static PythonPluginManifest Load(string directoryOrManifestPath)
    {
        string manifestPath = Directory.Exists(directoryOrManifestPath) || !directoryOrManifestPath.EndsWith(".toml", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(directoryOrManifestPath, ManifestFileName)
            : directoryOrManifestPath;
        manifestPath = Path.GetFullPath(manifestPath);
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"找不到插件清单 {manifestPath}（插件目录应包含 {ManifestFileName}）", manifestPath);
        }

        string pluginDir = Path.GetDirectoryName(manifestPath)!;
        Dictionary<string, string> flat;
        try
        {
            flat = TomlLite.ParseFlat(File.ReadAllText(manifestPath), manifestPath);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"插件清单格式错误：{ex.Message}", ex);
        }

        flat.TryGetValue("id", out string? id);
        id ??= "";
        flat.TryGetValue("version", out string? version);
        version ??= "0.1.0";
        flat.TryGetValue("api_version", out string? apiVersion);
        apiVersion ??= SupportedApiVersion;
        flat.TryGetValue("entry", out string? entry);
        entry = string.IsNullOrWhiteSpace(entry) ? "__init__.py" : entry;

        if (string.IsNullOrWhiteSpace(id) || id.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '-' or '.')))
        {
            throw new InvalidOperationException($"插件清单 id 非法（仅限字母、数字、_、-、.）：'{id}'");
        }

        if (apiVersion is not ("1" or SupportedApiVersion))
        {
            throw new InvalidOperationException($"插件 '{id}' 声明了不兼容的 api_version='{apiVersion}'（当前支持 {SupportedApiVersion}）");
        }

        var permList = new List<string>();
        if (flat.TryGetValue("permissions", out string? permRaw))
        {
            permList.AddRange(TomlLite.DecodeArray(permRaw));
        }
        foreach (KeyValuePair<string, string> kv in flat)
        {
            if (kv.Key.StartsWith("permissions.", StringComparison.Ordinal))
            {
                string permKey = kv.Key["permissions.".Length..];
                if (!permList.Contains(permKey, StringComparer.Ordinal)) permList.Add(permKey);
            }
        }

        IReadOnlyList<string> dependencies = flat.TryGetValue("dependencies", out string? depRaw)
            ? TomlLite.DecodeArray(depRaw)
            : Array.Empty<string>();

        var manifest = new PythonPluginManifest(id, version, SupportedApiVersion, entry, permList, pluginDir, manifestPath)
        {
            Dependencies = dependencies,
        };
        string entryPath = manifest.EntryPath;
        if (!File.Exists(entryPath))
        {
            throw new FileNotFoundException($"插件 '{id}' 入口文件不存在：{entryPath}", entryPath);
        }

        return manifest;
    }
}