using EasyCon.Core.Hosting;
using EasyCon.Core.Script;
using EasyCon.Script;
using EasyCon.Script.Modules;

namespace EasyCon.Tests.Bytecode;

[TestFixture]
public sealed class ExportModuleCacheTests
{
    string _directory = null!;
    string MainPath => Path.Combine(_directory, "main.ecs");
    string ObjPath => Path.Combine(_directory, "obj");

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("easycon-export-cache-").FullName;
        Directory.CreateDirectory(Path.Combine(_directory, "lib"));
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void DiskExport_ReusesUnchangedModulesAndInvalidatesChangedDependency()
    {
        const string source = "RETURN cache_probe()\n";
        string dependency = Path.Combine(_directory, "lib", "utils.ecs");
        File.WriteAllText(dependency, "FUNC cache_probe():INT\n    RETURN 42\nENDFUNC\n");

        EcxExportResult cold = EcxExportService.Export(source, MainPath, useDiskCache: true);
        Assert.That(cold.Success, Is.True, string.Join("\n", cold.Diagnostics));
        string[] files = Directory.GetFiles(ObjPath, "*.ecm");
        Assert.That(files, Has.Length.EqualTo(4));
        Assert.That(files.Any(path => Path.GetFileName(path).StartsWith("lib_utils-", StringComparison.Ordinal)), Is.True);
        foreach (string path in files)
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        Dictionary<string, DateTime> timestamps = files.ToDictionary(path => path, File.GetLastWriteTimeUtc);

        EcxExportResult warm = EcxExportService.Export(source, MainPath, useDiskCache: true);
        Assert.That(warm.Success, Is.True, string.Join("\n", warm.Diagnostics));
        Assert.That(warm.Bytes, Is.EqualTo(cold.Bytes));
        Assert.That(Directory.GetFiles(ObjPath, "*.ecm"), Is.EquivalentTo(files));
        Assert.That(files.ToDictionary(path => path, File.GetLastWriteTimeUtc), Is.EquivalentTo(timestamps));

        File.WriteAllText(dependency, "FUNC cache_probe():INT\n    RETURN 43\nENDFUNC\n");
        EcxExportResult changed = EcxExportService.Export(source, MainPath, useDiskCache: true);
        Assert.That(changed.Success, Is.True, string.Join("\n", changed.Diagnostics));
        Assert.That(changed.Bytes, Is.Not.EqualTo(cold.Bytes));
        string[] newFiles = Directory.GetFiles(ObjPath, "*.ecm").Except(files).ToArray();
        Assert.That(newFiles, Has.Length.EqualTo(1));
        Assert.That(Path.GetFileName(newFiles[0]), Does.StartWith("lib_utils-"));
        Assert.That(files.ToDictionary(path => path, File.GetLastWriteTimeUtc), Is.EquivalentTo(timestamps));
    }

    [Test]
    public void DiskExport_WhenObjectDirectoryIsBlocked_StillProducesImage()
    {
        File.WriteAllText(ObjPath, "existing file");

        EcxExportResult export = EcxExportService.Export("RETURN 42\n", MainPath, useDiskCache: true);

        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        Assert.That(File.ReadAllText(ObjPath), Is.EqualTo("existing file"));
    }

    [Test]
    public void DiskExport_SkipsLossyErrorReplay()
    {
        const string source = "WAIT 1\nRETURN $undefined\n";
        File.WriteAllText(MainPath, source);
        ModuleProjectResult cached = ProjectCompiler.CompileProject(MainPath);
        Assert.That(cached.Success, Is.False);
        Assert.That(Directory.GetFiles(ObjPath, "*.err"), Has.Length.EqualTo(1));

        EcxExportResult uncached = EcxExportService.Export(source, MainPath);
        EcxExportResult fromDisk = EcxExportService.Export(source, MainPath, useDiskCache: true);

        Assert.That(fromDisk.Success, Is.False);
        Assert.That(fromDisk.Diagnostics.Any(d => d.IsError && d.Code != null
            && d.FileName == MainPath && d.Location.StartLine == 1), Is.True);
        Assert.That(DiagnosticFormat.ToJson(fromDisk.Diagnostics), Is.EqualTo(DiagnosticFormat.ToJson(uncached.Diagnostics)));
    }

    [Test]
    public void ProcessCache_CountsSkippedInterfaceSeparatelyFromLookupMisses()
    {
        File.WriteAllText(MainPath, SourceWithOverlongParameter());
        CompileOptions options = ScriptCompileProfiles.Interactive();

        ModuleProjectResult first = ProjectCompiler.CompileProject(MainPath, options);
        ModuleProjectResult second = ProjectCompiler.CompileProject(MainPath, options);

        Assert.That(first.Success, Is.True, string.Join("\n", first.Diagnostics));
        Assert.That(second.Success, Is.True, string.Join("\n", second.Diagnostics));
        Assert.That(first.ProcessCacheStoreSkips, Is.EqualTo(1));
        Assert.That(second.ProcessCacheStoreSkips, Is.EqualTo(1));
        Assert.That(second.ProcessCacheMisses, Is.EqualTo(1));
        Assert.That(second.ProcessCacheHits, Is.EqualTo(2));
        Assert.That(Directory.Exists(ObjPath), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Cache_CountsAnUnusableFfiArtifactAsAMiss(bool useDiskCache)
    {
        File.WriteAllText(MainPath, """
            EXTERN FUNC ffi_probe($value:INT):INT FROM "ffi-probe.dll"
            RETURN ffi_probe(3)
            """);
        CompileOptions options = ScriptCompileProfiles.Interactive(useDiskCache: useDiskCache);

        ModuleProjectResult first = ProjectCompiler.CompileProject(MainPath, options);
        if (useDiskCache)
            Assert.That(Directory.GetFiles(ObjPath, "main-*.ecm"), Has.Length.EqualTo(1));
        ModuleProjectResult second = ProjectCompiler.CompileProject(MainPath, options);

        Assert.That(first.Success, Is.True, string.Join("\n", first.Diagnostics));
        Assert.That(second.Success, Is.True, string.Join("\n", second.Diagnostics));
        Assert.That(second.NativeSymbols.Select(symbol => symbol.ExternalName), Is.EqualTo(new[] { "ffi_probe" }));
        Assert.That(useDiskCache ? second.CacheMisses : second.ProcessCacheMisses, Is.EqualTo(1));
        Assert.That(useDiskCache ? second.CacheHits : second.ProcessCacheHits, Is.EqualTo(2));
        Assert.That(second.ProcessCacheStoreSkips, Is.Zero);
    }

    [Test]
    public void DiskExport_UnencodableInterfaceDoesNotPreventCompilation()
    {
        EcxExportResult export = EcxExportService.Export(SourceWithOverlongParameter(), MainPath, useDiskCache: true);

        Assert.That(export.Success, Is.True, string.Join("\n", export.Diagnostics));
        Assert.That(Directory.GetFiles(ObjPath, "main-*"), Is.Empty);
        Assert.That(Directory.GetFiles(ObjPath, "*.tmp"), Is.Empty);
    }

    static string SourceWithOverlongParameter()
    {
        // The parameter fits in the compiler's symbol table, but exceeds the interface's UTF-8 length prefix.
        string name = new('x', ushort.MaxValue + 1);
        return $"FUNC use_parameter(${name}:INT):INT\n    RETURN 42\nENDFUNC\nRETURN use_parameter(1)\n";
    }
}