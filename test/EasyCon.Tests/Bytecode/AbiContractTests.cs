using EasyCon.Core.Script;
using EasyCon.Script;
using EasyCon.Script.Bytecode;
using EasyCon.Tests.Support;

namespace EasyCon.Tests.Bytecode;

/// <summary>
/// ABI 一致性契约（docs/VM2.md §9.1）：
/// 1. syscall 编号稳定（发布即 ABI，只追加不回收——锁定常量值）；
/// 2. L2 全集编号化：内建不进原生名表，名表仅承载 L3（采集洞 "__xxx__" / FFI "库!导出名"）；
/// 3. 特征需求掩码：FILE/FFI/CAPTURE/IL 链接期计算，写入镜像头 feats u16（S-21 元信息）；
/// 4. C VM 能力缺失双态：缺省 = S-21 缺省值表降级（feats 不拒载）；--strict-caps = 恢复响亮
///    （IL → ECS_ERR_IL，其余缺位 → ECS_ERR_FEAT）。
/// </summary>
[TestFixture]
public class AbiContractTests
{
    string _dir = null!;
    string _vmBinary = null!;
    string _workDir = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"EcsAbi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _workDir = Path.Combine(_dir, "vm");
        Directory.CreateDirectory(_workDir);
        _vmBinary = CvmRunner.EnsureBuilt(_workDir);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    [Test]
    public void Syscall_Numbering_IsStableAbi()
    {
        // 编号发布即 ABI：本测试锁定常量值，任何变更必须是有意为之的 ABI 破坏
        Assert.Multiple(() =>
        {
            Assert.That(EcsSyscall.Print, Is.EqualTo(1));
            Assert.That(EcsSyscall.Alert, Is.EqualTo(2));
            Assert.That(EcsSyscall.Rand, Is.EqualTo(3));
            Assert.That(EcsSyscall.Time, Is.EqualTo(4));
            Assert.That(EcsSyscall.Beep, Is.EqualTo(5));
            Assert.That(EcsSyscall.Amiibo, Is.EqualTo(6));
            Assert.That(EcsSyscall.FWrite, Is.EqualTo(7));
            Assert.That(EcsSyscall.FRead, Is.EqualTo(8));
            Assert.That(EcsSyscall.FOpen, Is.EqualTo(9));
            Assert.That(EcsSyscall.FClose, Is.EqualTo(10));
            Assert.That(EcsSyscall.FEof, Is.EqualTo(11));
            Assert.That(EcsSyscall.FileExists, Is.EqualTo(12));
            Assert.That(EcsSyscall.Arg, Is.EqualTo(13));
            Assert.That(EcsSyscall.Env, Is.EqualTo(14));
            Assert.That(EcsSyscall.App, Is.EqualTo(15));
            Assert.That(EcsSyscall.OcrConf, Is.EqualTo(16));
            Assert.That(EcsSyscall.Reboot, Is.EqualTo(17));
        });
    }

    [Test]
    public void Rand_DefaultAndZero_UseHostOnlyForPositiveBounds()
    {
        EcxImage image = EcxExportService.Export("$a = RAND()\n$b = RAND(0)\nPRINT $a\nPRINT $b\n", null).Compilation.Image!;
        EcxHost host = EcsTestHost.CreateRecording();
        List<int> bounds = [];
        host.Rand = max =>
        {
            bounds.Add(max);
            return max - 1;
        };
        Assert.That(EcxInterpreter.Run(image, host), Is.Zero);
        Assert.That(bounds, Is.EqualTo(new[] { 100 }), EcxDisassembler.Disassemble(image));
        Assert.That(host.Lines, Is.EqualTo(new[] { "99", "0" }));
    }

    [Test]
    public void FeatureMask_File_Ffi_Il()
    {
        // 文件族 → FILE；extern → FFI；图像标签 → IL（NeedIL 投影）。
        // 各脚本分放独立子目录（R1 同目录互见会互相拉进依赖图，污染特征位断言）
        var fileScript = Path.Combine(_dir, "file", "script.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(fileScript)!);
        File.WriteAllText(fileScript, "FWRITE 1, \"x\"\n");
        var fileImage = Compilation.CompileFile(fileScript, new CompileOptions { UseDiskCache = false }).Image!;
        Assert.That(fileImage.Features & EcsImageFeatures.File, Is.Not.Zero, "FWRITE → FILE");
        Assert.That(fileImage.Features & (EcsImageFeatures.Ffi | EcsImageFeatures.Capture | EcsImageFeatures.Il),
            Is.Zero, "无 FFI/采集洞/IL");

        var ffiScript = Path.Combine(_dir, "ffi", "script.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(ffiScript)!);
        File.WriteAllText(ffiScript, "EXTERN FUNC Sleep($ms:INT) FROM \"kernel32.dll\"\nSleep 1\n");
        var ffiImage = Compilation.CompileFile(ffiScript, new CompileOptions { UseDiskCache = false }).Image!;
        Assert.That(ffiImage.Features & EcsImageFeatures.Ffi, Is.Not.Zero, "EXTERN → FFI");
        Assert.That(ffiImage.Natives.Select(n => n.Name), Does.Contain("kernel32.dll!Sleep"),
            "FFI 按名进名表（L3）");

        // S-13（v2.3）：语言 AMIIBO n → CallN AMIIBO(#6)，槽位选择 0–19 宿主判越界静默
        var amiiboScript = Path.Combine(_dir, "amiibo", "script.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(amiiboScript)!);
        File.WriteAllText(amiiboScript, "AMIIBO 3\n");
        var amiiboImage = Compilation.CompileFile(amiiboScript, new CompileOptions { UseDiskCache = false }).Image!;
        var amiiboIns = amiiboImage.Functions.SelectMany(f => f.Instructions).Single(i => i.Op == EcsOpcode.CallN);
        Assert.That(amiiboIns.Ext, Is.EqualTo(EcsSyscall.CallFlag | (uint)EcsSyscall.Amiibo),
            "AMIIBO 语句 CallN 目标 = AMIIBO(#6)");

        var imgScript = Path.Combine(_dir, "img", "script.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(imgScript)!);
        File.WriteAllText(imgScript, "$v = @enemy\nPRINT $v\n");
        var r = Compilation.CompileFile(imgScript, new CompileOptions
        {
            UseDiskCache = false,
            ExtVars = System.Collections.Immutable.ImmutableHashSet.Create("enemy"),
        });
        Assert.That(r.Image!.Features & EcsImageFeatures.Il, Is.Not.Zero, "图像标签 → IL");
    }

    [Test]
    public void Cvm_FfiImage_RefusesWithoutHost_LoudUnderBothModes()
    {
        // 新契约（docs/VM2.md §6.3）：C/MCU 无名表降级、也无 FFI——FFI 调用在缺省宿主
        // （native=NULL）下非 strict 也在运行期响亮 ECS_ERR_NOSUCHNATIVE(10)；
        // --strict-caps → 加载期 ECS_ERR_FEAT(14) 拒跑。桌面 FFI 降级是 C# 侧专属。
        if (_vmBinary == null)
            Assert.Ignore("无 cc 编译器，跳过 C VM 侧");
        var ffiScript = Path.Combine(_dir, "ffi2", "script.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(ffiScript)!);
        File.WriteAllText(ffiScript, "EXTERN FUNC Sleep($ms:INT) FROM \"kernel32.dll\"\nSleep 1\nPRINT \"done\"\n");
        var image = Compilation.CompileFile(ffiScript, new CompileOptions { UseDiskCache = false }).Image!;

        var (exitCode, stdout, stderr) = CvmRunner.Run(_vmBinary, EcsContainer.WriteImage(image), "abi-ffi", _workDir);
        Assert.That(exitCode, Is.EqualTo(10), $"native 缺失应响亮失败；stderr={stderr}");
        Assert.That(CvmRunner.SplitLines(stdout), Is.Empty, "首条语句即 FFI 调用，无输出");

        var (strictExit, _, strictErr) = CvmRunner.Run(_vmBinary, EcsContainer.WriteImage(image), "abi-ffi-strict", _workDir,
            extraArgs: "--strict-caps");
        Assert.That(strictExit, Is.EqualTo(14), $"strict_caps 应恢复加载期拒跑（ECS_ERR_FEAT）；stderr={strictErr}");
    }

    [Test]
    public void Cvm_AcceptsFileFamily_AndL2StubParity()
    {
        // 宿主 feats=FILE（参考桩覆盖文件族"静默/默认值"）→ 文件脚本可加载执行；
        // TIME 恒 0（MCU 参考桩语义），双端 exit=0
        if (_vmBinary == null)
            Assert.Ignore("无 cc 编译器，跳过 C VM 侧");
        var src = Path.Combine(_dir, "mix", "script.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        File.WriteAllText(src, "$t = TIME()\nFWRITE 1, $t\nALERT(\"a\")\n");
        var image = Compilation.CompileFile(src, new CompileOptions { UseDiskCache = false }).Image!;
        Assert.That(image.Features & EcsImageFeatures.File, Is.Not.Zero);

        // 解释器侧：参考处理器执行（TIME 默认 0）
        var host = EcsTestHost.CreateRecording();
        Assert.That(EcxInterpreter.Run(image, host), Is.EqualTo(0));
        Assert.That(host.Lines, Is.EqualTo(new[] { "0" }), "EcxHost 默认 TimeMs = 0");

        // C VM 侧：桩 TIME 恒 0，逐字对齐（--print 通道开，stdout 可见）
        var (exitCode, stdout, _) = CvmRunner.Run(_vmBinary, EcsContainer.WriteImage(image), "abi-mix", _workDir);
        Assert.That(exitCode, Is.EqualTo(0));
        Assert.That(CvmRunner.SplitLines(stdout), Is.EqualTo(new[] { "0" }), "TIME 参考桩恒 0");
    }

    [Test]
    public void Reboot_CompilesToSyscall_AndIsSilentNoOp()
    {
        // REBOOT 语句编译为 CallN REBOOT(#17)；当前宿主静默跳过，双端 exit=0
        var src = Path.Combine(_dir, "reboot", "script.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        File.WriteAllText(src, "REBOOT\nPRINT \"done\"\n");
        var image = Compilation.CompileFile(src, new CompileOptions { UseDiskCache = false }).Image!;
        var calls = image.Functions.SelectMany(f => f.Instructions)
            .Where(i => i.Op == EcsOpcode.CallN && i.Ext == (EcsSyscall.CallFlag | (uint)EcsSyscall.Reboot))
            .ToArray();
        Assert.That(calls, Has.Length.EqualTo(1), "REBOOT 编译为 syscall #17");

        var host = EcsTestHost.CreateRecording();
        Assert.That(EcxInterpreter.Run(image, host), Is.EqualTo(0));
        Assert.That(host.Lines, Is.EqualTo(new[] { "done" }), "C# 侧静默跳过");

        if (_vmBinary == null)
            Assert.Ignore("无 cc 编译器，跳过 C VM 侧");
        var (exitCode, stdout, stderr) = CvmRunner.Run(_vmBinary, EcsContainer.WriteImage(image), "abi-reboot", _workDir);
        Assert.That(exitCode, Is.EqualTo(0), $"C VM 侧静默跳过；stderr={stderr}");
        Assert.That(CvmRunner.SplitLines(stdout), Is.EqualTo(new[] { "done" }));
    }
}