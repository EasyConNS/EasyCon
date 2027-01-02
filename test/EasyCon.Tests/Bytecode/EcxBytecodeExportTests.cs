using EasyCon.Core.Script;

namespace EasyCon.Tests.Bytecode;

/// <summary>
/// SCS（10B ECX）导出（原始 10B 大端指令流）契约测试：格式、控制流/内置函数编码和三条硬限制，
/// 仅依赖仓库内的导出器，不依赖外部虚拟机实现。
/// </summary>
[TestFixture]
public class EcxBytecodeExportTests
{
    static (byte Type, byte Cmd, uint Left, uint Right) ReadIns(byte[] image, int index)
    {
        int off = index * 10;
        return (
            image[off],
            image[off + 1],
            (uint)(image[off + 2] << 24 | image[off + 3] << 16 | image[off + 4] << 8 | image[off + 5]),
            (uint)(image[off + 6] << 24 | image[off + 7] << 16 | image[off + 8] << 8 | image[off + 9]));
    }

    static (byte Type, byte Cmd, uint Left, uint Right)[] Decode(byte[] image) =>
        Enumerable.Range(0, image.Length / 10).Select(i => ReadIns(image, i)).ToArray();

    static void AssertNoTitleOrConfig(byte[] image)
    {
        foreach (var ins in Decode(image))
        {
            Assert.That(ins.Type == 3 && (ins.Cmd == 59 || ins.Cmd == 60), Is.False, "不得生成标题段记录");
            Assert.That(ins.Cmd, Is.Not.EqualTo(62).And.Not.EqualTo(63), "不得生成数值选项配置");
        }
    }

    static byte[] ExportOk(string src, string? title = null)
    {
        var options = title != null ? new EcxBytecodeExportOptions { Title = title } : null;
        EcxBytecodeExportResult result = EcxBytecodeExportService.Export(src, "test.ecs", options: options);
        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
        Assert.That(result.Bytes!.Length % 10, Is.EqualTo(0), "ECX 字节流必须是 10 的整数倍");
        return result.Bytes!;
    }

    [Test]
    public void RawFormat_IsPureEcxRecordsWithBigEndianFields()
    {
        byte[] bytes = ExportOk("A 20\nA DOWN\nWAIT 50\nA UP\n");
        Assert.That(bytes.Length, Is.EqualTo(50));
        Assert.That(bytes, Is.EqualTo(new byte[]
        {
            0, 4, 0, 0, 0, 20, 0, 0, 0, 0, // (0, 4, 20, 0) CLICK A 20ms
            1, 4, 0, 0, 0, 0, 0, 0, 0, 0,   // (1, 4, 0, 0) PRESS A
            0, 0, 0, 0, 0, 50, 0, 0, 0, 0,  // (0, 0, 50, 0) WAIT 50ms
            2, 4, 0, 0, 0, 0, 0, 0, 0, 0,   // (2, 4, 0, 0) RELEASE A
            4, 55, 0, 0, 0, 0, 0, 0, 0, 0,   // (4, 55) STOP 脚本结束
        }));
    }

    [Test]
    public void GlobalVars_Functions_Loops_Print_Amiibo_Rand_EmitExpectedRecords()
    {
        const string src = """
            FUNC bump()
                $acc = $acc + 10
            ENDFUNC
            $acc = 1
            FOR $i = 1 TO 5
                IF $i == 2
                    CONTINUE
                ENDIF
                IF $i == 5
                    BREAK
                ENDIF
                CALL bump
                $acc = $acc + $i
            NEXT
            $r = RAND(10)
            AMIIBO 7
            PRINT "acc=" & $acc
            IF $acc == 39
                A 20
            ELSE
                B 20
            ENDIF
            """;
        byte[] image = ExportOk(src);
        var instructions = Decode(image);
        Assert.That(instructions[^1], Is.EqualTo(((byte)4, (byte)55, 0u, 0u)), "脚本应以 STOP 结束");
        Assert.That(instructions, Does.Contain(((byte)0, (byte)4, 20u, 0u)), "应编码 A 20");
        Assert.That(instructions, Does.Contain(((byte)0, (byte)3, 20u, 0u)), "应编码 ELSE 分支的 B 20");
        Assert.That(instructions, Does.Contain(((byte)9, (byte)57, 0u, 0u)), "应编码 ELSE 跳转");
        Assert.That(instructions, Does.Contain(((byte)11, (byte)53, 0u, 0u)), "应编码 AMIIBO_LOAD");
        Assert.That(instructions.Any(i => i.Type == 4 && i.Cmd == 64), Is.True, "PRINT 应按 WORD 记录编码");
        Assert.That(instructions.Any(i => i.Type == 67 && i.Cmd == 67), Is.True, "RAND 应编码随机范围");
        AssertNoTitleOrConfig(image);
    }

    [Test]
    public void NestedWhile_CountFor_And_InfiniteFor_With_Continue_EmitExpectedRecords()
    {
        const string src = """
            $i = 0
            $sum = 0
            WHILE $i < 3
                $j = 0
                WHILE $j < 5
                    $j = $j + 1
                    IF $j == 2
                        CONTINUE
                    ENDIF
                    IF $j == 4
                        BREAK
                    ENDIF
                    $sum = $sum + 1
                END
                $i = $i + 1
            END
            $k = 0
            FOR
                $k = $k + 1
                IF $k == 3
                    BREAK
                ENDIF
            NEXT
            FOR 4
                $sum = $sum + 1
            NEXT
            IF $sum == 10
                IF $k == 3
                    X 15
                ENDIF
            ENDIF
            """;
        byte[] image = ExportOk(src);
        var instructions = Decode(image);
        Assert.That(instructions[^1], Is.EqualTo(((byte)4, (byte)55, 0u, 0u)), "脚本应以 STOP 结束");
        Assert.That(instructions, Does.Contain(((byte)0, (byte)2, 15u, 0u)), "应编码 X 15");
        AssertNoTitleOrConfig(image);
    }

    [Test]
    public void MultiLevelBreak2_EmitsExpectedBranchRecords()
    {
        const string src = """
            $hits = 0
            FOR $i = 1 TO 5
                FOR $j = 1 TO 5
                    $hits = $hits + 1
                    BREAK 2
                NEXT
                $hits = $hits + 100
            NEXT
            IF $hits == 1
                A 10
            ELSE
                B 10
            ENDIF
            """;
        byte[] image = ExportOk(src);
        var instructions = Decode(image);
        Assert.That(instructions[^1], Is.EqualTo(((byte)4, (byte)55, 0u, 0u)), "脚本应以 STOP 结束");
        Assert.That(instructions, Does.Contain(((byte)0, (byte)4, 10u, 0u)), "应编码 A 10");
        Assert.That(instructions, Does.Contain(((byte)0, (byte)3, 10u, 0u)), "应编码 ELSE 分支的 B 10");
        Assert.That(instructions, Does.Contain(((byte)9, (byte)57, 0u, 0u)), "应编码 ELSE 跳转");
        AssertNoTitleOrConfig(image);
    }

    [Test]
    public void UnderscoreConst_IsInlined_AndTitleIsNotEmitted()
    {
        const string src = """
            _loop_n = 3
            $n = 0
            FOR _loop_n
                $n = $n + 1
            NEXT
            IF $n == 3
                A 10
            ENDIF
            """;
        // 即使传入 Title 也不生成标题配置项；数值选项同样不生成，_loop_n 直接内联为 3
        byte[] withTitle = ExportOk(src, title: "测试脚本");
        byte[] withoutTitle = ExportOk(src);
        Assert.That(withTitle, Is.EqualTo(withoutTitle));
        AssertNoTitleOrConfig(withTitle);
        var instructions = Decode(withTitle);
        Assert.That(instructions[^1], Is.EqualTo(((byte)4, (byte)55, 0u, 0u)), "脚本应以 STOP 结束");
        Assert.That(instructions, Does.Contain(((byte)0, (byte)4, 10u, 0u)), "应编码 A 10");
    }

    [Test]
    public void Limits_FunctionParams_AreRejected()
    {
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export("""
            FUNC f($x:INT)
                A 10
            ENDFUNC
            f(1)
            """);
        Assert.That(r.Success, Is.False);
        Assert.That(r.Bytes, Is.Null);
        Assert.That(r.Diagnostics.Any(d => d.IsError && d.Message.Contains("参数")), Is.True);
    }

    [Test]
    public void Limits_FunctionReturnValue_IsRejected()
    {
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export("""
            FUNC f():INT
                RETURN 1
            ENDFUNC
            $r = f()
            """);
        Assert.That(r.Success, Is.False);
        Assert.That(r.Bytes, Is.Null);
        Assert.That(r.Diagnostics.Any(d => d.IsError && d.Message.Contains("返回值")), Is.True);
    }

    [TestCase("FOR $i = 1 TO 2\nNEXT\nFUNC g()\nFOR $j = 1 TO 2\nA 5\nNEXT\nENDFUNC\nCALL g\n", "局部变量")]
    [TestCase("FUNC g()\n$x = 5\nA $x\nENDFUNC\nCALL g\n", "局部变量")]
    public void Limits_LocalVariablesInFunctions_AreRejected(string src, string expectedKeyword)
    {
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export(src);
        Assert.That(r.Success, Is.False);
        Assert.That(r.Diagnostics.Any(d => d.IsError && d.Message.Contains(expectedKeyword)), Is.True,
            string.Join("\n", r.Diagnostics.Select(d => d.Message)));
    }

    [Test]
    public void Limits_UnreachableFunctionViolations_AreIgnored()
    {
        // 不可达函数不生成字节码，其参数/返回值/局部变量违规不再阻断导出（检查范围 = 发射范围）
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export("""
            FUNC unused($x:INT):INT
                $local = $x
                RETURN $local
            ENDFUNC
            A 10
            """);
        Assert.That(r.Success, Is.True, string.Join("\n", r.Diagnostics.Select(d => d.Message)));
        Assert.That(Decode(r.Bytes!), Is.EqualTo(new[]
        {
            ((byte)0, (byte)4, 10u, 0u), // A 10
            ((byte)4, (byte)55, 0u, 0u), // STOP
        }), "不可达函数不得发射任何字节码");
    }

    [Test]
    public void Limits_OcrAndImageRecognition_AreRejected()
    {
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export("$c = OCR_CONF()\nA 10\n");
        Assert.That(r.Success, Is.False);
        Assert.That(r.Diagnostics.Any(d => d.IsError && (d.Message.Contains("OCR") || d.Message.Contains("识图"))), Is.True);

        EcxBytecodeExportResult r2 = EcxBytecodeExportService.Export("OCR_LOAD(\"eng\")\n");
        Assert.That(r2.Success, Is.False);
    }

    [Test]
    public void Time_CompilesToConstantZero()
    {
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export("$t = TIME()\n");
        Assert.That(r.Success, Is.True, string.Join("\n", r.Diagnostics.Select(d => d.Message)));
        var instructions = Decode(r.Bytes!);
        Assert.That(instructions, Has.Length.EqualTo(2), "TIME 应只生成赋值常量 0 与 STOP");
        Assert.That(instructions[0].Type, Is.EqualTo((byte)7));
        Assert.That(instructions[0].Cmd, Is.EqualTo((byte)40));
        Assert.That(instructions[0].Right, Is.EqualTo(0u), "TIME 必须按 MCU 参考桩降级为常量 0");
        Assert.That(instructions[1], Is.EqualTo(((byte)4, (byte)55, 0u, 0u)));
        AssertNoTitleOrConfig(r.Bytes!);
    }

    [Test]
    public void AlertAndBeep_CompileToNoOp()
    {
        const string src = """
            ALERT "测试提醒"
            BEEP 1000, 200
            A 10
            """;
        byte[] image = ExportOk(src);
        var instructions = Decode(image);
        Assert.That(instructions, Is.EqualTo(new[]
        {
            ((byte)0, (byte)4, 10u, 0u), // A 10
            ((byte)4, (byte)55, 0u, 0u), // STOP
        }), "ALERT 与 BEEP 不得生成任何指令");
        AssertNoTitleOrConfig(image);
    }

    [TestCase("$h = FOPEN(\"a.txt\", \"r\")\n", "FOPEN")]
    [TestCase("$s = FREAD(0, 10)\n", "FREAD")]
    [TestCase("FWRITE 1, \"x\"\n", "FWRITE")]
    [TestCase("FCLOSE 0\n", "FCLOSE")]
    [TestCase("$b = FEOF(0)\n", "FEOF")]
    [TestCase("$b = FILE_EXISTS(\"a.txt\")\n", "FILE_EXISTS")]
    [TestCase("$s = READFILE(\"a.txt\")\n", "READFILE")]
    [TestCase("WRITEFILE \"a.txt\", \"x\"\n", "WRITEFILE")]
    [TestCase("APPENDFILE \"a.txt\", \"x\"\n", "APPENDFILE")]
    public void Limits_FileOperations_AreExplicitlyRejected(string src, string functionName)
    {
        EcxBytecodeExportResult r = EcxBytecodeExportService.Export(src);
        Assert.That(r.Success, Is.False);
        Assert.That(r.Bytes, Is.Null);
        Assert.That(r.Diagnostics.Any(d => d.IsError &&
            d.Message.Contains("文件操作函数") && d.Message.Contains(functionName)), Is.True,
            string.Join("\n", r.Diagnostics.Select(d => d.Message)));
    }
}