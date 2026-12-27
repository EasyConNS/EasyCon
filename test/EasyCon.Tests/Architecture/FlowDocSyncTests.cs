#nullable enable
using EasyCon.Core.Flow;
using EasyCon.Core.LLM.Agent.Mcp;
using EasyCon.Core.LLM.Agent.Tools;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EasyCon.Tests.Architecture;

/// <summary>
/// docs/Flow.md 与 <c>src/EasyCon.Core/Flow/</c> 的同步契约：节点目录（类型 / 层 / 端口 / 参数）、
/// 慢感知字段、OCR 后端、HTTP 路由、MCP 工具、文档里写死的常量与端口，全部双向比对。
/// 文档漂移即红；代码与文档真的一致时才绿。散文（§2.1 语义、§7 挂账）不在此列。
/// </summary>
[TestFixture]
public class FlowDocSyncTests
{
    // ---- 节点目录 ----

    [Test]
    public void NodeCatalog_TypesAreDocumentedAndViceVersa()
    {
        List<string> documented = [];
        foreach (string[] row in NodeRows())
            documented.Add(Unquote(row[0]));

        List<string> expected = FlowNodeCatalog.Nodes.Select(node => node.Type).ToList();
        (List<string> missing, List<string> extra) = Diff(expected, documented);

        Assert.That(Problems(missing, extra), Is.Empty,
            "docs/Flow.md §2 节点目录的类型列与 FlowNodeCatalog.Nodes 不同步");
    }

    [Test]
    public void NodeCatalog_LayersMatchDocument()
    {
        Dictionary<string, string> layerNames = new(StringComparer.Ordinal)
        {
            ["控制流"] = FlowNodeCatalog.LayerFlow,
            ["感知"] = FlowNodeCatalog.LayerSense,
            ["决策"] = FlowNodeCatalog.LayerDecision,
            ["动作"] = FlowNodeCatalog.LayerActuation,
        };

        List<string> problems = [];
        foreach (string[] row in NodeRows())
        {
            string type = Unquote(row[0]);
            FlowNodeSpec? spec = FlowNodeCatalog.Find(type);
            if (spec is null)
                continue; // 类型缺失由 NodeCatalog_TypesAreDocumentedAndViceVersa 负责

            if (!layerNames.TryGetValue(row[1].Trim(), out string? layer))
                problems.Add($"{type}: 文档层名「{row[1]}」不在 控制流/感知/决策/动作 之内");
            else if (layer != spec.Layer)
                problems.Add($"{type}: 文档层 {row[1]}（{layer}）≠ 目录层 {spec.Layer}");
        }

        Assert.That(problems, Is.Empty, "docs/Flow.md §2 的「层」列与 FlowNodeCatalog 不一致");
    }

    [Test]
    public void NodeCatalog_PortsMatchDocument()
    {
        Dictionary<string, string> kindNames = new(StringComparer.Ordinal)
        {
            ["ein"] = "exec-in",
            ["eout"] = "exec-out",
            ["din"] = "data-in",
            ["dout"] = "data-out",
        };

        List<string> problems = [];
        foreach (string[] row in NodeRows())
        {
            string type = Unquote(row[0]);
            FlowNodeSpec? spec = FlowNodeCatalog.Find(type);
            if (spec is null)
                continue;

            List<FlowPortSpec> remaining = [.. spec.Ports];
            foreach ((string name, string? kind, string? portType) in ParsePorts(row[3]))
            {
                string? expectedKind = kind is null ? null : kindNames.GetValueOrDefault(kind);
                if (kind is not null && expectedKind is null)
                {
                    problems.Add($"{type}: 文档端口 {name} 的 kind 记号「{kind}」未知");
                    continue;
                }

                int index = remaining.FindIndex(port =>
                    port.Name == name
                    && (expectedKind is null || port.Kind == expectedKind)
                    && (portType is null || port.Type == portType));

                if (index < 0)
                    problems.Add($"{type}: 文档端口 {name}({kind ?? "未标注"}:{portType ?? "未标注"}) 在目录里没有对应项");
                else
                    remaining.RemoveAt(index);
            }

            foreach (FlowPortSpec port in remaining)
                problems.Add($"{type}: 目录端口 {port.Name}({port.Kind}:{port.Type}) 未出现在文档");
        }

        Assert.That(problems, Is.Empty, "docs/Flow.md §2 的端口列与 FlowNodeCatalog 不一致");
    }

    [Test]
    public void NodeCatalog_ParamsMatchDocument()
    {
        List<string> problems = [];
        foreach (string[] row in NodeRows())
        {
            string type = Unquote(row[0]);
            FlowNodeSpec? spec = FlowNodeCatalog.Find(type);
            if (spec is null)
                continue;

            List<(string Name, string? Default, string? Annotation)> documented = ParseParams(row[4]);
            List<string> documentedNames = documented.Select(param => param.Name).ToList();
            List<string> expectedNames = spec.Params.Select(param => param.Name).ToList();
            if (!documentedNames.SequenceEqual(expectedNames, StringComparer.Ordinal))
            {
                problems.Add($"{type}: 参数顺序/集合不一致——文档 [{string.Join(", ", documentedNames)}] vs 目录 [{string.Join(", ", expectedNames)}]");
                continue;
            }

            for (int i = 0; i < documented.Count; i++)
            {
                (string name, string? documentedDefault, string? annotation) = documented[i];
                FlowParamSpec param = spec.Params[i];

                if (param.Default is null)
                {
                    if (documentedDefault is not null)
                        problems.Add($"{type}.{name}: 目录没有默认值，文档却写了 {documentedDefault}");
                }
                else
                {
                    string expectedDefault = param.Default.Value.GetRawText();
                    if (documentedDefault is null)
                        problems.Add($"{type}.{name}: 目录默认值 {expectedDefault}，文档未写");
                    else if (!string.Equals(documentedDefault, expectedDefault, StringComparison.Ordinal))
                        problems.Add($"{type}.{name}: 文档默认值 {documentedDefault} ≠ 目录默认值 {expectedDefault}");
                }

                if (param.Options is not null)
                {
                    List<string> documentedOptions = Backticked(annotation ?? string.Empty);
                    if (annotation is null || !documentedOptions.SequenceEqual(param.Options, StringComparer.Ordinal))
                        problems.Add($"{type}.{name}: 文档可选值 [{string.Join(", ", documentedOptions)}] ≠ 目录 [{string.Join(", ", param.Options)}]");
                }
                else if (annotation is not null && !string.Equals(annotation, param.Type, StringComparison.Ordinal))
                {
                    problems.Add($"{type}.{name}: 文档类型标注「{annotation}」≠ 目录类型 {param.Type}");
                }
            }
        }

        Assert.That(problems, Is.Empty, "docs/Flow.md §2 的参数列与 FlowNodeCatalog 不一致");
    }

    [Test]
    public void NodeCatalog_SlowFieldsAreDocumented()
    {
        List<string> documented = [];
        foreach (string[] row in TableRows(Section(Doc(), "### 3.1 慢感知", "### 3.2")))
            documented.Add(Unquote(row[0]));

        List<string> expected = FlowNodeCatalog.SlowFields.Select(field => field.Name).ToList();
        (List<string> missing, List<string> extra) = Diff(expected, documented);

        Assert.That(Problems(missing, extra), Is.Empty,
            "docs/Flow.md §3.1 慢感知字段表与 FlowNodeCatalog.SlowFields 不同步");
    }

    [Test]
    public void NodeCatalog_OcrBackendsAreDocumented()
    {
        string section = Section(Doc(), "## 2. 节点目录", "### 2.1");
        Match match = Regex.Match(section, @"ocrBackends`（(?<list>[^）]*)）");
        Assert.That(match.Success, Is.True, "docs/Flow.md §2 缺少 ocrBackends 列表");

        List<string> documented = Backticked(match.Groups["list"].Value);
        (List<string> missing, List<string> extra) = Diff(FlowNodeCatalog.OcrBackends.ToList(), documented);
        Assert.That(Problems(missing, extra), Is.Empty,
            "docs/Flow.md §2 的 ocrBackends 与 FlowNodeCatalog.OcrBackends 不同步");

        string? optionsRow = TableRows(Section(Doc(), "## 4. HTTP API", "### 4.1"))
            .FirstOrDefault(row => row.Length >= 3 && row[0] == "POST" && Unquote(row[1]) == "/api/options")?[2];
        Assert.That(optionsRow, Is.Not.Null, "docs/Flow.md §4 缺少 POST /api/options 行");
        foreach (string backend in FlowNodeCatalog.OcrBackends)
            Assert.That(optionsRow, Does.Contain($"`{backend}`"), $"POST /api/options 行未列出 OCR 后端 {backend}");
    }

    [Test]
    public void NodeCatalog_PayloadKeysAreDocumented()
    {
        string section = Section(Doc(), "## 2. 节点目录", "### 2.1");
        using JsonDocument payload = JsonDocument.Parse(FlowServiceState.NodeCatalogJson());
        List<string> keys = payload.RootElement.EnumerateObject().Select(property => property.Name).ToList();

        foreach (string key in new[] { "nodes", "slow", "keys", "ocrBackends" })
            Assert.That(keys, Does.Contain(key), $"GET /api/nodes 的响应缺少 {key}");

        // 文档只逐项说明 nodes 之外的三个字段（nodes 就是 §2 的表本身）。
        foreach (string key in new[] { "slow", "keys", "ocrBackends" })
            Assert.That(section, Does.Contain($"`{key}`"), $"docs/Flow.md §2 未说明 /api/nodes 返回 {key}");
    }

    // ---- HTTP 路由 ----

    [Test]
    public void HttpRoutes_DocumentedRoutesMatchCode()
    {
        List<string> code = CodeRoutes();
        Assert.That(code, Is.Not.Empty, "没有从 FlowServiceHttp.cs 解析出任何路由，解析正则可能已失效");

        List<string> documented = [];
        foreach (string[] row in TableRows(Section(Doc(), "## 4. HTTP API", "### 4.1")))
            documented.Add($"{row[0].Trim()} {RoutePath(row[1])}");

        (List<string> missing, List<string> extra) = Diff(code, documented);
        Assert.That(Problems(missing, extra), Is.Empty,
            "docs/Flow.md §4 路由表与 FlowServiceHttp 的 case (\"METHOD\", \"/path\") 不同步");
    }

    [Test]
    public async Task HttpRoutes_RespondOnLiveService()
    {
        using FlowServiceState state = new();
        await using FlowServiceHttp http = new(state, 0);
        await http.StartAsync(CancellationToken.None);
        using HttpClient client = new() { BaseAddress = new Uri(http.Url) };

        List<string> problems = [];
        foreach (string route in CodeRoutes())
        {
            string[] parts = route.Split(' ', 2);
            HttpResponseMessage response = parts[0] == "GET"
                ? await client.GetAsync(parts[1])
                : await client.PostAsync(parts[1], new StringContent("{}", Encoding.UTF8, "application/json"));

            if ((int)response.StatusCode == 404)
                problems.Add($"{route} → 404（代码里有 case 分支，运行时却没有这条路由）");
            response.Dispose();
        }

        using HttpResponseMessage unknown = await client.GetAsync("/api/flow-doc-sync-not-a-route");
        Assert.That((int)unknown.StatusCode, Is.EqualTo(404), "未知路径必须 404，否则上面的探测没有意义");
        Assert.That(problems, Is.Empty, "FlowServiceHttp 运行时路由与源码 case 分支不一致");
        Assert.That(http.Port, Is.GreaterThan(0), "port=0 必须由系统分配实际端口");
        Assert.That(http.Url, Is.EqualTo($"http://127.0.0.1:{http.Port}"), "文档 §4 声称服务只绑定 127.0.0.1");
    }

    // ---- MCP 工具 ----

    [Test]
    public void McpTools_DocumentedToolsMatchRegistry()
    {
        using FlowServiceState state = new();
        ToolRegistry registry = new();
        FlowServiceTools.RegisterAll(registry, state);

        List<KeyValuePair<string, IAiTool>> tools = registry.Snapshot().ToList();
        List<string> code = tools.Select(pair => pair.Key).ToList();
        Assert.That(code, Is.Not.Empty, "FlowServiceTools.RegisterAll 没有注册任何工具");

        List<string> documented = [];
        List<string> problems = [];
        foreach (string[] row in TableRows(Section(Doc(), "### 4.1 MCP", "## 5. 宿主与装配")))
        {
            string name = Unquote(row[0]);
            documented.Add(name);

            IAiTool? tool = registry.Get(name);
            if (tool is null)
                continue; // 名字缺失由下面的集合比对负责

            bool documentedConfirmation = row[1].Contains('是');
            if (documentedConfirmation != tool.RequiresConfirmation)
                problems.Add($"{name}: 文档「需确认={row[1]}」≠ 代码 RequiresConfirmation={tool.RequiresConfirmation}");
        }

        (List<string> missing, List<string> extra) = Diff(code, documented);
        Assert.That(Problems(missing, extra), Is.Empty,
            "docs/Flow.md §4.1 工具表与 FlowServiceTools.RegisterAll 不同步");
        Assert.That(problems, Is.Empty, "docs/Flow.md §4.1 的「需确认」列与 IAiTool.RequiresConfirmation 不一致");
    }

    [Test]
    public void McpTools_DangerousToolsAreNotExportedByDefault()
    {
        using FlowServiceState state = new();
        ToolRegistry registry = new();
        FlowServiceTools.RegisterAll(registry, state);

        List<string> safe = McpServerHost.ExportTools(registry).Select(tool => tool.ProtocolTool.Name).ToList();
        List<string> expected = registry.Snapshot()
            .Where(pair => !pair.Value.RequiresConfirmation)
            .Select(pair => pair.Key)
            .ToList();

        (List<string> missing, List<string> extra) = Diff(expected, safe);
        Assert.That(Problems(missing, extra), Is.Empty,
            "docs/Flow.md §0.4 声称「MCP 默认不导出需要确认的工具」，与 McpServerHost.ExportTools 的默认行为不符");
    }

    // ---- 文档里写死的常量 ----

    [Test]
    public void Constants_WatchdogStepLimitMatchesCode()
    {
        FieldInfo field = typeof(FlowExecutor).GetField("HardStepLimit", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.That(field, Is.Not.Null, "FlowExecutor.HardStepLimit 不存在（常量改名后请同步本测试）");
        int hardLimit = (int)field.GetRawConstantValue()!;

        string text = Doc();
        Assert.That(DocNumber(text, @"硬上限\s*(\d+)", "§1 maxSteps 硬上限"), Is.EqualTo(hardLimit),
            "docs/Flow.md §1 的看门狗硬上限与 FlowExecutor.HardStepLimit 不一致");
        Assert.That(DocNumber(text, @"min\(maxSteps,\s*(\d+)\)", "§3 看门狗步数公式"), Is.EqualTo(hardLimit),
            "docs/Flow.md §3 的看门狗步数公式与 FlowExecutor.HardStepLimit 不一致");
    }

    [Test]
    public void Constants_RegexTimeoutMatchesCode()
    {
        FieldInfo field = typeof(FlowNodeRuntime).GetField("RegexTimeout", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.That(field, Is.Not.Null, "FlowNodeRuntime.RegexTimeout 不存在（常量改名后请同步本测试）");
        TimeSpan timeout = (TimeSpan)field.GetValue(null)!;

        int documentedMs = DocNumber(Doc(), @"(\d+)\s*ms 匹配超时", "§2.1 regex 匹配超时");
        Assert.That(timeout, Is.EqualTo(TimeSpan.FromMilliseconds(documentedMs)),
            "docs/Flow.md §2.1 的 regex 匹配超时与 FlowNodeRuntime.RegexTimeout 不一致");
    }

    [Test]
    public void Constants_TrialRunTimeoutMatchesCode()
    {
        MethodInfo method = typeof(FlowServiceState).GetMethod(nameof(FlowServiceState.RunNode))!;
        Assert.That(method, Is.Not.Null, "FlowServiceState.RunNode 不存在");
        object? fallback = method.GetParameters()[1].DefaultValue;
        Assert.That(fallback, Is.Not.Null, "FlowServiceState.RunNode 的 timeoutSec 没有默认值，文档里的「试跑默认 N 秒」应改为「见实现」");

        int documentedSeconds = DocNumber(Doc(), @"试跑默认\s*(\d+)\s*秒", "§3.2 试跑默认超时");
        Assert.That(Convert.ToInt32(fallback, CultureInfo.InvariantCulture), Is.EqualTo(documentedSeconds),
            "docs/Flow.md §3.2 的试跑默认超时与 FlowServiceState.RunNode 的 timeoutSec 默认值不一致");
    }

    [Test]
    public void Constants_RunStatusValuesMatchCode()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "EasyCon.Core", "Flow", "FlowServiceState.cs"));
        List<string> code = [];
        foreach (Match assignment in Regex.Matches(source, @"Status\s*=\s*(?<expr>[^;]+);"))
        {
            foreach (Match literal in Regex.Matches(assignment.Groups["expr"].Value, "\"(?<value>[^\"]*)\""))
            {
                if (!code.Contains(literal.Groups["value"].Value, StringComparer.Ordinal))
                    code.Add(literal.Groups["value"].Value);
            }
        }

        Assert.That(code, Is.Not.Empty, "没有从 FlowServiceState.cs 解析出任何运行状态字面量");
        string? line = Doc().Split('\n').FirstOrDefault(candidate => candidate.Contains("status` 取值：", StringComparison.Ordinal));
        Assert.That(line, Is.Not.Null, "docs/Flow.md §4 缺少 status 取值说明");

        string values = line![(line.IndexOf("取值：", StringComparison.Ordinal) + "取值：".Length)..];
        List<string> documented = Backticked(values);
        (List<string> missing, List<string> extra) = Diff(code, documented);
        Assert.That(Problems(missing, extra), Is.Empty,
            "docs/Flow.md §4 的 status 取值与 FlowServiceState 里赋给 Status 的字面量不同步");
    }

    [Test]
    public void Constants_DefaultPortMatchesFrontendAndServeCommand()
    {
        string text = Doc();
        int documentedPort = DocNumber(text, @"历史默认端口\s*\*\*(\d+)\*\*", "§4 历史默认端口");

        string serve = File.ReadAllText(Path.Combine(RepoRoot(), "src", "EasyCon2.CLI", "ServeCommand.cs"));
        Match serveMatch = Regex.Match(serve, @"DefaultValueFactory\s*=\s*_\s*=>\s*(?<port>\d+)");
        Assert.That(serveMatch.Success, Is.True, "ServeCommand.cs 里找不到 --port 的默认值");
        Assert.That(int.Parse(serveMatch.Groups["port"].Value, CultureInfo.InvariantCulture), Is.EqualTo(documentedPort),
            "docs/Flow.md §4 的历史默认端口与 ServeCommand --port 默认值不一致");

        string api = File.ReadAllText(Path.Combine(RepoRoot(), "frontend", "src", "easycon_flow", "api.py"));
        Match apiMatch = Regex.Match(api, @"DEFAULT_BASE_URL\s*=\s*""http://127\.0\.0\.1:(?<port>\d+)""");
        Assert.That(apiMatch.Success, Is.True, "frontend/src/easycon_flow/api.py 里找不到 DEFAULT_BASE_URL 的默认地址");
        int frontendPort = int.Parse(apiMatch.Groups["port"].Value, CultureInfo.InvariantCulture);
        Assert.That(frontendPort, Is.EqualTo(documentedPort),
            "docs/Flow.md §4 的历史默认端口与前端 DEFAULT_BASE_URL 默认地址不一致");

        foreach (Match match in Regex.Matches(text, @"127\.0\.0\.1:(?<port>\d+)"))
        {
            Assert.That(int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture), Is.EqualTo(frontendPort),
                $"docs/Flow.md 里出现的 127.0.0.1:{match.Groups["port"].Value} 与前端默认端口不一致");
        }

        Assert.That(Section(text, "## 4. HTTP API", "### 4.1"), Does.Contain("--backend"),
            "docs/Flow.md §4 应说明前端用 --backend 指定后端地址");
    }

    // ---- 暂停开发的事实（入口已停用，文档必须继续这么写） ----

    [Test]
    public void PausedHosts_DoNotRegisterFlowService()
    {
        List<string> problems = [];
        string[] symbols = ["FlowServiceHttp", "FlowServiceTools"];

        foreach (string file in RepoFiles(Path.Combine("src", "EasyCon2.Avalonia"), [".cs"]))
        {
            string content = File.ReadAllText(file);
            foreach (string symbol in symbols)
            {
                if (content.Contains(symbol, StringComparison.Ordinal))
                    problems.Add($"{Path.GetRelativePath(RepoRoot(), file)} 引用了 {symbol}");
            }
        }

        string program = File.ReadAllText(Path.Combine(RepoRoot(), "src", "EasyCon2.CLI", "Program.cs"));
        foreach (string symbol in new[] { "FlowCommand", "FlowServiceHttp", "FlowServiceTools" })
        {
            if (program.Contains(symbol, StringComparison.Ordinal))
                problems.Add($"src/EasyCon2.CLI/Program.cs 引用了 {symbol}");
        }

        Assert.That(problems, Is.Empty,
            "docs/Flow.md 顶部声称「GUI 不启动 HTTP 接口、不注册 Flow 工具；CLI 不注册 Flow 命令，仅注册独立 server 入口 serve」，代码已不再如此");
    }

    [Test]
    public void PausedHosts_DeadPortSwitchIsNotReferenced()
    {
        List<string> problems = [];
        foreach (string directory in new[] { "src", Path.Combine("frontend", "src"), "ci" })
        {
            foreach (string file in RepoFiles(directory, [".cs", ".py", ".sh", ".bat", ".json", ".yml", ".yaml", ".toml"]))
            {
                if (File.ReadAllText(file).Contains("EC_FLOW_PORT", StringComparison.Ordinal))
                    problems.Add(Path.GetRelativePath(RepoRoot(), file));
            }
        }

        Assert.That(Doc(), Does.Not.Contain("EC_FLOW_PORT"),
            "EC_FLOW_PORT 在代码里没有任何引用，文档不应再提这个失效开关");
        Assert.That(problems, Is.Empty, "EC_FLOW_PORT 已无实现，代码里不应再出现");
    }

    // ---- 文档侧解析 ----

    private static string Doc() => File.ReadAllText(Path.Combine(RepoRoot(), "docs", "Flow.md"));

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EasyCon2.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "从测试输出目录向上找不到 EasyCon2.slnx");
        return dir!.FullName;
    }

    private static List<string> RepoFiles(string relativeDirectory, string[] extensions)
    {
        string root = Path.Combine(RepoRoot(), relativeDirectory);
        List<string> files = [];
        if (!Directory.Exists(root))
            return files;

        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            string[] segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(segment => segment is "bin" or "obj" or "node_modules" or ".venv" or ".git"))
                continue;
            if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                continue;
            files.Add(file);
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    private static string Section(string text, string begin, string end)
    {
        int start = text.IndexOf(begin, StringComparison.Ordinal);
        int stop = text.IndexOf(end, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"docs/Flow.md 缺少章节标题 {begin}");
        Assert.That(stop, Is.GreaterThan(start), $"docs/Flow.md 缺少章节标题 {end}");
        return text[start..stop];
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

        Assert.That(rows, Is.Not.Empty, "章节里没有解析到表格");
        rows.RemoveAt(0);
        return rows;
    }

    private static List<string[]> NodeRows() => TableRows(Section(Doc(), "## 2. 节点目录", "### 2.1"));

    private static List<string> CodeRoutes()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "EasyCon.Core", "Flow", "FlowServiceHttp.cs"));
        List<string> routes = [];
        foreach (Match match in Regex.Matches(source, @"case \(""(?<method>[A-Z]+)"", ""(?<path>/[^""]*)""\):"))
            routes.Add($"{match.Groups["method"].Value} {match.Groups["path"].Value}");
        return routes;
    }

    /// <summary>文档路由单元格可能带查询串（`/api/flow/status?runId=`），代码只按路径分派。</summary>
    private static string RoutePath(string cell)
    {
        string path = Unquote(cell);
        int query = path.IndexOf('?');
        return query < 0 ? path : path[..query];
    }

    private static List<(string Name, string? Kind, string? Type)> ParsePorts(string cell)
    {
        List<(string Name, string? Kind, string? Type)> ports = [];
        foreach (string part in cell.Split('、'))
        {
            string trimmed = part.Trim();
            if (trimmed.Length == 0 || trimmed == "—")
                continue;

            Match match = Regex.Match(trimmed, @"^(?<names>`[^`]+`(?:/`[^`]+`)*)(?:\((?<annotation>[^)]*)\))?$");
            Assert.That(match.Success, Is.True, $"docs/Flow.md 端口列无法解析「{trimmed}」");

            string? kind = null;
            string? type = null;
            if (match.Groups["annotation"].Success)
            {
                string annotation = match.Groups["annotation"].Value;
                int colon = annotation.IndexOf(':');
                if (colon >= 0)
                {
                    kind = annotation[..colon];
                    type = annotation[(colon + 1)..];
                }
                else
                {
                    kind = annotation;
                }
            }

            foreach (string name in match.Groups["names"].Value.Split('/'))
                ports.Add((Unquote(name), kind, type));
        }

        return ports;
    }

    private static List<(string Name, string? Default, string? Annotation)> ParseParams(string cell)
    {
        List<(string Name, string? Default, string? Annotation)> parameters = [];
        foreach (string part in cell.Split('、'))
        {
            string trimmed = part.Trim();
            if (trimmed.Length == 0 || trimmed == "—")
                continue;

            Match match = Regex.Match(trimmed,
                @"^(?<names>`[^`]+`(?:/`[^`]+`)*)(?:=(?<default>[^（(]*))?(?:[(（](?<annotation>[^)]*)[)）])?$");
            Assert.That(match.Success, Is.True, $"docs/Flow.md 参数列无法解析「{trimmed}」");

            string? defaultText = match.Groups["default"].Success ? match.Groups["default"].Value.Trim() : null;
            string? annotation = match.Groups["annotation"].Success ? match.Groups["annotation"].Value : null;

            foreach (string name in match.Groups["names"].Value.Split('/'))
                parameters.Add((Unquote(name), defaultText, annotation));
        }

        return parameters;
    }

    private static List<string> Backticked(string text)
    {
        List<string> tokens = [];
        foreach (Match match in Regex.Matches(text, "`(?<token>[^`]+)`"))
            tokens.Add(match.Groups["token"].Value);
        return tokens;
    }

    private static int DocNumber(string text, string pattern, string what)
    {
        MatchCollection matches = Regex.Matches(text, pattern);
        Assert.That(matches.Count, Is.GreaterThan(0), $"docs/Flow.md 里找不到「{what}」的数值（正则 {pattern}）");

        List<int> values = matches
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct()
            .ToList();
        Assert.That(values, Has.Count.EqualTo(1), $"docs/Flow.md 里「{what}」出现多个互相矛盾的数值：{string.Join(", ", values)}");
        return values[0];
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
}