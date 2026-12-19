using EasyCon.Core.Script;
using EasyCon.Script;
using EasyCon.Script.Bytecode;
using EasyCon.Script.Modules;
using EasyCon.Script.Symbols;
using System.Text;

namespace EasyCon.Tests.Bytecode;

[TestFixture]
public sealed class EcxExportDiagnosticTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("easycon-ecx-diagnostics-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void HostDependency_LocatesImportedCallFromCompiledSnapshotWithWarmDiskCache()
    {
        const string source = "IMPORT \"deps/probe.ecs\" AS p\nRETURN p.probe()\n";
        string mainPath = Write("main.ecs", source);
        string depPath = Write("deps/probe.ecs", "# dependency\n\nFUNC probe(): BOOL\n    RETURN FILE_EXISTS(\"host.txt\")\nENDFUNC\n");
        EcxExportResult cold = EcxExportService.Export(source, mainPath, useDiskCache: true);
        Diagnostic coldError = Error(cold, DiagnosticCodes.OfflineCapability);

        ModuleProjectResult warmProject = ProjectCompiler.CompileProject(mainPath);
        Assert.That(warmProject.CacheHits, Is.EqualTo(warmProject.Artifacts.Count));
        CompileResult warm = Compilation.CompileFile(mainPath);
        File.WriteAllText(depPath, "# buffer was already compiled\n");
        Diagnostic warmError = Error(EcxExportService.Export(warm), DiagnosticCodes.OfflineCapability);

        foreach (Diagnostic diagnostic in new[] { coldError, warmError })
        {
            AssertLocation(diagnostic, depPath, 4);
            Assert.That(diagnostic.Location.Text.Lines[3].Text, Does.Contain("FILE_EXISTS"));
            Assert.That(diagnostic.Message, Does.Contain("deps/probe").And.Contain("FILE_EXISTS"));
        }
    }

    [Test]
    public void HostDependency_LocatesTheCallerOfAnEmbeddedLibraryFunction()
    {
        const string source = "IMPORT \"deps/probe.ecs\" AS p\nRETURN p.probe()\n";
        string mainPath = Path.Combine(_directory, "main.ecs");
        string depPath = Write("deps/probe.ecs", """
            # dependency

            FUNC probe(): STRING
                $data = READFILE("host.txt")
                $other = READFILE("other.txt")
                RETURN $data + $other + OCR(1, 2, 30, 8, "eng")
            ENDFUNC
            """);

        Diagnostic diagnostic = Error(EcxExportService.Export(source, mainPath), DiagnosticCodes.OfflineCapability);

        AssertLocation(diagnostic, depPath, 4);
        Assert.That(diagnostic.Message, Does.Contain("FOPEN").And.Contain("FCLOSE").And.Contain("deps/probe"));
        Assert.That(diagnostic.Notes.Select(note => note.Location.FileName), Is.All.EqualTo(depPath));
        Assert.That(diagnostic.Notes.Select(note => note.Location.StartLine + 1), Is.EqualTo(new[] { 5, 6 }));
        Assert.That(diagnostic.Notes[0].Message, Does.Contain("FOPEN"));
        Assert.That(diagnostic.Notes[1].Message, Does.Contain("__TESSERACT__"));
    }

    [Test]
    public void HostDependency_AggregatesNamesAndRetainsAdditionalSourceLocations()
    {
        const string source = "IMPORT \"deps/probe.ecs\" AS p\n$x = p.probe()\n\nRETURN @TestLabel\n";
        string mainPath = Path.Combine(_directory, "main.ecs");
        string depPath = Write("deps/probe.ecs", "\nFUNC probe(): BOOL\n    RETURN FILE_EXISTS(\"host.txt\")\nENDFUNC\n");

        Diagnostic diagnostic = Error(EcxExportService.Export(source, mainPath, ["TestLabel"]), DiagnosticCodes.OfflineCapability);

        AssertLocation(diagnostic, depPath, 3);
        Assert.That(diagnostic.Code, Is.EqualTo("ECX0304"));
        Assert.That(diagnostic.Phase, Is.EqualTo("container"));
        Diagnostic link = Diagnostic.Error(diagnostic.Location, "link failure", DiagnosticCodes.Link);
        Assert.That(link.Code, Is.EqualTo("ECX0303"));
        Assert.That(link.Phase, Is.EqualTo("link"));
        Assert.That(diagnostic.Message, Does.Contain("FILE_EXISTS").And.Contain("识图"));
        DiagnosticNote note = diagnostic.Notes.Single();
        Assert.That(note.Location.FileName, Is.EqualTo(mainPath));
        Assert.That(note.Location.StartLine, Is.EqualTo(3));
    }

    [Test]
    public void WideFrame_LocatesTheImportedFunction()
    {
        StringBuilder dependency = new("# dependency\n\nFUNC wide(): INT\n");
        for (int i = 0; i < 270; i++)
            dependency.AppendLine($"    $v{i} = RAND(1)");
        dependency.AppendLine("    $sum = 0");
        for (int i = 0; i < 270; i++)
            dependency.AppendLine($"    $sum += $v{i}");
        dependency.Append("    RETURN $sum\nENDFUNC\n");
        string depPath = Write("deps/wide.ecs", dependency.ToString());

        Diagnostic diagnostic = Error(EcxExportService.Export("IMPORT \"deps/wide.ecs\" AS w\nRETURN w.wide()\n",
            Path.Combine(_directory, "main.ecs")), DiagnosticCodes.ContainerImage);

        AssertLocation(diagnostic, depPath, 4);
        Assert.That(diagnostic.Message, Does.Contain("寄存器溢出").And.Contain("deps/wide").And.Contain("255"));
    }

    [Test]
    public void EncodingFailure_LocatesTheOffendingInstructionInTheRightModule()
    {
        const string source = "IMPORT \"one/probe.ecs\" AS first\nIMPORT \"two/probe.ecs\" AS second\nRETURN first.probe() + second.probe()\n";
        Write("one/probe.ecs", "FUNC probe(): INT\n    RETURN RAND(1)\nENDFUNC\n");
        string depPath = Write("two/probe.ecs", "FUNC probe(): INT\n    $a = RAND(2)\n\n    RETURN $a + RAND(3)\nENDFUNC\n");
        CompileResult compilation = Compilation.CompileSource(source, Path.Combine(_directory, "main.ecs"), NoCache());
        Assert.That(compilation.Image, Is.Not.Null, string.Join("\n", compilation.Diagnostics));
        EcsFunction function = compilation.Image!.Functions.Single(f => f.Module == "two/probe" && f.Name == "probe");
        int pc = Enumerable.Range(0, function.Instructions.Count).First(i => function.LineAt(i) == 4);
        function.Instructions[pc] = new EcsInstruction(EcsOpcode.LoadK, 0, ushort.MaxValue + 1);

        Diagnostic diagnostic = Error(EcxExportService.Export(compilation), DiagnosticCodes.ContainerImage);

        AssertLocation(diagnostic, depPath, 4);
        Assert.That(diagnostic.Message, Does.Contain("two/probe").And.Contain("LoadK"));
    }

    [Test]
    public void OversizedConstant_LocatesTheInstructionLoadingIt()
    {
        const string source = "IMPORT \"deps/oversized.ecs\" AS dep\nRETURN dep.oversized()\n";
        string content = new('x', ushort.MaxValue + 1);
        string depPath = Write("deps/oversized.ecs", $"# dependency\n\nFUNC oversized():STRING\n    RETURN \"{content}\"\nENDFUNC\n");
        string mainPath = Path.Combine(_directory, "main.ecs");

        Diagnostic diagnostic = Error(EcxExportService.Export(source, mainPath, useDiskCache: true), DiagnosticCodes.ContainerImage);

        AssertLocation(diagnostic, depPath, 4);
        Assert.That(diagnostic.Message, Does.Contain("deps/oversized").And.Contain("常量池字符串超过 65535"));
        Assert.That(Directory.GetFiles(Path.Combine(_directory, "obj"), "deps_oversized-*.ecm"), Is.Empty);
    }

    [TestCase(255, 1, null)]
    [TestCase(256, 1, "有 256 个字段，格式上限为 255")]
    [TestCase(2, 65535, null)]
    [TestCase(2, 65536, "数组长度为 65536")]
    public void StructLayout_DesktopKeepsCompleteLayoutAndExportChecksWireLimits(
        int fieldCount, int arrayLength, string? errorMessage)
    {
        const string source = "IMPORT \"deps/layout.ecs\" AS layout\nRETURN layout.probe()\n";
        string mainPath = Write("main.ecs", source);
        StringBuilder dependency = new("# dependency\n\nSTRUCT Probe\n");
        for (int i = 0; i < fieldCount - 1; i++)
            dependency.AppendLine($"    $f{i}:INT");
        dependency.Append($$"""
                $items:INT[{{arrayLength}}]
            END
            FUNC probe():INT
                $obj = Probe{}
                $obj.items[{{arrayLength - 1}}] = 42
                RETURN $obj.items[{{arrayLength - 1}}]
            ENDFUNC
            """);
        string depPath = Write("deps/layout.ecs", dependency.ToString());
        string objPath = Path.Combine(_directory, "obj");

        for (int attempt = 0; attempt < 2; attempt++)
        {
            EcxExportResult export = EcxExportService.Export(source, mainPath, useDiskCache: true);
            Assert.That(export.Compilation.Image, Is.Not.Null, string.Join("\n", export.Diagnostics));
            Assert.That(EcxInterpreter.Run(export.Compilation.Image!, new EcxHost(), out Value result), Is.EqualTo(EcxInterpreter.OK));
            Assert.That(result.AsInt(), Is.EqualTo(42));
            Assert.That(Directory.GetFiles(objPath, "std-*.ecm"), Has.Length.EqualTo(1));
            string[] cache = Directory.GetFiles(objPath, "deps_layout-*.ecm");

            if (errorMessage is not null)
            {
                Diagnostic diagnostic = Error(export, DiagnosticCodes.ContainerImage);
                AssertLocation(diagnostic, depPath, 3);
                Assert.That(diagnostic.Message, Does.Contain("Probe").And.Contain(errorMessage));
                Assert.That(cache, Is.Empty);
                continue;
            }

            Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
            ModuleArtifact restoredModule = EcsContainer.ReadModule(File.ReadAllBytes(cache.Single()));
            EcxImage restoredImage = EcsContainer.ReadImage(export.Bytes!);
            foreach (EcsStructLayout layout in new[] { restoredModule.Structs.Single(), restoredImage.Structs.Single() })
            {
                Assert.That(layout.Fields, Has.Length.EqualTo(fieldCount));
                Assert.That(layout.Fields[^1].Count, Is.EqualTo(arrayLength));
            }
            Assert.That(EcxInterpreter.Run(restoredImage, new EcxHost(), out Value restoredResult), Is.EqualTo(EcxInterpreter.OK));
            Assert.That(restoredResult.AsInt(), Is.EqualTo(42));
        }
    }

    [TestCase(85, true)]
    [TestCase(86, false)]
    public void ContainerModuleName_UsesUtf8ByteLength(int characters, bool fits)
    {
        CompileResult compilation = Compilation.CompileSource("RETURN 42\n", NoCache());
        EcxImage image = compilation.Image!;
        ModuleArtifact module = compilation.Artifacts.Single(artifact => artifact.HasEval);
        string name = new('界', characters);
        image.Modules[^1] = name;
        module.Name = name;

        if (fits)
        {
            Assert.That(EcsContainer.ReadImage(EcsContainer.WriteImage(image)).Modules.Single(), Is.EqualTo(name));
            Assert.That(EcsContainer.ReadModule(EcsContainer.WriteModule(module)).Name, Is.EqualTo(name));
            return;
        }

        BytecodeException imageError = Assert.Throws<BytecodeException>(() => EcsContainer.WriteImage(image))!;
        BytecodeException moduleError = Assert.Throws<BytecodeException>(() => EcsContainer.WriteModule(module))!;
        Assert.That(imageError.Message, Does.Contain("258 UTF-8 字节").And.Contain("255"));
        Assert.That(moduleError.Message, Does.Contain("258 UTF-8 字节").And.Contain("255"));
    }

    [TestCase(EcsSyscall.CallFlag | 666u, "未知系统调用 666")]
    [TestCase(666u, "无效原生函数索引 666")]
    public void UnknownHostCall_IsRejectedWithItsInstructionLocation(uint target, string message)
    {
        CompileResult compilation = Compilation.CompileSource("# header\n\nRETURN ENV(\"TEST\")\n", NoCache());
        Assert.That(compilation.Image, Is.Not.Null, string.Join("\n", compilation.Diagnostics));
        EcsFunction entry = compilation.Image!.Functions[compilation.Image.Entry];
        int pc = entry.Instructions.FindIndex(i => i.Op == EcsOpcode.CallN);
        Assert.That(pc, Is.GreaterThanOrEqualTo(0));
        entry.Instructions[pc] = entry.Instructions[pc] with { Ext = target };

        Diagnostic diagnostic = Error(EcxExportService.Export(compilation), DiagnosticCodes.OfflineCapability);

        Assert.That(diagnostic.Location.StartLine, Is.EqualTo(2));
        Assert.That(diagnostic.Message, Does.Contain(message));
    }

    [Test]
    public void ImageFeatureSummary_DoesNotOverrideHostCallAvailability()
    {
        CompileResult compilation = Compilation.CompileSource("RETURN ENV(\"TEST\")\n", NoCache());
        Assert.That(compilation.Image, Is.Not.Null, string.Join("\n", compilation.Diagnostics));
        compilation.Image!.Features |= EcsImageFeatures.Il;

        EcxExportResult result = EcxExportService.Export(compilation);

        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
    }

    [Test]
    public void AvailableSyscalls_KeepRuntimeValuesAndStandardStreamsExportable()
    {
        const string source = """
            $input = FREAD(0, 0)
            $app = __APP__
            FWRITE 1, $input + $app
            RETURN __TIME__
            """;
        EcxExportResult export = EcxExportService.Export(source, null);

        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        IEnumerable<uint> syscalls = export.Compilation.Image!.Functions.SelectMany(f => f.Instructions)
            .Where(i => i.Op == EcsOpcode.CallN && (i.Ext & EcsSyscall.CallFlag) != 0)
            .Select(i => i.Ext & ~EcsSyscall.CallFlag);
        Assert.That(syscalls, Is.SupersetOf(new uint[] { EcsSyscall.FRead, EcsSyscall.FWrite, EcsSyscall.App, EcsSyscall.Time }));
    }

    string Write(string relativePath, string source)
    {
        string path = Path.GetFullPath(relativePath, _directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
        return path;
    }

    static CompileOptions NoCache() => new() { UseDiskCache = false, UseProcessCache = false };

    static Diagnostic Error(EcxExportResult export, string code)
    {
        Assert.That(export.Compilation.Image, Is.Not.Null, string.Join("\n", export.Diagnostics));
        Assert.That(export.Success, Is.False);
        Assert.That(export.Bytes, Is.Null);
        return export.Diagnostics.Single(d => d.Code == code);
    }

    static void AssertLocation(Diagnostic diagnostic, string file, int line)
    {
        Assert.That(diagnostic.FileName, Is.EqualTo(file));
        Assert.That(diagnostic.Location.StartLine + 1, Is.EqualTo(line));
    }
}