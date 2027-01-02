using EasyCon.Core.Script;
using EasyCon.Script;

namespace EasyCon.Tests.Bytecode;

/// <summary>
/// 使用仓库 examples 下的真实脚本验证 SCS（10B ECX）导出：光速过帧可导出且不含标题头、摇杆/按键编码正确；
/// 违反三条硬限制（函数参数/返回值、非全局变量、识图 OCR）的示例脚本给出明确诊断。
/// </summary>
[TestFixture]
public class EcxExamplesCompileTests
{
    static string FindRepoRoot()
    {
        string? dir = TestContext.CurrentContext.TestDirectory;
        for (int i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "examples", "光速过帧v1.4精准版.txt")))
                return dir;
        }
        throw new DirectoryNotFoundException("未找到包含 examples/光速过帧v1.4精准版.txt 的仓库根目录");
    }

    static (uint Type, uint Cmd, uint Left, uint Right) ReadIns(byte[] image, int index)
    {
        int off = index * 10;
        return (
            image[off],
            image[off + 1],
            (uint)(image[off + 2] << 24 | image[off + 3] << 16 | image[off + 4] << 8 | image[off + 5]),
            (uint)(image[off + 6] << 24 | image[off + 7] << 16 | image[off + 8] << 8 | image[off + 9]));
    }

    static bool IsTitleInstruction((uint Type, uint Cmd, uint Left, uint Right) ins) =>
        ins.Type == 3 && (ins.Cmd == 59 || ins.Cmd == 60);

    [Test]
    public void Example_SpeedFrameCompiles_WithoutTitleAndDistinctStickDirections()
    {
        string repo = FindRepoRoot();
        string path = Path.Combine(repo, "examples", "光速过帧v1.4精准版.txt");
        string source = File.ReadAllText(path);
        EcxBytecodeExportResult result = EcxBytecodeExportService.Export(
            source, path, null, new EcxBytecodeExportOptions { Title = "光速过帧v1.4精准版" });

        Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        byte[] image = result.Bytes!;
        Assert.That(image.Length % 10, Is.Zero);

        // 即使传入 Title 也强制不生成标题段（START_TITLE / WORD 记录），且不生成数值选项配置（cmd=62/63）
        for (int k = 0; k * 10 < image.Length; k++)
        {
            var ins = ReadIns(image, k);
            Assert.That(IsTitleInstruction(ins), Is.False, $"第 {k} 条指令不得是标题段记录");
            Assert.That(ins.Cmd, Is.Not.EqualTo(62).And.Not.EqualTo(63));
        }
        Assert.That(ReadIns(image, 0).Cmd, Is.Not.EqualTo(60));

        // 摇杆保持（type=1, cmd=65/66）应出现左 (0,2048)、上 (2048,0)、右 (4095,2048) 等不同坐标，不再全部退化为同一方向
        var stickTargets = new HashSet<(uint Right, uint X, uint Y)>();
        for (int k = 0; k * 10 < image.Length; k++)
        {
            var ins = ReadIns(image, k);
            if (ins.Type == 1 && (ins.Cmd == 65 || ins.Cmd == 66))
                stickTargets.Add((ins.Cmd, ins.Left, ins.Right));
        }
        Assert.That(stickTargets, Does.Contain((65u, 0u, 2048u)));
        Assert.That(stickTargets, Does.Contain((65u, 2048u, 0u)));
        Assert.That(stickTargets, Does.Contain((65u, 4095u, 2048u)));

        // 不传 Title 时字节流与传入 Title 完全一致，同样不存在标题段
        EcxBytecodeExportResult noTitle = EcxBytecodeExportService.Export(source, path);
        Assert.That(noTitle.Success, Is.True);
        Assert.That(noTitle.Bytes, Is.EqualTo(image));
        Assert.That(Enumerable.Range(0, noTitle.Bytes!.Length / 10).Select(i => ReadIns(noTitle.Bytes, i)).Any(IsTitleInstruction), Is.False);
    }

    [Test]
    public void Example_SticksWithDuration_PressWaitReleaseSequence()
    {
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export("LS UP, 200\nRS RIGHT, 100\nLS RESET\n");
        Assert.That(r.Success, Is.True, string.Join("; ", r.Diagnostics.Select(d => d.Message)));
        byte[] image = r.Bytes!;
        Assert.That(ReadIns(image, 0), Is.EqualTo(((uint)1, (uint)65, (uint)2048, (uint)0)));
        Assert.That(ReadIns(image, 1), Is.EqualTo(((uint)0, (uint)0, (uint)200, (uint)0)));
        Assert.That(ReadIns(image, 2), Is.EqualTo(((uint)2, (uint)65, (uint)2048, (uint)2048)));
        Assert.That(ReadIns(image, 3), Is.EqualTo(((uint)1, (uint)66, (uint)4095, (uint)2048)));
    }

    [Test]
    public void Example_BdspSpeedFrame_ExportsAfterGlobalFix()
    {
        // BDSP 示例的 $5 已提升为全局变量（顶层 $5 = 0），不再违反 ECX 全全局变量限制
        string repo = FindRepoRoot();
        string bdspPath = Path.Combine(repo, "examples", "BDSP图鉴过帧v2.1光速过帧版.txt");
        EcxBytecodeExportResult bdsp = EcxBytecodeExportService.Export(File.ReadAllText(bdspPath), bdspPath);
        Assert.That(bdsp.Success, Is.True, string.Join("; ", bdsp.Diagnostics.Select(d => d.Message)));
        Assert.That(bdsp.Bytes!.Length % 10, Is.Zero);
    }

    [Test]
    public void Example_LimitViolations_ReportClearDiagnostics()
    {
        // 函数内局部变量违反 ECX 限制（BDSP 示例修复前的构造，内联保留作诊断契约）
        const string localViolation = "FUNC GUO\n    $5 = 3\nENDFUNC\nCALL GUO\n";
        EcxBytecodeExportResult bdsp = EcxBytecodeExportService.Export(localViolation, "local-violation.ecs");
        Assert.That(bdsp.Success, Is.False);
        List<string> bdspErrors = bdsp.Diagnostics.Where(d => d.IsError).Select(d => d.Message).ToList();
        Assert.That(bdspErrors, Has.Count.EqualTo(1));
        Assert.That(bdspErrors[0], Does.Contain("$5").And.Contain("局部变量"));

        string repo = FindRepoRoot();

        string ocrPath = Path.Combine(repo, "examples", "ppocr-det-find.ecs");
        EcxBytecodeExportResult ocr = EcxBytecodeExportService.Export(File.ReadAllText(ocrPath), ocrPath);
        Assert.That(ocr.Success, Is.False);
        Assert.That(ocr.Diagnostics.Where(d => d.IsError), Has.Some.Matches<Diagnostic>(d => d.Message.Contains("识图") || d.Message.Contains("OCR")));
        Assert.That(ocr.Diagnostics.Where(d => d.IsError), Has.None.Matches<Diagnostic>(d => d.Message.Contains("找不到调用函数")));
    }
}