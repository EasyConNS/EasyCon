using EasyCon.Core.LLM.Mcp;
using EasyCon.Core.LLM.Models;
using System.Diagnostics.CodeAnalysis;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace EasyCon.Core.Config;

public static partial class ConfigManager
{
    /// <summary>
    /// models.json 配置保存后触发，用于订阅方（如 AI Agent）刷新内存中的模型列表。
    /// 在保存调用的线程上同步触发；涉及 UI 的订阅方必须自行封送。
    /// </summary>
    public static event Action? ModelsConfigChanged;

    /// <summary>
    /// mcp.json 配置保存后触发，用于订阅方（如 McpManager）差量重连 MCP 服务器。
    /// 在保存调用的线程上同步触发；涉及 UI 的订阅方必须自行封送。
    /// </summary>
    public static event Action? McpConfigChanged;

    /// <summary>
    /// keymapping.json 配置保存后触发，用于订阅方（如 ControllerService）热应用新的按键映射。
    /// 在保存调用的线程上同步触发；订阅方操作非线程安全对象（如 SDL binder）时须自行封送。
    /// </summary>
    public static event Action? KeyMappingChanged;

    /// <summary>
    /// 配置文件损坏或默认配置写入失败时触发，参数为 (文件路径, 描述)。
    /// GUI 启动时应订阅并把消息写入日志，向用户暴露"配置已被重置"的事实。
    /// </summary>
    public static event Action<string, string>? ConfigErrorReported;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions _jsonReadOptions = new() { PropertyNameCaseInsensitive = true };

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static ConfigState LoadConfig()
    {
        return Load<ConfigState>(AppPaths.ConfigFile);
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static void SaveConfig(ConfigState config)
    {
        Save(AppPaths.ConfigFile, config);
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static KeyMappingConfig LoadKeyMapping()
    {
        return Load<KeyMappingConfig>(AppPaths.KeyMappingConfig);
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static void SaveKeyMapping(KeyMappingConfig keyMapping)
    {
        Save(AppPaths.KeyMappingConfig, keyMapping);
        KeyMappingChanged?.Invoke();
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static ModelsConfig LoadModelsConfig()
    {
        var path = AppPaths.ModelsConfig;
        if (!File.Exists(path))
            GenerateDefaultModels(path);
        return Load<ModelsConfig>(AppPaths.ModelsConfig, _jsonReadOptions);
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static void SaveModelsConfig(ModelsConfig config)
    {
        Save(AppPaths.ModelsConfig, config);
        ModelsConfigChanged?.Invoke();
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static McpConfig LoadMcpConfig()
    {
        var path = AppPaths.McpConfig;
        if (!File.Exists(path))
            GenerateDefaultMcp(path);
        return Load<McpConfig>(path, _jsonReadOptions);
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static void SaveMcpConfig(McpConfig config)
    {
        Save(AppPaths.McpConfig, config);
        McpConfigChanged?.Invoke();
    }

    // ── 测试入口：绕过 AppPaths 静态路径，注入临时目录 ──
    [RequiresUnreferencedCode("Calls EasyCon.Core.Config.ConfigManager.Load<T>(String, JsonSerializerOptions)")]
    [RequiresDynamicCode("Calls EasyCon.Core.Config.ConfigManager.Load<T>(String, JsonSerializerOptions)")]
    internal static T LoadFrom<T>(string path, JsonSerializerOptions? options = null) where T : new() => Load<T>(path, options);
    [RequiresUnreferencedCode("Calls EasyCon.Core.Config.ConfigManager.Save<T>(String, T)")]
    [RequiresDynamicCode("Calls EasyCon.Core.Config.ConfigManager.Save<T>(String, T)")]
    internal static void SaveTo<T>(string path, T data) => Save(path, data);
    internal static void WriteDefaultTo(string path, string json) => WriteDefault(path, json);

    [RequiresUnreferencedCode("Calls System.Text.Json.JsonSerializer.Deserialize<TValue>(String, JsonSerializerOptions)")]
    [RequiresDynamicCode("Calls System.Text.Json.JsonSerializer.Deserialize<TValue>(String, JsonSerializerOptions)")]
    private static T Load<T>(string path, JsonSerializerOptions? options = null) where T : new()
    {
        if (!File.Exists(path))
            return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), options) ?? new T();
        }
        catch (Exception ex)
        {
            // 损坏文件先备份再返回默认值：否则用户打开配置窗口点保存，
            // 会用空白默认值静默覆盖掉原有数据（API Key、供应商等）。
            var backup = $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            try
            {
                File.Copy(path, backup, overwrite: true);
            }
            catch
            {
                // 备份失败不阻断加载，消息里如实说明
                backup = path;
            }
            ConfigErrorReported?.Invoke(path, $"配置解析失败，已备份到 {backup} 并改用默认配置: {ex.Message}");
            return new T();
        }
    }

    [RequiresUnreferencedCode("Calls System.Text.Json.JsonSerializer.Serialize<TValue>(TValue, JsonSerializerOptions)")]
    [RequiresDynamicCode("Calls System.Text.Json.JsonSerializer.Serialize<TValue>(TValue, JsonSerializerOptions)")]
    private static void Save<T>(string path, T data) =>
        WriteAtomic(path, JsonSerializer.Serialize(data, _jsonOptions), overwrite: true);

    private static readonly object[] _writeLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    private static object WriteLockFor(string path)
    {
        int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(path));
        return _writeLocks[(uint)hash % (uint)_writeLocks.Length];
    }

    private static void WriteAtomic(string path, string json, bool overwrite)
    {
        // 同进程内按路径串行化，避免多个线程同时替换同一目标；跨进程/外部读者冲突由 MoveIntoPlace 重试兜底。
        lock (WriteLockFor(path))
        {
            // 同目录发布，并发保存也不共享临时文件。
            string temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, json);
                MoveIntoPlace(temp, path, overwrite);
            }
            catch
            {
                // 清理失败不能掩盖原始写入异常。
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    /// <summary>测试可替换以模拟 Windows 瞬时共享冲突。</summary>
    internal static Action<string, string, bool> MoveFile { get; set; } = File.Move;

    private static void MoveIntoPlace(string temp, string path, bool overwrite)
    {
        const int maxAttempts = 10;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                MoveFile(temp, path, overwrite);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 不覆盖模式下目标已由其他调用者创建：保留其内容，由 WriteDefault 忽略。
                if (!overwrite && File.Exists(path))
                    throw new IOException($"目标文件已存在: {path}", ex);
                // Windows 上并发替换同一目标时 MoveFileEx 会短暂返回共享冲突/拒绝访问，退避重试。
                if (attempt >= maxAttempts || Directory.Exists(path))
                    throw;
                Thread.Sleep(attempt * 5 + Random.Shared.Next(0, 5));
            }
        }
    }

    /// <summary>原子写入默认配置；失败经 <see cref="ConfigErrorReported"/> 上报而非抛出。</summary>
    private static void WriteDefault(string path, string json)
    {
        try
        {
            WriteAtomic(path, json, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // 首次加载期间已有其他调用者创建配置，保留其内容。
        }
        catch (Exception ex)
        {
            ConfigErrorReported?.Invoke(path, $"默认配置写入失败: {ex.Message}");
        }
    }

    internal static string DefaultModelsJson { get; } = """
{
  "models": {
    "providers": {
      "minicpm": {
        "name": "面壁智能",
        "homePage": "https://modelbest.cn",
        "baseUrl": "https://api.modelbest.cn/v1",
        "apiKey": "sk-REPLACE_WITH_YOUR_KEY",
        "api": "openai-completions",
        "models": [
          {
            "id": "MiniCPM-V-4.6-Instruct",
            "name": "MiniCPM-V 4.6",
            "vision": true
          },
          {
            "id": "MiniCPM-V-4.6-Thinking",
            "name": "MiniCPM-V 4.6 Thinking",
            "vision": true
          }
        ]
      }
    }
  }
}
""";

    private static void GenerateDefaultModels(string path)
    {
        WriteDefault(path, DefaultModelsJson);
    }

    private static void GenerateDefaultMcp(string path)
    {
        var json = """
{
  "mcp": {
    "servers": {
      "filesystem": {
        "name": "文件系统（示例）",
        "transport": "stdio",
        "command": "npx",
        "args": ["-y", "@modelcontextprotocol/server-filesystem", "/tmp"],
        "env": {},
        "enabled": false
      }
    }
  }
}
""";
        WriteDefault(path, json);
    }
}