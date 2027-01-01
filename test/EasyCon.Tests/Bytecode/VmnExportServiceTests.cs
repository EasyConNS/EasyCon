using EasyCon.Core.Hosting;
using EasyCon.Core.Script;
using EasyCon.Script;
using EasyCon.Script.Bytecode.Vmn;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace EasyCon.Tests.Bytecode;

[TestFixture]
public sealed class VmnExportServiceTests
{
    private static readonly string VmBinary = Path.GetFullPath(
        Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "..",
            "src", "EasyCon.Vm", "native", "vmn-vm"));

    private static bool VmAvailable => OperatingSystem.IsWindows() == false && File.Exists(VmBinary);

    [Test]
    public void Export_Has8ByteHeaderAndAlignedText()
    {
        VmnExportResult export = VmnExportService.Export("RETURN 42\n", null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        byte[] bytes = export.Bytes!;
        Assert.That(bytes.Length, Is.GreaterThanOrEqualTo(8));

        ushort text = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0, 2));
        ushort data = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2, 2));
        ushort stack = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2));
        ushort init = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2));

        Assert.That(text, Is.GreaterThan(0));
        Assert.That(text % 4, Is.Zero);
        Assert.That((data + stack) % 8, Is.Zero);
        Assert.That(init, Is.LessThanOrEqualTo(data));
        Assert.That(bytes.Length, Is.EqualTo(8 + text + init));
    }

    [Test]
    public void Export_EncodesRv32iMArithmetic()
    {
        const string source = """
            $a = rand(100) + 1
            $b = rand(20) + 1
            $c = $a + $b
            $d = $a - $b
            $e = $a * $b
            $f = $a / $b
            $g = $a % $b
            RETURN $c + $d + $e + $f + $g
            """;
        VmnExportResult export = VmnExportService.Export(source, null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        uint[] words = TextWords(export.Bytes!);
        Assert.That(words.Any(w => (w & 0x7fu) == Vmn1Assembler.OpOp
            && ((w >> 12) & 7u) == 0u && (w >> 25) == Vmn1Assembler.F7MulDivRem), Is.True, "MUL");
        Assert.That(words.Any(w => (w & 0x7fu) == Vmn1Assembler.OpOp
            && ((w >> 12) & 7u) == Vmn1Assembler.F3Div && (w >> 25) == Vmn1Assembler.F7MulDivRem), Is.True, "DIV");
        Assert.That(words.Any(w => (w & 0x7fu) == Vmn1Assembler.OpOp
            && ((w >> 12) & 7u) == 6u && (w >> 25) == Vmn1Assembler.F7MulDivRem), Is.True, "REM");
        Assert.That(words.Any(w => (w & 0x7fu) == Vmn1Assembler.OpOp
            && ((w >> 12) & 7u) == 0u && (w >> 25) == Vmn1Assembler.F7Sub), Is.True, "SUB");
        Assert.That(words.Any(w => (w & 0x7fu) == Vmn1Assembler.OpOpImm
            && ((w >> 12) & 7u) == Vmn1Assembler.F3Addi), Is.True, "ADDI/LUI constants");
        Assert.That(words.Any(w => (w & 0x7fu) == Vmn1Assembler.OpSystem
            && (w >> 20) == 2u), Is.True, "HALT");
    }

    [Test]
    public void Export_ErasesConsoleOutputAndEmitsSysDomain()
    {
        const string source = """
            PRINT "start"
            ALERT "ready"
            BEEP 440, 100
            $r = rand(10)
            $t = time()
            AMIIBO 2
            RETURN $r + $t
            """;
        VmnExportResult export = VmnExportService.Export(source, null);
        foreach (var f in export.Compilation.Image!.Functions)
            for (int i = 0; i < f.Instructions.Count; i++)
                TestContext.Progress.WriteLine($"IR {f.Name}+{i}: {f.Instructions[i]}");
        TestContext.Progress.WriteLine($"CONSTS: {string.Join("; ", export.Compilation.Image.Consts.Select((c, i) => $"{i}={c.Tag}:{c}"))}");
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        uint[] words = TextWords(export.Bytes!);
        int[] sysIds = words.Where(w => (w & 0x7fu) == Vmn1Assembler.OpSys)
            .Select(w => (int)(w >> 20)).ToArray();
        Assert.That(sysIds, Is.EqualTo(new[] { Vmn1Assembler.SysRand, Vmn1Assembler.SysTime, Vmn1Assembler.SysAmiibo }));
        Assert.That(words.Any(w => (w & 0x7fu) == Vmn1Assembler.OpPad), Is.False);
    }

    [TestCase("RETURN @Probe", "识图")]
    [TestCase("RETURN FRAME()", "__CAPTURE__")]
    [TestCase("RETURN OCR(1, 2, 30, 8, \"eng\")", "__TESSERACT__")]
    [TestCase("RETURN OCR_INIT(\"eng\")", "__TESSERACT_INIT__")]
    [TestCase("RETURN OCR_CONF()", "OCR_CONF")]
    [TestCase("EXTERN FUNC GetTickCount(): INT FROM \"kernel32.dll\"\nRETURN GetTickCount()", "kernel32.dll")]
    [TestCase("AUDIO_LOAD \"Probe\"\nRETURN AUDIO_SCORE(\"Probe\")", "AUDIO_LOAD")]
    [TestCase("RETURN FILE_EXISTS(\"host-file.txt\")", "FILE_EXISTS")]
    [TestCase("RETURN NET_LOAD(\"model.onnx\")", "NET_LOAD")]
    public void Export_RejectsReachableDesktopOperations(string source, string dependency)
    {
        VmnExportResult export = VmnExportService.Export(source + "\n", null, ["Probe"]);
        Assert.That(export.Compilation.Image, Is.Not.Null, string.Join("\n", export.Diagnostics));
        Assert.That(export.Bytes, Is.Null);
        Assert.That(export.Diagnostics.Single(d => d.Code == DiagnosticCodes.OfflineCapability).Message,
            Does.Contain(dependency));
    }

    [Test]
    public void Export_AllowsConsoleOutputAndRejectsUnreachableVisionInUnusedFunction()
    {
        VmnExportResult ok = VmnExportService.Export("PRINT 42\nRETURN 42\n", null);
        Assert.That(ok.Success, Is.True, string.Join("\n", ok.Diagnostics));

        const string unusedVision = """
            FUNC unused(): INT
                RETURN @Probe
            ENDFUNC
            PRINT 42
            RETURN 42
            """;
        // VMN1 门控与 Rust compile_vmn 一致：所有函数（含未调用的）都不得包含桌面视觉能力
        VmnExportResult rejected = VmnExportService.Export(unusedVision, null, ["Probe"]);
        Assert.That(rejected.Success, Is.False);
        Assert.That(rejected.Bytes, Is.Null);
    }

    [Test]
    public void Export_RejectsCompositeTypesAndWideValues()
    {
        foreach (string source in new[]
        {
            "RETURN \"hello\"\n",
            "RETURN 1.5\n",
            "RETURN {1, 2, 3}\n",
            "RETURN 4294967296\n",
        })
        {
            VmnExportResult export = VmnExportService.Export(source, null);
            Assert.That(export.Bytes, Is.Null, $"应拒绝: {source.Trim()}");
            Assert.That(export.Diagnostics.Any(d => d.IsError), Is.True, $"应给出诊断: {source.Trim()}");
        }
    }

    [Test]
    public void Export_InvalidSourceHasNoBytesOrDiagnosticLeak()
    {
        VmnExportResult export = VmnExportService.Export("BREAK\n", null);
        Assert.That(export.Success, Is.False);
        Assert.That(export.Bytes, Is.Null);
        Assert.That(export.Diagnostics.Count(d => d.IsError), Is.GreaterThan(0));
        Assert.That(export.Diagnostics.Count, Is.EqualTo(export.Diagnostics.DistinctStable().Count()));
        Assert.That(export.Diagnostics.Any(d => d.Message.Contains("v1 Assemble")), Is.False);
    }

    [Test]
    public void Export_RejectsNonCardinalStickDirectionAndNegativeLiteralDuration()
    {
        // 与 Rust compile_vmn 一致：摇杆方向限 8 个方向词/角度或 RESET，字面负时长在语法期拒绝
        VmnExportResult badDir = VmnExportService.Export("LS 100, 200\nRETURN 0\n", null);
        Assert.That(badDir.Bytes, Is.Null);
        Assert.That(badDir.Diagnostics.Any(d => d.Code == DiagnosticCodes.VmnImage || d.IsError), Is.True);

        VmnExportResult negLit = VmnExportService.Export("LS UP, -10\nRETURN 0\n", null);
        Assert.That(negLit.Bytes, Is.Null);
        Assert.That(negLit.Diagnostics.Any(d => d.IsError), Is.True);
    }

    [Test]
    public void Export_AllowsCardinalStickDirectionsAndVariableDuration()
    {
        VmnExportResult export = VmnExportService.Export("LS UP, 200\nRS RIGHT\nLS RESET\nRETURN 0\n", null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
    }

    [Test]
    public void Cvm_ExecutesArithmeticAndControlFlow()
    {
        if (!VmAvailable) Assert.Ignore("vmn-vm binary absent (build with sh ci/build-vm.sh)");
        const string source = """
            $sum = 0
            FOR $i = 1 TO 10
                IF $i <= 5
                    $sum = $sum + $i
                ENDIF
            NEXT
            WAIT $sum
            RETURN $sum
            """;
        VmnExportResult export = VmnExportService.Export(source, null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        (int exit, _, string stderr) = RunVm(export.Bytes!, "--trace");
        Assert.That(exit, Is.Zero, stderr);
        Assert.That(stderr, Does.Contain("WAIT 15"));
    }

    [Test]
    public void Cvm_EmitsPadAndSysEvents()
    {
        if (!VmAvailable) Assert.Ignore("vmn-vm binary absent (build with sh ci/build-vm.sh)");
        const string source = """
            PRINT "erased"
            A 100
            A DOWN
            B UP
            LS UP, 100
            RS LEFT, 50
            LS RESET
            RS RESET
            WAIT 30
            AMIIBO 2
            RETURN 0
            """;
        VmnExportResult export = VmnExportService.Export(source, null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        (int exit, _, string stderr) = RunVm(export.Bytes!, "--trace");
        Assert.That(exit, Is.Zero, stderr);
        Assert.That(stderr, Does.Contain("KEY 3 100"));
        Assert.That(stderr, Does.Contain("KEYST 3 1"));
        Assert.That(stderr, Does.Contain("KEYST 2 0"));
        Assert.That(stderr, Does.Contain("STICKC 0 128 0 100"));
        Assert.That(stderr, Does.Contain("STICKC 1 0 128 50"));
        Assert.That(stderr, Does.Contain("STICK 0 128 128"));
        Assert.That(stderr, Does.Contain("STICK 1 128 128"));
        Assert.That(stderr, Does.Contain("WAIT 30"));
        Assert.That(stderr, Does.Contain("AMIIBO 2"));
    }

    [Test]
    public void Cvm_ExecutesRoundDiv()
    {
        if (!VmAvailable) Assert.Ignore("vmn-vm binary absent (build with sh ci/build-vm.sh)");
        const string source = """
            $a = 0
            FOR $i = 1 TO 1
                $a = $a + $i * 7
            NEXT
            $b = 2
            $c = $a \ $b
            WAIT $c
            RETURN 0
            """;
        VmnExportResult export = VmnExportService.Export(source, null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        (int exit, _, string stderr) = RunVm(export.Bytes!, "--trace");
        Assert.That(exit, Is.Zero, stderr);
        Assert.That(stderr, Does.Contain("WAIT 4"));
    }

    [Test]
    public void Cvm_ExecutesDeepNativeRecursion()
    {
        if (!VmAvailable) Assert.Ignore("vmn-vm binary absent (build with sh ci/build-vm.sh)");
        const string source = """
            FUNC Recurse($n): INT
                IF $n <= 0
                    RETURN 0
                ENDIF
                RETURN Recurse($n - 1)
            ENDFUNC
            $r = Recurse(200)
            WAIT $r
            RETURN 0
            """;
        VmnExportResult export = VmnExportService.Export(source, null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        (int exit, _, string stderr) = RunVm(export.Bytes!, "--trace");
        Assert.That(exit, Is.Zero, stderr);
        Assert.That(stderr, Does.Contain("WAIT 0"));
    }

    [Test]
    public void Cvm_ExecutesFunctionCalls()
    {
        if (!VmAvailable) Assert.Ignore("vmn-vm binary absent (build with sh ci/build-vm.sh)");
        const string source = """
            FUNC Add($x, $y): INT
                RETURN $x + $y
            ENDFUNC
            RETURN Add(20, 22)
            """;
        VmnExportResult export = VmnExportService.Export(source, null);
        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        (int exit, _, string stderr) = RunVm(export.Bytes!, "--trace");
        Assert.That(exit, Is.Zero, stderr);
    }

    [Test]
    public void Export_ImmediatePadLoopUsesRegisterCounterAndRuns()
    {
        if (!VmAvailable) Assert.Ignore("vmn-vm binary absent (build with sh ci/build-vm.sh)");
        foreach ((string source, int expectedSize) in new[]
        {
            ("FOR 5\nA 100\nWAIT 500\nNEXT\n", 32),
            ("FOR 5\nA 100\nWAIT 500\nA DOWN\nNEXT\n", 36),
            ("FOR 5\nA DOWN\nNEXT\n", 28),
        })
        {
            VmnExportResult export = VmnExportService.Export(source, null);
            Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
            Assert.That(export.Bytes!.Length, Is.EqualTo(expectedSize), source);
            (int exit, _, string stderr) = RunVm(export.Bytes!, "--trace");
            Assert.That(exit, Is.Zero, stderr);
        }
    }

    [Test]
    public void Export_CounterClobberingLoopBodyKeepsStackCounter()
    {
        VmnExportResult safe = VmnExportService.Export("FOR 5\nA DOWN\nNEXT\n", null);
        VmnExportResult clobber = VmnExportService.Export("FOR 5\n$x = 1\nA 100\nNEXT\n", null);
        Assert.That(safe.Success, Is.True, string.Join("\n", safe.Diagnostics));
        Assert.That(clobber.Success, Is.True, string.Join("\n", clobber.Diagnostics));
        Assert.That(clobber.Bytes!.Length, Is.GreaterThan(safe.Bytes!.Length + 8));
    }

    private static uint[] TextWords(byte[] bytes)
    {
        int text = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0, 2));
        List<uint> words = new(text / 4);
        for (int i = 0; i < text; i += 4)
            words.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8 + i, 4)));
        return words.ToArray();
    }

    private static (int Exit, string Stdout, string Stderr) RunVm(byte[] bytes, params string[] args)
    {
        string temp = Path.Combine(Path.GetTempPath(), $"vmn1-{Guid.NewGuid():N}.vmn");
        File.WriteAllBytes(temp, bytes);
        try
        {
            ProcessStartInfo psi = new(VmBinary)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add(temp);
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);
            using Process process = Process.Start(psi)!;
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, stdout, stderr);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}