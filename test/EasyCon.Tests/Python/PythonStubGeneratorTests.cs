#nullable enable
using EasyCon.Python;

namespace EasyCon.Tests.Python;

[TestFixture]
public sealed class PythonStubGeneratorTests
{
    private string _dir = "";

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ezcon-pyi-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Test]
    public void Stubs_AreDeterministicAndCoverEasyconSurface()
    {
        string main = PythonStubGenerator.GenerateMainStub();
        Assert.That(PythonStubGenerator.GenerateMainStub(), Is.EqualTo(main));
        Assert.Multiple(() =>
        {
            Assert.That(main, Does.Contain("def delay(seconds: float) -> None:"));
            Assert.That(main, Does.Not.Contain("load_plugin"));
            Assert.That(main, Does.Not.Contain("reload_plugin"));
            Assert.That(main, Does.Not.Contain("unload_plugin"));
            Assert.That(main, Does.Not.Contain("files: _FilesNamespace"));
            Assert.That(main, Does.Not.Contain("env: _EnvNamespace"));
            Assert.That(main, Does.Contain("console: _ConsoleNamespace"));
            Assert.That(main, Does.Contain("    A: int"));
            Assert.That(main, Does.Contain("    B: int"));
            Assert.That(main, Does.Contain("def click_buttons(self, key: int, duration: int) -> None:"));
            Assert.That(main, Does.Contain("from . import timers as timers"));
            Assert.That(PythonStubGenerator.GenerateTimersStub(), Does.Contain("def register("));
            Assert.That(PythonStubGenerator.GenerateTimersStub(), Does.Contain("persistent: bool = False"));
            Assert.That(PythonStubGenerator.GenerateErrorsStub(), Does.Contain("class CancelledError(Exception):"));
            string docs = PythonStubGenerator.GenerateMarkdownDocs();
            Assert.That(docs, Does.Contain("easycon"));
            Assert.That(docs, Does.Contain("easycon.pad.A"));
            Assert.That(docs, Does.Not.Contain("load_plugin"));
            Assert.That(docs, Does.Not.Contain("## `easycon.files`"));
            Assert.That(docs, Does.Not.Contain("## `easycon.env`"));
        });
    }

    [Test]
    public void WriteStubsTo_WritesExpectedFilesAndDocs()
    {
        IReadOnlyList<string> written = PythonStubGenerator.WriteStubsTo(_dir);
        Assert.That(written, Has.Count.EqualTo(4));
        Assert.That(File.Exists(Path.Combine(_dir, "easycon", "__init__.pyi")), Is.True);
        Assert.That(File.Exists(Path.Combine(_dir, "easycon", "timers.pyi")), Is.True);
        Assert.That(File.Exists(Path.Combine(_dir, "easycon", "errors.pyi")), Is.True);
        Assert.That(File.Exists(Path.Combine(_dir, "python-api.md")), Is.True);
        // 重复生成幂等覆盖
        PythonStubGenerator.WriteStubsTo(_dir);
        Assert.That(File.ReadAllText(Path.Combine(_dir, "easycon", "__init__.pyi")), Is.EqualTo(PythonStubGenerator.GenerateMainStub()));
    }
}