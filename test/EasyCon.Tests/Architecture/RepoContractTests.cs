#nullable enable
using EasyCon.Core.Capabilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EasyCon.Tests.Architecture;

/// <summary>
/// 仓库契约测试：把原本只写在散文里的约定变成可执行检查。
/// 每条规则对应一个测试，违反即红；规则本身在这里是唯一事实源，
/// AGENTS.md 只保留无法机械化的部分。
/// </summary>
[TestFixture]
public class RepoContractTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    /// <summary>允许的项目引用矩阵（src/ 下每个工程都必须在此登记）。</summary>
    private static readonly Dictionary<string, string[]> AllowedProjectReferences = new()
    {
        ["EasyCon2.Avalonia"] = ["EasyCon.Schema", "EasyCon.Configuration", "EasyCon.Lsp", "EasyCon.SDLInput", "EasyCon.Client", "EasyCon.Protocol", "EasyCon.Script", "EasyCon.Audio", "EasyCon.Ai"],
        ["EasyCon2.CLI"] = ["EasyCon.Schema", "EasyCon.Core", "EasyCon.Lsp", "EasyCon.Server", "EasyCon.Protocol"],
        ["EasyCon.SDLInput"] = ["EasyCon.Schema"],
        ["EasyCon.Lsp"] = ["EasyCon.Script"],
        ["EasyCon.Server"] = ["EasyCon.Schema", "EasyCon.Core", "EasyCon.Protocol"],
        ["EasyCon.Client"] = ["EasyCon.Schema", "EasyCon.Protocol"],
        ["EasyCon.Configuration"] = ["EasyCon.Schema"],
        ["EasyCon.Protocol"] = [],
        ["EasyCon.Schema"] = [],
        ["EasyCon.Core"] = ["EasyCon.Schema", "EasyCon.Configuration", "EasyCon.Script", "EasyCon.Device", "EasyCon.Capture", "EasyCon.Audio", "EasyCon.Ai", "EasyCon.Python"],
        ["EasyCon.Python"] = ["EasyCon.Schema"],
        ["EasyCon.Capture"] = ["EasyCon.Schema", "EasyCon.Audio", "EzTesseract"],
        ["EasyCon.Audio"] = ["EasyCon.Schema"],
        ["EasyCon.Ai"] = ["EasyCon.Schema"],
        ["EasyCon.Script"] = ["EasyCon.Schema"],
        ["EasyCon.Device"] = ["EasyCon.Schema"],
        ["EzTesseract"] = [],
    };

    /// <summary>反引号 token 被当成「文件名」强制解析的扩展名（lead 指定的清单）。</summary>
    private static readonly string[] KnownFileExtensions =
        [".md", ".cs", ".csproj", ".slnx", ".props", ".targets", ".json", ".yml", ".yaml", ".bat", ".sh", ".axaml", ".txt"];

    /// <summary>裸文件名允许解析的根（相对仓库根）。</summary>
    private static readonly string[] BareNameRoots = ["", "docs", "src", "test", "ci", ".github"];

    /// <summary>对裸文件名做强制解析的散文；其余文档会合法地提到计划中的文件。</summary>
    private static readonly string[] StrictProseFiles = ["AGENTS.md", "docs/README.md"];

    /// <summary>EasyCon.Core 绝对不得引用的 GUI 程序集。</summary>
    private const string GuiAssemblyName = "EasyCon2.Avalonia";

    /// <summary>工具绝不能依赖的 GUI 组合视图（按全名比对，避免为它加载 GUI 程序集）。</summary>
    private const string ToolCallServiceFacade = "EasyCon2.Avalonia.Services.IToolCallService";

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EasyCon2.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "从测试输出目录向上找不到 EasyCon2.slnx");
        return dir!.FullName;
    }

    private static string[] ProjectFiles()
    {
        return Directory
            .EnumerateFiles(Path.Combine(RepoRoot, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToArray();
    }

    private static string[] RepoFiles(string root, string pattern)
    {
        return Directory
            .EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                     && !p.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}"))
            .ToArray();
    }

    [Test]
    public void ProjectReferences_FollowLayeringMatrix()
    {
        List<string> violations = [];
        List<string> unregistered = [];

        foreach (string csproj in ProjectFiles())
        {
            string name = Path.GetFileNameWithoutExtension(csproj);
            if (!AllowedProjectReferences.TryGetValue(name, out string[]? allowed))
            {
                unregistered.Add(name);
                continue;
            }

            foreach (string reference in ReadProjectReferences(csproj))
            {
                if (!allowed.Contains(reference))
                    violations.Add($"{name} → {reference}");
            }
        }

        Assert.That(unregistered, Is.Empty, "src/ 下出现未登记分层的新工程，请把它加入 AllowedProjectReferences");
        Assert.That(violations, Is.Empty, "存在越层项目引用（Core 是组合根，不是叶子；Script/Device/EzTesseract 不得反向依赖）");
    }

    [Test]
    public void LeafProjects_StayReferenceFree()
    {
        foreach (string leaf in new[] { "EasyCon.Schema", "EzTesseract", "EasyCon.Protocol" })
        {
            string csproj = Path.Combine(RepoRoot, "src", leaf, $"{leaf}.csproj");
            Assert.That(File.Exists(csproj), Is.True, csproj);
            Assert.That(ReadProjectReferences(csproj), Is.Empty, $"{leaf} 必须保持零项目引用");
        }
    }

    private static readonly string[] UiAllowedProjectClosure =
        ["EasyCon2.Avalonia", "EasyCon.Schema", "EasyCon.Configuration", "EasyCon.Lsp", "EasyCon.SDLInput", "EasyCon.Client", "EasyCon.Protocol", "EasyCon.Script", "EasyCon.Audio", "EasyCon.Ai", "EasyCon.Python"];

    private static readonly string[] HostOwnedProjects =
        ["EasyCon.Core", "EasyCon.Capture", "EasyCon.Device", "EasyCon.Server", "EasyCon2.UI.Common", "EzTesseract"];

    private static readonly string[] DirectUiBannedPackageTokens = ["Serilog", "ModelContextProtocol"];

    private static bool IsHostPackage(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.StartsWith("maa", StringComparison.Ordinal)
            || lower.Contains("flashcap", StringComparison.Ordinal)
            || lower.Contains("tesseract", StringComparison.Ordinal)
            || lower.Contains("opencv", StringComparison.Ordinal)
            || lower.Contains("system.io.ports", StringComparison.Ordinal)
            || lower.Contains("serilog", StringComparison.Ordinal);
    }

    private static List<string> ReadPackageReferences(string csproj)
    {
        return XDocument.Load(csproj)
            .Descendants("PackageReference")
            .Select(e => (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update"))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .ToList();
    }

    private static HashSet<string> ProjectClosure(string rootProject)
    {
        Dictionary<string, string> projects = ProjectFiles()
            .ToDictionary(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase);
        HashSet<string> closure = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> pending = new();
        pending.Enqueue(rootProject);
        while (pending.Count > 0)
        {
            string current = pending.Dequeue();
            if (!closure.Add(current))
                continue;
            if (projects.TryGetValue(current, out string? csproj))
            {
                foreach (string reference in ReadProjectReferences(csproj))
                    pending.Enqueue(reference);
            }
        }
        return closure;
    }

    [Test]
    public void UiDependencyClosure_ExcludesHostProjectsAndPackages()
    {
        string uiProject = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia", "EasyCon2.Avalonia.csproj");
        HashSet<string> closure = ProjectClosure("EasyCon2.Avalonia");
        List<string> violations = [];

        foreach (string project in closure)
        {
            if (HostOwnedProjects.Contains(project, StringComparer.OrdinalIgnoreCase))
                violations.Add($"UI 传递依赖了宿主工程 {project}");
            if (!UiAllowedProjectClosure.Contains(project, StringComparer.OrdinalIgnoreCase))
                violations.Add($"UI 传递依赖了未登记工程 {project}");
        }

        foreach (string package in ReadPackageReferences(uiProject))
        {
            if (DirectUiBannedPackageTokens.Any(token => package.Contains(token, StringComparison.OrdinalIgnoreCase)))
                violations.Add($"UI 直接引用了包 {package}");
        }

        foreach (string project in closure)
        {
            string csproj = Path.Combine(RepoRoot, "src", project, $"{project}.csproj");
            if (!File.Exists(csproj))
                continue;
            foreach (string package in ReadPackageReferences(csproj))
            {
                if (IsHostPackage(package))
                    violations.Add($"UI 传递依赖（经 {project}）引用了宿主包 {package}");
            }
        }

        Assert.That(violations, Is.Empty,
            "UI 依赖闭包违反阶段 E 边界（不得传递依赖宿主工程/原生采集识别/串口/Serilog，且不得直接依赖 MCP 包）：\n"
                + string.Join("\n", violations));
    }

    [Test]
    public void UiSource_ExcludesHostNamespacesAndTypes()
    {
        string avalonia = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia");
        string[] bannedNamespaces =
        [
            "EasyCon.Server", "Maa", "MaaFramework", "FlashCap", "OpenCvSharp",
            "Tesseract", "EzTesseract", "Serilog", "ModelContextProtocol", "System.IO.Ports",
        ];
        HashSet<string> bannedTypes = new(StringComparer.Ordinal)
        {
            "IControllerSession", "MaaHostSession", "MaaControllerSession", "MaaControllerBinding",
            "MaaEnvironment", "MaaHostDiagnostics", "MaaLabelConverter", "MaaModelInstaller",
            "MaaOcrService", "MaaPadInput", "MaaRecognitionSession", "MaaVisionService",
            "MaaResourceBundleLease", "FrameHub", "FrameHubCaptureSource", "IFrameHub",
            "SourceOwnership", "GenerationLease", "ControllerRunLease", "ManualInputQueue",
            "ScriptHostAssembler", "ScriptHostContext", "CapabilityLease", "HostRunCoordinator",
            "HostRunScope", "HostRunResult", "AlertDispatcher", "AlertService",
            "QQNotificationService", "QQNotificationClient", "FrameStore", "CaptureSourceCatalog",
            "CaptureSession", "McuSession", "PadSessionManager", "ScriptRunService", "RecognitionService",
        };
        List<string> violations = [];

        foreach (string file in RepoFiles(avalonia, "*.cs"))
        {
            string relative = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            SyntaxNode root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();

            foreach (UsingDirectiveSyntax directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
            {
                string? name = directive.Name?.ToString();
                if (name is null)
                    continue;
                if (bannedNamespaces.Any(ns => name.Equals(ns, StringComparison.Ordinal)
                    || name.StartsWith(ns + ".", StringComparison.Ordinal)))
                {
                    int line = directive.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    violations.Add($"{relative}:{line}: using {name}");
                }
            }

            foreach (QualifiedNameSyntax name in root.DescendantNodes().OfType<QualifiedNameSyntax>())
            {
                string full = name.ToString();
                if (bannedNamespaces.Any(ns => full.Equals(ns, StringComparison.Ordinal)
                    || full.StartsWith(ns + ".", StringComparison.Ordinal)))
                {
                    int line = name.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    violations.Add($"{relative}:{line}: {full}");
                }
            }

            foreach (SimpleNameSyntax name in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (!bannedTypes.Contains(name.Identifier.ValueText))
                    continue;
                int line = name.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                violations.Add($"{relative}:{line}: {name.Identifier.ValueText}");
            }
        }

        Assert.That(violations, Is.Empty,
            "UI 源码引用了宿主命名空间或类型（阶段 E 门禁）：\n" + string.Join("\n", violations));
    }

    [Test]
    public void OwnerLease_SourceBoundaries_Enforced()
    {
        string srcRoot = Path.Combine(RepoRoot, "src");
        string avalonia = Path.Combine(srcRoot, "EasyCon2.Avalonia");
        List<string> violations = [];

        foreach (string file in RepoFiles(srcRoot, "*.cs"))
        {
            string relative = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            string text = File.ReadAllText(file);
            if (text.Contains("__server__", StringComparison.Ordinal))
                violations.Add($"{relative}: 禁止保留 owner 名 __server__");
            if (file.Contains($"{Path.DirectorySeparatorChar}{"EasyCon2.Avalonia"}{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}{"EasyCon.Client"}{Path.DirectorySeparatorChar}"))
            {
                if (text.Contains("\"X-EasyCon-Owner\"", StringComparison.Ordinal))
                    violations.Add($"{relative}: 头名字面量只允许集中在 EasyCon.Protocol/ApiAuth.cs（请用 ApiAuth.OwnerHeaderName）");
                if (text.Contains("LeaseTable", StringComparison.Ordinal))
                    violations.Add($"{relative}: 非 Server 工程不得引用 LeaseTable");
            }
        }

        Assert.That(Directory.GetFiles(avalonia, "*", SearchOption.AllDirectories), Is.Not.Empty);
        string runtimeSource = Path.Combine(srcRoot, "EasyCon.Server", "ServerRuntime.cs");
        string runtimeText = File.ReadAllText(runtimeSource);
        Assert.That(runtimeText, Does.Contain("ConcurrentDictionary<string, McuSession>")
            .And.Contain("ConcurrentDictionary<string, CaptureSession>"), "MCU/采集必须按 owner 分片");
        Assert.That(runtimeText, Does.Not.Contain("public McuSession Mcu")
            .And.Not.Contain("public CaptureSession Capture")
            .And.Not.Contain("MaaHostSession")
            .And.Not.Contain("_mcuOwnerId")
            .And.Not.Contain("PerOwner"),
            "ServerRuntime 不得持有全局共享 MCU/采集会话或全局连接归属指针");
        Assert.That(File.Exists(Path.Combine(srcRoot, "EasyCon.Server", "LeaseTable.cs")), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(srcRoot, "EasyCon.Server", "ApiAuthGate.cs")), Does.Contain("RequiresOwner"));
        string configStateSource = File.ReadAllText(Path.Combine(srcRoot, "EasyCon.Configuration", "ConfigState.cs"));
        Assert.That(configStateSource, Does.Not.Contain("OwnerId").And.Not.Contain("owner_id"),
            "owner 是每次 GUI 启动申请的临时租约，严禁持久化到 ConfigState/config.json");

        Assert.That(violations, Is.Empty, "owner 租约源码边界违规：\n" + string.Join("\n", violations));
    }

    [Test]
    public void OwnerLease_UiAndAudioBoundaries_Enforced()
    {
        string avalonia = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia");
        string client = Path.Combine(RepoRoot, "src", "EasyCon.Client");
        HashSet<string> bannedGuiAudio = new(StringComparer.Ordinal)
        {
            "WasapiAudioCapture", "AudioRecognition", "AudioMatchMonitor", "LeaseTable", "OwnerHeaderName",
        };
        List<string> violations = [];

        foreach (string file in RepoFiles(avalonia, "*.cs"))
        {
            string relative = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            SyntaxNode root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            foreach (SimpleNameSyntax name in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (bannedGuiAudio.Contains(name.Identifier.ValueText))
                    violations.Add($"{relative}: GUI 不得引用 {name.Identifier.ValueText}");
            }

            if (!file.EndsWith("ViewModel.cs", StringComparison.Ordinal))
                continue;
            foreach (PropertyDeclarationSyntax property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            {
                if (!property.Modifiers.Any(SyntaxKind.PublicKeyword))
                    continue;
                string propName = property.Identifier.ValueText;
                if (propName.Contains("Owner", StringComparison.Ordinal)
                    || propName.Contains("Lease", StringComparison.Ordinal))
                {
                    violations.Add($"{relative}: ViewModel 不得暴露 owner/租约展示属性 {propName}");
                }
            }
        }

        foreach (string file in RepoFiles(client, "*.cs"))
        {
            SyntaxNode root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            if (root.DescendantNodes().OfType<SimpleNameSyntax>().Any(n => n.Identifier.ValueText == "AudioRecognition"))
                violations.Add($"{Path.GetRelativePath(RepoRoot, file)}: Client 不得调用本地 AudioRecognition");
        }

        string serverAudio = Path.Combine(RepoRoot, "src", "EasyCon.Server", "ServerAudioService.cs");
        Assert.That(File.Exists(serverAudio), Is.True, "server 端音频识别服务 ServerAudioService.cs 必须存在");
        Assert.That(File.ReadAllText(serverAudio), Does.Contain("AudioRecognition"), "server 端必须复用 AudioRecognition");

        Assert.That(violations, Is.Empty, "GUI 音频/owner 展示边界违规：\n" + string.Join("\n", violations));
    }

    [Test]
    public void UiBuildArtifacts_ExcludeHostDependenciesAndNativeLibraries()
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        string output = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia", "bin", configuration, "net10.0");
        Assert.That(Directory.Exists(output), Is.True, $"找不到当前配置的 UI 构建输出：{output}");
        string depsPath = Path.Combine(output, "EasyCon2.Avalonia.deps.json");
        Assert.That(File.Exists(depsPath), Is.True, $"找不到 UI deps.json：{depsPath}");

        List<string> violations = [];
        using (JsonDocument deps = JsonDocument.Parse(File.ReadAllText(depsPath)))
        {
            if (deps.RootElement.TryGetProperty("libraries", out JsonElement libraries))
            {
                foreach (JsonProperty library in libraries.EnumerateObject())
                {
                    string name = library.Name.Split('/')[0];
                    if (HostOwnedProjects.Contains(name, StringComparer.OrdinalIgnoreCase))
                        violations.Add($"deps.json 含宿主工程 {library.Name}");
                    else if (IsHostPackage(name))
                        violations.Add($"deps.json 含宿主依赖 {library.Name}");
                }
            }
        }

        foreach (string file in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
        {
            string fileName = Path.GetFileName(file);
            string stem = Path.GetFileNameWithoutExtension(file);
            string relative = Path.GetRelativePath(output, file).Replace('\\', '/');
            if (HostOwnedProjects.Contains(stem, StringComparer.OrdinalIgnoreCase))
                violations.Add($"产物含宿主程序集 {relative}");
            else if (IsHostPackage(fileName))
                violations.Add($"产物含宿主原生/托管依赖 {relative}");
        }

        Assert.That(violations, Is.Empty,
            "UI 产物泄露了宿主依赖（阶段 E 发布门禁）：\n" + string.Join("\n", violations));
    }

    [Test]
    public void PackageReferences_UseCentralVersionManagement()
    {
        string props = Path.Combine(RepoRoot, "Directory.Packages.props");
        Assert.That(File.Exists(props), Is.True, props);
        XDocument central = XDocument.Load(props);
        Assert.That(
            central.Descendants("ManagePackageVersionsCentrally").Select(e => e.Value.Trim()).FirstOrDefault(),
            Is.EqualTo("true"),
            "中央包管理必须保持开启");

        HashSet<string> declared = central
            .Descendants("PackageVersion")
            .Select(e => (string?)e.Attribute("Include"))
            .Where(v => v is not null)
            .Select(v => v!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<string> violations = [];
        foreach (string csproj in RepoFiles(RepoRoot, "*.csproj"))
        {
            foreach (XElement reference in XDocument.Load(csproj).Descendants("PackageReference"))
            {
                string? id = (string?)reference.Attribute("Include") ?? (string?)reference.Attribute("Update");
                if (id is null)
                    continue;
                string relative = Path.GetRelativePath(RepoRoot, csproj);
                if (reference.Attribute("Version") is not null)
                    violations.Add($"{relative}: {id} 内联了 Version");
                if (!declared.Contains(id))
                    violations.Add($"{relative}: {id} 未在 Directory.Packages.props 登记");
            }
        }

        Assert.That(violations, Is.Empty, "包版本只能在 Directory.Packages.props 集中声明");
    }

    [Test]
    public void TestProjects_UseNUnitOnly()
    {
        string testRoot = Path.Combine(RepoRoot, "test");
        Assert.That(Directory.Exists(testRoot), Is.True, testRoot);

        List<string> violations = [];
        foreach (string csproj in RepoFiles(testRoot, "*.csproj"))
        {
            List<string> ids = XDocument.Load(csproj)
                .Descendants("PackageReference")
                .Select(e => (string?)e.Attribute("Include") ?? string.Empty)
                .ToList();
            string relative = Path.GetRelativePath(RepoRoot, csproj);

            if (!ids.Any(id => id.Equals("NUnit", StringComparison.OrdinalIgnoreCase)))
                violations.Add($"{relative}: 缺少 NUnit");
            foreach (string id in ids)
            {
                if (id.Contains("xunit", StringComparison.OrdinalIgnoreCase)
                    || id.Contains("MSTest", StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{relative}: 使用了 {id}");
            }
        }

        Assert.That(violations, Is.Empty, "测试框架统一为 NUnit");
    }

    [Test]
    public void ViewModels_DoNotUseAvaloniaControlTypes()
    {
        string avalonia = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia");
        Assert.That(Directory.Exists(avalonia), Is.True, avalonia);

        Regex usingControls = new(@"^\s*using\s+Avalonia\.Controls\s*;", RegexOptions.Multiline);
        List<string> violations = [];

        foreach (string file in RepoFiles(avalonia, "*.cs"))
        {
            if (!Path.GetFileNameWithoutExtension(file).Contains("ViewModel", StringComparison.Ordinal))
                continue;
            string text = File.ReadAllText(file);
            if (usingControls.IsMatch(text) || text.Contains("Avalonia.Controls.", StringComparison.Ordinal))
                violations.Add(Path.GetRelativePath(RepoRoot, file));
        }

        Assert.That(violations, Is.Empty, "ViewModel 不得引用 Avalonia 控件类型（窗口/控件/布局由 View 承担）");
    }

    [Test]
    public void Tests_AvoidHostCrashingApis()
    {
        string testRoot = Path.Combine(RepoRoot, "test");
        List<string> violations = [];

        foreach (string file in RepoFiles(testRoot, "*.cs"))
        {
            SyntaxNode root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            string relative = Path.GetRelativePath(RepoRoot, file);

            // 声明名 → 声明类型（仅语法层，不做完整语义分析）；
            // WriteableBitmap.Save 走 SkiaSharp 原生 PNG 编码，无头环境下会偶发打崩测试宿主；
            // SdlEventLoop.Start() 会加载原生 SDL，测试应通过 HandleKeyEvent 驱动。
            Dictionary<string, string> declaredTypes = CollectDeclaredTypes(root);

            foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax member)
                    continue;

                string method = member.Name.Identifier.ValueText;
                string receiver = member.Expression.ToString();
                string declared = declaredTypes.TryGetValue(receiver, out string? t) ? t : string.Empty;
                int line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

                if (method == "Save"
                    && (declared.Contains("WriteableBitmap", StringComparison.Ordinal)
                        || receiver.Contains("CaptureRenderedFrame", StringComparison.Ordinal)
                        || receiver.Contains("new WriteableBitmap", StringComparison.Ordinal)))
                {
                    violations.Add($"{relative}:{line}: {receiver}.Save(...)");
                }

                if (method == "Start"
                    && (declared.Contains("SdlEventLoop", StringComparison.Ordinal)
                        || receiver.Contains("new SdlEventLoop", StringComparison.Ordinal)))
                {
                    violations.Add($"{relative}:{line}: {receiver}.Start()");
                }
            }
        }

        Assert.That(violations, Is.Empty, "测试中禁止使用会打崩宿主或加载原生依赖的 API");
    }

    private static Dictionary<string, string> CollectDeclaredTypes(SyntaxNode root)
    {
        Dictionary<string, string> declared = new(StringComparer.Ordinal);

        foreach (VariableDeclarationSyntax declaration in root.DescendantNodes().OfType<VariableDeclarationSyntax>())
        {
            string type = declaration.Type.ToString();
            foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                declared[variable.Identifier.ValueText] = type;
        }

        foreach (ParameterSyntax parameter in root.DescendantNodes().OfType<ParameterSyntax>())
        {
            if (parameter.Type is not null)
                declared[parameter.Identifier.ValueText] = parameter.Type.ToString();
        }

        foreach (PropertyDeclarationSyntax property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            declared[property.Identifier.ValueText] = property.Type.ToString();

        return declared;
    }

    [Test]
    public void CapabilitySet_IsAssembledOnlyByHostAssembler()
    {
        Type type = typeof(CapabilitySet);

        Assert.That(
            type.GetConstructors(BindingFlags.Public | BindingFlags.Instance),
            Is.Empty,
            "CapabilitySet 不得有公共构造函数：宿主只能通过 ScriptHostAssembler 装配");
        Assert.That(
            type.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance),
            Is.Not.Empty,
            "CapabilitySet 应保留 internal 构造函数供 ScriptHostAssembler 使用");

        List<string> publicSetters = type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is { IsPublic: true })
            .Select(p => p.Name)
            .ToList();
        Assert.That(publicSetters, Is.Empty, "CapabilitySet 的属性不得有公共 setter");
    }

    [Test]
    public void SolutionFile_ReferencesOnlyExistingPaths()
    {
        string slnx = Path.Combine(RepoRoot, "EasyCon2.slnx");
        Assert.That(File.Exists(slnx), Is.True, slnx);

        List<string> missing = [];
        // Path= 覆盖 <Project>/<File>；Include= 覆盖以 None Include= 形式登记的解决方案项。
        foreach (Match match in Regex.Matches(File.ReadAllText(slnx), "(?:Path|Include)=\"([^\"]+)\""))
        {
            string relative = match.Groups[1].Value.Replace('\\', '/');
            string full = Path.Combine(RepoRoot, relative);
            if (!File.Exists(full) && !Directory.Exists(full))
                missing.Add(relative);
        }

        Assert.That(
            missing,
            Is.Empty,
            "EasyCon2.slnx 引用了不存在的路径（Project Path / File Path / None Include 都必须落在真实文件上）：\n"
                + string.Join("\n", missing)
                + "\n删除这些死条目，或补上被引用的文件。");
    }

    [Test]
    public void ProsePaths_ResolveToExistingFiles()
    {
        Regex backticked = new("`([^`]+)`");
        Regex looksLikeRepoPath = new(
            @"^(src|test|docs|ci|tools|frontend|\.github)/",
            RegexOptions.IgnoreCase);

        List<string> missing = [];
        IEnumerable<string> prose = new[] { "AGENTS.md", "CLAUDE.md", "CONTRIBUTING.md" }
            .Select(name => Path.Combine(RepoRoot, name))
            .Concat(RepoFiles(Path.Combine(RepoRoot, "docs"), "*.md"));

        foreach (string full in prose)
        {
            if (!File.Exists(full))
                continue;
            string name = Path.GetRelativePath(RepoRoot, full).Replace('\\', '/');
            bool strict = StrictProseFiles.Contains(name, StringComparer.Ordinal);

            foreach (Match match in backticked.Matches(File.ReadAllText(full)))
            {
                string token = match.Groups[1].Value.Trim().Replace('\\', '/');
                if (token.Contains('*') || token.Contains('<') || token.Contains(' ') || token.Contains('|'))
                    continue;

                if (!looksLikeRepoPath.IsMatch(token))
                {
                    // 裸文件名（或未登记前缀的相对路径）：只在 AGENTS.md / docs/README.md 上强制，
                    // 且只有带已知扩展名的 token 才算文件（obj/、native/ecs-vm、SaveFrame 之类不查）。
                    if (!strict || !HasKnownFileExtension(token))
                        continue;
                    if (!ResolvesUnderAnyRoot(token))
                        missing.Add($"{name}: {token}（按仓库根、docs/、src/、test/、ci/、.github/ 逐个解析都不存在）");
                    continue;
                }

                string target = Path.Combine(RepoRoot, token.TrimEnd('/'));
                if (!File.Exists(target) && !Directory.Exists(target))
                    missing.Add($"{name}: {token}");
            }
        }

        Assert.That(
            missing,
            Is.Empty,
            "散文引用了仓库中不存在的路径（文档/根指令已腐烂）：\n" + string.Join("\n", missing)
                + "\n修掉引用，或补上文件；带已知扩展名的反引号 token 在 AGENTS.md / docs/README.md 里必须是真实文件。");
    }

    private static bool HasKnownFileExtension(string token)
    {
        if (token.EndsWith('/'))
            return false;
        string fileName = token.Split('/').Last();
        return KnownFileExtensions.Any(ext =>
            fileName.Length > ext.Length
            && fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ResolvesUnderAnyRoot(string token)
    {
        foreach (string root in BareNameRoots)
        {
            string candidate = root.Length == 0
                ? Path.Combine(RepoRoot, token)
                : Path.Combine(RepoRoot, root, token);
            if (File.Exists(candidate))
                return true;
        }
        return false;
    }

    [Test]
    public void CentralPackageVersions_AreReferencedSomewhere()
    {
        string props = Path.Combine(RepoRoot, "Directory.Packages.props");
        HashSet<string> referenced = new(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> buildFiles = RepoFiles(RepoRoot, "*.csproj")
            .Concat(RepoFiles(RepoRoot, "*.props"))
            .Concat(RepoFiles(RepoRoot, "*.targets"));

        foreach (string file in buildFiles)
        {
            foreach (XElement reference in XDocument.Load(file).Descendants("PackageReference"))
            {
                string? id = (string?)reference.Attribute("Include") ?? (string?)reference.Attribute("Update");
                if (id is not null)
                    referenced.Add(id);
            }
        }

        List<string> unused = XDocument.Load(props)
            .Descendants("PackageVersion")
            .Select(e => (string?)e.Attribute("Include"))
            .Where(v => v is not null)
            .Select(v => v!)
            .Where(v => !referenced.Contains(v))
            .ToList();

        Assert.That(unused, Is.Empty, "Directory.Packages.props 中存在无人引用的包版本（删掉它，或补上引用）");
    }

    [Test]
    public void NoDependencyInjectionContainerPackages()
    {
        string[] banned = ["Microsoft.Extensions.DependencyInjection", "Autofac", "DryIoc", "Ninject", "SimpleInjector"];
        List<string> violations = [];

        foreach (string file in RepoFiles(RepoRoot, "*.csproj").Concat(RepoFiles(RepoRoot, "*.props")))
        {
            foreach (XElement element in XDocument.Load(file).Descendants())
            {
                if (element.Name.LocalName is not ("PackageReference" or "PackageVersion"))
                    continue;
                string? id = (string?)element.Attribute("Include");
                if (id is not null && banned.Any(b => id.StartsWith(b, StringComparison.OrdinalIgnoreCase)))
                    violations.Add($"{Path.GetRelativePath(RepoRoot, file)}: {id}");
            }
        }

        Assert.That(violations, Is.Empty, "组合根是显式构造函数传递，不引入 DI 容器");
    }

    [Test]
    public void Hosts_CompileThroughInteractiveProfile()
    {
        string[] roots = ["src/EasyCon2.Avalonia", "src/EasyCon2.CLI", "src/EasyCon.Core"];
        List<string> violations = [];

        foreach (string root in roots)
        {
            foreach (string file in RepoFiles(Path.Combine(RepoRoot, root), "*.cs"))
            {
                string relative = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
                if (relative.Contains("/Hosting/", StringComparison.Ordinal)
                    || relative.Contains("/Script/", StringComparison.Ordinal))
                    continue;

                SyntaxNode tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
                foreach (ObjectCreationExpressionSyntax creation in tree.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
                {
                    if (creation.Type.ToString().EndsWith("CompileOptions", StringComparison.Ordinal))
                    {
                        int line = creation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        violations.Add($"{relative}:{line}: new {creation.Type}");
                    }
                }
            }
        }

        Assert.That(violations, Is.Empty, "宿主只能通过 ScriptCompileProfiles 取得编译选项，不得自行 new CompileOptions");
    }

    [Test]
    public void AvaloniaNamespaces_FollowFolders()
    {
        string avalonia = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia");
        List<string> violations = [];

        foreach (string file in RepoFiles(avalonia, "*.cs"))
        {
            string relativeDir = Path.GetDirectoryName(Path.GetRelativePath(avalonia, file))?.Replace('\\', '/') ?? string.Empty;
            string expected = "EasyCon2.Avalonia" + (relativeDir.Length == 0 ? string.Empty : "." + relativeDir.Replace('/', '.'));
            SyntaxNode root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();

            foreach (BaseNamespaceDeclarationSyntax ns in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
            {
                if (ns.Name.ToString() != expected)
                    violations.Add($"{Path.GetRelativePath(RepoRoot, file)}: {ns.Name} ≠ {expected}");
            }
        }

        Assert.That(violations, Is.Empty, "命名空间必须与目录一致（EasyCon2.Avalonia.<Feature>）");
    }

    [Test]
    public void NoHostSuppliedVisionFlags()
    {
        Assembly ai = typeof(EasyCon.Core.LLM.Agent.Tools.IAiTool).Assembly;
        Type orchestrator = ai.GetType("EasyCon.Core.LLM.Agent.AgentOrchestrator")!;
        Type toolContract = typeof(EasyCon.Core.LLM.Agent.Tools.IAiTool);
        Assert.That(orchestrator, Is.Not.Null);
        Assert.That(toolContract, Is.Not.Null);

        List<Type> targets = [orchestrator];
        targets.AddRange(ai.GetTypes().Where(t => t.IsClass && toolContract.IsAssignableFrom(t)));

        List<string> violations = [];
        foreach (Type type in targets)
        {
            IEnumerable<MethodBase> members = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .Concat<MethodBase>(type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));

            foreach (MethodBase member in members)
            {
                foreach (ParameterInfo parameter in member.GetParameters())
                {
                    if (parameter.ParameterType == typeof(bool)
                        && parameter.Name is not null
                        && parameter.Name.Contains("vision", StringComparison.OrdinalIgnoreCase))
                    {
                        violations.Add($"{type.Name}.{member.Name}({parameter.Name})");
                    }
                }
            }
        }

        Assert.That(violations, Is.Empty, "视觉能力由 IAiTool 元数据 + provider/model 解析，不得由宿主传布尔标志");
    }

    [Test]
    public void DocsIndex_LinksEveryTopLevelDoc()
    {
        string docs = Path.Combine(RepoRoot, "docs");
        string index = File.ReadAllText(Path.Combine(docs, "README.md"));

        List<string> missing = Directory
            .EnumerateFiles(docs, "*.md", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null && name != "README.md")
            .Where(name => !index.Contains($"({name})", StringComparison.Ordinal))
            .Select(name => name!)
            .ToList();

        Assert.That(missing, Is.Empty, "docs/README.md 必须索引 docs/ 下每一份顶层文档");
    }

    [Test]
    public void MarkdownLinks_ResolveToExistingFiles()
    {
        Regex link = new(@"\]\(([^)\s]+)\)");
        List<string> violations = [];

        IEnumerable<string> markdown = RepoFiles(Path.Combine(RepoRoot, "docs"), "*.md")
            .Concat(new[] { Path.Combine(RepoRoot, "README.md"), Path.Combine(RepoRoot, "AGENTS.md"), Path.Combine(RepoRoot, "CONTRIBUTING.md") });

        foreach (string file in markdown)
        {
            string directory = Path.GetDirectoryName(file)!;
            foreach (Match match in link.Matches(File.ReadAllText(file)))
            {
                string target = match.Groups[1].Value;
                if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith('#'))
                    continue;

                string withoutAnchor = target.Split('#')[0];
                if (withoutAnchor.Length == 0)
                    continue;

                string resolved = Path.GetFullPath(Path.Combine(directory, withoutAnchor));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                    violations.Add($"{Path.GetRelativePath(RepoRoot, file)}: {target}");
            }
        }

        Assert.That(violations, Is.Empty, "markdown 中的相对链接指向不存在的文件");
    }

    private static List<string> ReadProjectReferences(string csproj)
    {
        return XDocument.Load(csproj)
            .Descendants("ProjectReference")
            .Select(e => (string?)e.Attribute("Include"))
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v => Path.GetFileNameWithoutExtension(v!.Replace('\\', '/')))
            .ToList();
    }

    [Test]
    public void CoreAssembly_DoesNotReferenceGuiAssembly()
    {
        Assembly core = typeof(EasyCon.Core.Script.IScriptEngine).Assembly;

        List<string> referenced = core
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(n => n.Equals(GuiAssemblyName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.That(
            referenced,
            Is.Empty,
            $"EasyCon.Core 的程序集引用里出现了 {GuiAssemblyName}：Core 是组合根，GUI 只能单向依赖它。");

        Assembly? gui = TryLoadGuiAssembly();
        if (gui is null)
        {
            WarnLoudly($"{nameof(CoreAssembly_DoesNotReferenceGuiAssembly)}：{GuiAssemblyName} 在本测试宿主中不可加载，"
                + "成员级类型扫描被跳过（程序集引用级断言仍然生效，已足以证明不存在引用）。");
            return;
        }

        List<string> violations = [];
        foreach (Type type in SafeGetTypes(core))
        {
            foreach (Type used in ReferencedTypes(type))
            {
                if (string.Equals(used.Assembly.GetName().Name, GuiAssemblyName, StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{type.FullName} → {used.FullName}");
            }
        }

        Assert.That(
            violations,
            Is.Empty,
            $"EasyCon.Core 的成员签名里出现了 {GuiAssemblyName} 的类型：\n" + string.Join("\n", violations));
    }

    [Test]
    public void AiToolConstructors_DependOnlyOnAllowedVocabulary()
    {
        Assembly core = typeof(EasyCon.Core.LLM.Agent.Tools.IAiTool).Assembly;
        Type contract = typeof(EasyCon.Core.LLM.Agent.Tools.IAiTool);
        Assert.That(contract, Is.Not.Null, "找不到 IAiTool 契约（EasyCon.Core.LLM.Agent.Tools.IAiTool）");

        List<Assembly> scopes = [core];
        Assembly? gui = TryLoadGuiAssembly();
        if (gui is null)
            WarnLoudly($"{nameof(AiToolConstructors_DependOnlyOnAllowedVocabulary)}：{GuiAssemblyName} 不可加载，"
                + "GUI 侧 IAiTool 实现未被检查；只有 Core 侧被强制。");
        else
            scopes.Add(gui);

        List<string> vocabulary = [];
        List<string> facade = [];
        int inspected = 0;
        foreach (Assembly assembly in scopes)
        {
            bool isCore = assembly == core;
            foreach (Type tool in SafeGetTypes(assembly).Where(t => t.IsClass && !t.IsAbstract && contract.IsAssignableFrom(t)))
            {
                inspected++;
                foreach (ConstructorInfo ctor in tool.GetConstructors())
                {
                    foreach (ParameterInfo parameter in ctor.GetParameters())
                    {
                        // 规则一（任何程序集）：工具不得依赖 IToolCallService 组合视图，只能依赖窄端口。
                        if (parameter.ParameterType.FullName == ToolCallServiceFacade)
                            facade.Add($"{assembly.GetName().Name}: {tool.Name}({parameter.ParameterType.Name} {parameter.Name})");

                        // 规则二（仅 Core 程序集）：构造函数只能用 Core 词汇表。
                        // GUI 侧工具允许依赖窄 GUI 端口（EasyCon2.Avalonia.Mcp.* 等），见 AGENTS.md 的判断条目。
                        if (isCore && !IsAllowedToolVocabulary(parameter.ParameterType))
                            vocabulary.Add($"{assembly.GetName().Name}: {tool.Name}({parameter.ParameterType.FullName} {parameter.Name})");
                    }
                }
            }
        }

        Assert.That(inspected, Is.GreaterThan(0), "没有找到任何 IAiTool 实现，检查的反射入口已经腐烂");
        Assert.That(
            facade,
            Is.Empty,
            "工具构造函数依赖了 IToolCallService 组合视图（应改依赖窄端口）：\n" + string.Join("\n", facade));
        Assert.That(
            vocabulary,
            Is.Empty,
            "Core 程序集的 IAiTool 构造函数依赖了 Core 词汇表之外的类型（只能依赖基元/枚举/string/object/委托、"
                + "EasyCon.Core.* 类型，或 EasyCon.Core.LLM.Agent.Tools 里的接口）：\n"
                + string.Join("\n", vocabulary));
    }

    private static bool IsAllowedToolVocabulary(Type type)
    {
        if (type.IsByRef)
            type = type.GetElementType()!;
        type = Nullable.GetUnderlyingType(type) ?? type;

        return type.IsPrimitive
            || type.IsEnum
            || type == typeof(string)
            || type == typeof(object)
            || typeof(Delegate).IsAssignableFrom(type)
            || (type.Namespace?.StartsWith("EasyCon.Core", StringComparison.Ordinal) ?? false)
            || (type.IsInterface && type.Namespace == "EasyCon.Core.LLM.Agent.Tools");
    }

    private static IEnumerable<Type> ReferencedTypes(Type type)
    {
        if (type.BaseType is not null)
            yield return type.BaseType;

        foreach (Type contract in type.GetInterfaces())
            yield return contract;

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (FieldInfo field in type.GetFields(flags))
            yield return field.FieldType;

        foreach (PropertyInfo property in type.GetProperties(flags))
            yield return property.PropertyType;

        foreach (MethodBase method in type.GetMethods(flags).Concat<MethodBase>(type.GetConstructors(flags)))
        {
            if (method is MethodInfo info)
                yield return info.ReturnType;
            foreach (ParameterInfo parameter in method.GetParameters())
                yield return parameter.ParameterType;
        }
    }

    private static Type[] SafeGetTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).ToArray()!;
        }
    }

    /// <summary>测试宿主里没有引用 GUI 工程：按名字加载失败时，退到 GUI 的构建产物目录。</summary>
    private static Assembly? TryLoadGuiAssembly()
    {
        try
        {
            return Assembly.Load(GuiAssemblyName);
        }
        catch (Exception)
        {
            // 落到磁盘探测
        }

        string binRoot = Path.Combine(RepoRoot, "src", GuiAssemblyName, "bin");
        if (!Directory.Exists(binRoot))
            return null;

        string? dll = Directory
            .EnumerateFiles(binRoot, $"{GuiAssemblyName}.dll", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (dll is null)
            return null;

        try
        {
            ProbingLoadContext context = new(Path.GetDirectoryName(dll)!, TestContext.CurrentContext.TestDirectory);
            return context.LoadFromAssemblyPath(dll);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>跳过的检查必须留下痕迹：写进度、写 stderr，并在 EASYCON_REQUIRE_GUI_ASSEMBLY=1 时直接失败。</summary>
    private static void WarnLoudly(string message)
    {
        TestContext.Progress.WriteLine("[RepoContractTests] " + message);
        Console.Error.WriteLine("[RepoContractTests] " + message);
        if (Environment.GetEnvironmentVariable("EASYCON_REQUIRE_GUI_ASSEMBLY") == "1")
            Assert.Fail("[RepoContractTests] " + message);
    }

    /// <summary>只把 GUI 独有的依赖（Avalonia 等）从 GUI 输出目录加载；已在默认上下文里的程序集复用同一实例，
    /// 以免 EasyCon.Core 被加载两次导致 IAiTool 类型身份分裂。</summary>
    private sealed class ProbingLoadContext(params string[] probeDirectories) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            Assembly? loaded = Default.Assemblies
                .FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
            if (loaded is not null)
                return loaded;

            foreach (string directory in probeDirectories)
            {
                string candidate = Path.Combine(directory, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                    return LoadFromAssemblyPath(candidate);
            }

            return null;
        }
    }

    [Test]
    public void FrameWritingTests_AreOptIn()
    {
        string root = Path.Combine(RepoRoot, "test", "EasyCon2.Avalonia.UiTests");
        Assert.That(Directory.Exists(root), Is.True, root);

        // CI 按名字重新启用的例外（.github/workflows/ci.yml 与 ci-dev.yml 的 --filter）。
        string[] allowedExact = ["MainWindowSaveTests.CtrlS_SavesLatestEditorTextFromTheFocusedEditor"];
        string[] allowedPrefixes = ["MainWindowSaveTests.ConnectionPanels_Render"];

        List<string> violations = [];

        foreach (string file in RepoFiles(root, "*.cs"))
        {
            SyntaxNode tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            string relative = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');

            // 调用图按文件隔离：同名辅助方法（CreateWindow/WithEditor…）跨文件不代表同一条存帧路径。
            Dictionary<string, (bool Direct, HashSet<string> Calls)> methods = new(StringComparer.Ordinal);
            List<(MethodDeclarationSyntax Method, string Qualified)> tests = [];

            foreach (MethodDeclarationSyntax method in tree.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                string name = method.Identifier.ValueText;
                List<InvocationExpressionSyntax> invocations = method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();

                bool direct = invocations.Any(IsFrameWriteCall);
                HashSet<string> calls = invocations
                    .Select(CalledName)
                    .Where(n => n is not null)
                    .Select(n => n!)
                    .ToHashSet(StringComparer.Ordinal);

                if (methods.TryGetValue(name, out (bool Direct, HashSet<string> Calls) existing))
                {
                    direct |= existing.Direct;
                    calls.UnionWith(existing.Calls);
                }
                methods[name] = (direct, calls);

                if (IsTestMethod(method))
                    tests.Add((method, $"{DeclaringTypeName(method)}.{name}"));
            }

            // 传播：调用了同文件内存帧辅助方法的测试同样算「存帧测试」。
            Dictionary<string, bool> writes = new(StringComparer.Ordinal);
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach ((string name, (bool direct, HashSet<string> calls)) in methods)
                {
                    bool value = direct || calls.Any(c => writes.TryGetValue(c, out bool v) && v);
                    if (value && !writes.ContainsKey(name))
                    {
                        writes[name] = true;
                        changed = true;
                    }
                }
            }

            foreach ((MethodDeclarationSyntax method, string qualified) in tests)
            {
                if (!writes.TryGetValue(method.Identifier.ValueText, out bool writesFrame) || !writesFrame)
                    continue;
                if (allowedExact.Contains(qualified, StringComparer.Ordinal)
                    || allowedPrefixes.Any(prefix => qualified.StartsWith(prefix, StringComparison.Ordinal)))
                    continue;

                int line = method.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                if (!HasAttribute(method, "Explicit"))
                    violations.Add($"{relative}:{line}: {qualified} 把渲染帧写盘（SaveFrame/SaveTo/Save）但没有 [Explicit]");
                else if (!HasCategory(method, "Manual"))
                    violations.Add($"{relative}:{line}: {qualified} 把渲染帧写盘（SaveFrame/SaveTo/Save）但没有 [Category(\"Manual\")]");
            }
        }

        Assert.That(
            violations,
            Is.Empty,
            "把渲染帧写盘的测试必须默认不跑（[Explicit] + [Category(\"Manual\")]），只有 CI 按名字启用的才能进白名单：\n"
                + string.Join("\n", violations)
                + "\n（只抓帧做像素/尺寸断言、不写盘的测试不受此约束；宿主崩溃路径 WriteableBitmap.Save 另有 Tests_AvoidHostCrashingApis 拦截。）");
    }

    /// <summary>存帧调用：SaveFrame 辅助方法、SkiaSharp 的 SaveTo、以及落在帧对象上的 .Save()。
    /// 只抓帧（CaptureRenderedFrame）用于像素/尺寸断言不算写盘。</summary>
    private static bool IsFrameWriteCall(InvocationExpressionSyntax invocation)
    {
        string? name = CalledName(invocation);
        if (name is "SaveFrame" or "SaveTo")
            return true;

        return name == "Save"
            && invocation.Expression is MemberAccessExpressionSyntax member
            && (member.Expression.ToString().Contains("frame", StringComparison.OrdinalIgnoreCase)
                || member.Expression.ToString().Contains("WriteableBitmap", StringComparison.Ordinal));
    }

    private static string? CalledName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool IsTestMethod(MethodDeclarationSyntax method) =>
        AttributeNames(method).Any(name => name is "Test" or "TestCase" or "TestCaseSource");

    private static IEnumerable<string> AttributeNames(MethodDeclarationSyntax method) =>
        method.AttributeLists
            .SelectMany(list => list.Attributes)
            .Select(attribute => attribute.Name.ToString().Split('.').Last());

    private static bool HasAttribute(MethodDeclarationSyntax method, string name) =>
        AttributeNames(method).Contains(name, StringComparer.Ordinal);

    private static bool HasCategory(MethodDeclarationSyntax method, string category) =>
        method.AttributeLists
            .SelectMany(list => list.Attributes)
            .Where(attribute => attribute.Name.ToString().Split('.').Last() == "Category" && attribute.ArgumentList is not null)
            .SelectMany(attribute => attribute.ArgumentList!.Arguments)
            .Any(argument => argument.ToString().Trim('"') == category);

    private static string DeclaringTypeName(SyntaxNode node) =>
        node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? string.Empty;
}