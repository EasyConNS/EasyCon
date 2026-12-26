#nullable enable
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace EasyCon.Tests.Architecture;

/// <summary>
/// 文档断言契约：把「曾经写错、且会再次写错」的结构性事实变成可执行检查。
/// 这些检查取代了已删除的 src/*/README.md 里关于目录、类型与资源文件的描述：
/// 散文可以漂移，测试不会。
/// </summary>
[TestFixture]
public class DocClaimContractTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EasyCon2.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "从测试输出目录向上找不到 EasyCon2.slnx");
        return dir!.FullName;
    }

    private static bool IsBuildArtifact(string path)
    {
        return path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
            || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
            || path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}");
    }

    private static string[] FilesUnder(string relativeRoot, string pattern)
    {
        string root = Path.Combine(RepoRoot, relativeRoot);
        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).Where(p => !IsBuildArtifact(p)).ToArray()
            : [];
    }

    private static string Relative(string path)
    {
        return Path.GetRelativePath(RepoRoot, path);
    }

    [Test]
    public void Layout_HasNoDeadDirectoriesClaimedByOldDocs()
    {
        // 旧 README 声称存在、实际不存在的目录：一旦出现，说明文档或代码又漂移了
        string[] forbidden =
        [
            Path.Combine("src", "EasyCon2.Avalonia", "Views"),
            Path.Combine("src", "EasyCon2.Avalonia", "ViewModels"),
            Path.Combine("src", "EasyCon.Script", "Assembly"),
        ];

        List<string> present = forbidden.Where(rel => Directory.Exists(Path.Combine(RepoRoot, rel))).ToList();
        Assert.That(present, Is.Empty,
            "GUI 是 feature-first 布局（无 Views/ViewModels），Script 没有 Assembly 子系统；出现的目录："
            + string.Join(", ", present));
    }

    [Test]
    public void Layout_HasNoDeadTypesClaimedByOldDocs()
    {
        // ViewLocator：已删除的约定式视图解析；Assembler：Script 里不存在的装配器；OCRDetect：Capture 里不存在的识别器
        string[] forbidden = ["ViewLocator", "Assembler", "OCRDetect"];
        List<string> hits = [];

        foreach (string file in FilesUnder("src", "*.cs"))
        {
            string text = File.ReadAllText(file);
            foreach (string name in forbidden)
            {
                if (Regex.IsMatch(text, $@"\b(class|record|struct|interface)\s+{name}\b"))
                    hits.Add($"{name} @ {Relative(file)}");
            }
        }

        Assert.That(hits, Is.Empty, "出现了旧文档声称存在、但已被删除的类型：\n" + string.Join("\n", hits));
    }

    [Test]
    public void Capture_HasNoIlxContainer()
    {
        // 标签容器是 JSON（<name>.IL），旧 README 声称的 .ILX 二进制格式从未存在
        string[] ilx = Directory
            .EnumerateFiles(RepoRoot, "*.ILX", SearchOption.AllDirectories)
            .Where(p => !IsBuildArtifact(p))
            .ToArray();

        Assert.That(ilx, Is.Empty, "仓库里不应出现 .ILX 文件：" + string.Join(", ", ilx.Select(Relative)));
    }

    [Test]
    public void P0LegacyImage_MatchesDocumentedPin()
    {
        string path = Path.Combine(RepoRoot, "test", "EasyCon.Tests", "Bytecode", "native", "p0-legacy.ecx");
        Assert.That(File.Exists(path), Is.True, "p0-legacy.ecx 缺失：native/README.md 记录的 ABI 验收样本被删了");

        byte[] bytes = File.ReadAllBytes(path);
        Assert.That(bytes.Length, Is.EqualTo(134), "p0-legacy.ecx 长度变了：它锁定的是 12 槽 + 宽常量布局");

        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.That(sha, Is.EqualTo("681429131EB83F03762413542F2C5B8BC113AA681365C3D4614AB693E0654089"),
            "p0-legacy.ecx 内容变了：native/README.md 里记录的 SHA-256 与文件不一致");
    }

    [Test]
    public void EmbeddedStringResources_HaveConsumers()
    {
        string[] resources = ["Resources/Amiibo/Amiibo.json", "Resources/Docs/scriptdoc.txt"];
        string[] consumers = FilesUnder("src/EasyCon2.Avalonia", "*.cs").ToArray();
        string consumerText = string.Join("\n", consumers.Select(File.ReadAllText));

        List<string> orphans = [];
        foreach (string resource in resources)
        {
            string full = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia", resource);
            if (!File.Exists(full))
                orphans.Add(resource);
            string name = resource.Replace('/', '.').Replace('\\', '.');
            if (!consumerText.Contains($"EasyCon2.Avalonia.{name}", StringComparison.Ordinal))
                orphans.Add(resource + "（无消费点）");
        }

        Assert.That(orphans, Is.Empty,
            "以下 UI 内嵌资源缺失或没有任何消费者：" + string.Join(", ", orphans));
    }

    [Test]
    public void FunctionsHandbook_DocumentsEveryBuiltin()
    {
        string doc = Path.Combine(RepoRoot, "docs", "Functions.md");
        Assert.That(File.Exists(doc), Is.True, "找不到 docs/Functions.md");

        string text = File.ReadAllText(doc);
        string[] headings = Regex.Matches(text, @"^###\s+(.+)$", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToArray();

        List<string> missing = [];
        foreach (string name in BuiltinNames())
        {
            string prefix = EasyCon.Script.Binding.BuiltinFunctions.AcceptsBareText(name) ? $"{name} " : $"{name}(";
            if (!headings.Any(h => h.Contains(prefix, StringComparison.Ordinal)))
                missing.Add(name);
        }

        Assert.That(missing, Is.Empty,
            "docs/Functions.md 缺少以下内置函数的章节（新增内置函数必须同步手册）：" + string.Join(", ", missing));
    }

    private static IEnumerable<string> BuiltinNames()
    {
        // 事实源是代码里的 FunctionSymbol，而不是文档或另一份清单
        return typeof(EasyCon.Script.Binding.BuiltinFunctions)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType.Name == "FunctionSymbol")
            .Select(f => f.GetValue(null))
            .OfType<EasyCon.Script.Symbols.FunctionSymbol>()
            .Select(s => s.Name)
            .Where(n => !n.StartsWith("__", StringComparison.Ordinal))
            .Distinct()
            .OrderBy(n => n, StringComparer.Ordinal);
    }

    [Test]
    public void InAppScriptHelp_PointsAtTheLanguageReference()
    {
        string path = Path.Combine(RepoRoot, "src", "EasyCon2.Avalonia", "Resources", "Docs", "scriptdoc.txt");
        Assert.That(File.Exists(path), Is.True, "找不到应用内脚本帮助 scriptdoc.txt");

        string text = File.ReadAllText(path);
        Assert.That(text, Does.Contain("docs/Script.md"), "应用内脚本帮助必须指向权威语法文档");
        Assert.That(text, Does.Contain("docs/Functions.md"), "应用内脚本帮助必须指向内置函数手册");

        // 已知的错误断言：改回去就会重新误导脚本作者
        Assert.That(text, Does.Contain("PRINT RAND() 输出原文 RAND()"), "输出语句只对变量和常量段取值");
        Assert.That(text, Does.Not.Contain("变量取值范围为-2147483648"),
            "变量是有类型的（$名:类型），不是只有 32 位整数");
    }
}