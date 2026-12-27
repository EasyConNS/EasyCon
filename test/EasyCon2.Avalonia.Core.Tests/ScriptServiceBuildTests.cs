using EasyCon.Core.Script;
using EasyCon2.Avalonia.Services;
using System.Threading.Channels;

namespace EasyCon2.Avalonia.Core.Tests;

public partial class ScriptServiceTests
{
    [TestCase("B 30\n", true)]
    [TestCase("BREAK\n", false)]
    public async Task CompileAndBuildAsync_UsesRequestedPlanAfterAnotherCompileCompletes(string otherText, bool otherCompiles)
    {
        using ManualResetEventSlim finishCompilation = new();
        FakeLogService log = new(message =>
        {
            if (message == "编译完成" && !finishCompilation.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("等待测试线程允许完成编译超时");
        });
        ScriptService service = new(log);
        const string scriptText = "A 20\n";
        CompileContinuationContext context = new();
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<(bool Compiled, byte[] Bytes)> pending;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            pending = service.CompileAndBuildAsync(scriptText, null, stripDebug: true);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            finishCompilation.Set();
        }

        // Let the firmware compile publish its plan, then hold its export continuation until the other compile updates the shared snapshot.
        Action publishCompilation = await context.TakeContinuationAsync();
        publishCompilation();
        Action startExport = await context.TakeContinuationAsync();
        bool otherCompiled = await service.CompileAsync(otherText, null);
        startExport();

        var (compiled, bytes) = await pending;
        EcxBytecodeExportResult expected = EcxBytecodeExportService.Export(scriptText, null);
        Assert.Multiple(() =>
        {
            Assert.That(otherCompiled, Is.EqualTo(otherCompiles));
            Assert.That(compiled, Is.True);
            Assert.That(expected.Success, Is.True, string.Join("\n", expected.Diagnostics));
            Assert.That(bytes, Is.EqualTo(expected.Bytes));
        });
    }

    [Test]
    public async Task BuildAsync_UsesCurrentEditorSnapshotAndMatchesCliExport()
    {
        FakeLogService log = new();
        ScriptService service = new(log);
        string path = CreateScriptFile("editor.ecs", "A 20\n");
        const string editorText = "B 20\n";

        Assert.That(await service.CompileAsync(editorText, path), Is.True);
        byte[] guiBytes = await service.BuildAsync(stripDebug: true);
        EcxBytecodeExportResult cliEquivalent = EcxBytecodeExportService.Export(editorText, path);

        Assert.Multiple(() =>
        {
            Assert.That(cliEquivalent.Success, Is.True, string.Join("; ", cliEquivalent.Diagnostics));
            Assert.That(guiBytes, Is.EqualTo(cliEquivalent.Bytes));
            Assert.That(log.Snapshot(), Does.Not.Contain("v1 Assemble"));
            Assert.That(log.Snapshot(), Does.Contain("ECX 导出完成: " + guiBytes.Length + " 字节"));
        });
    }

    [Test]
    public async Task CompileAndBuildAsync_IgnoresFileNameTitleAndMatchingExportService()
    {
        FakeLogService log = new();
        ScriptService service = new(log);
        const string scriptText = "$n = 1\nA 20\n";
        string path = CreateScriptFile("光速过帧测试.ecs", scriptText);

        var (compiled, guiBytes) = await service.CompileAndBuildAsync(scriptText, path, stripDebug: true);
        EcxBytecodeExportResult withTitle = EcxBytecodeExportService.Export(scriptText, path,
            options: new EcxBytecodeExportOptions { Title = "光速过帧测试" });
        EcxBytecodeExportResult withoutTitle = EcxBytecodeExportService.Export(scriptText, path);

        Assert.Multiple(() =>
        {
            Assert.That(compiled, Is.True);
            Assert.That(withTitle.Success, Is.True);
            Assert.That(withoutTitle.Success, Is.True);
            Assert.That(guiBytes, Is.EqualTo(withoutTitle.Bytes));
            Assert.That(withTitle.Bytes, Is.EqualTo(withoutTitle.Bytes));
            Assert.That(guiBytes.Length, Is.EqualTo(withoutTitle.Bytes!.Length));
        });
        for (int offset = 0; offset + 10 <= guiBytes.Length; offset += 10)
        {
            byte type = guiBytes[offset];
            byte cmd = guiBytes[offset + 1];
            Assert.That(type == 3 && (cmd == 59 || cmd == 60), Is.False, $"offset {offset} 不得出现标题段记录");
        }
    }

    [Test]
    public async Task BuildAsync_RejectsVisionAfterSuccessfulPcCompilation()
    {
        FakeLogService log = new();
        ScriptService service = new(log);

        Assert.That(await service.CompileAsync("RETURN OCR_INIT(\"eng\")\n", null), Is.True);
        Assert.That(await service.BuildAsync(stripDebug: true), Is.Empty);
        Assert.That(log.Snapshot().Any(message => message.Contains("ECX 导出失败", StringComparison.Ordinal)),
            Is.True);
    }

    [TestCase(3, 3)]
    [TestCase(10, 10)]
    public async Task CompileAndBuildAsync_ReportsAllEcxLimitErrorsWithoutTruncation(int callCount, int expectedCount)
    {
        FakeLogService log = new();
        ScriptService service = new(log);
        string reads = string.Concat(Enumerable.Range(1, callCount).Select(i => $"$data{i} = OCR_CONF()\n"));
        string scriptText = "# 多条 ECX 导出违规应全部列出\n" + reads;
        string path = CreateScriptFile("ecx-limit.ecs", scriptText);

        var (compiled, bytes) = await service.CompileAndBuildAsync(scriptText, path, stripDebug: true);
        EcxBytecodeExportResult fullExport = EcxBytecodeExportService.Export(scriptText, path);
        List<string> messages = log.Snapshot();

        Assert.Multiple(() =>
        {
            Assert.That(compiled, Is.True);
            Assert.That(bytes, Is.Empty);
            Assert.That(fullExport.Success, Is.False);
            Assert.That(messages.Count(m => m.StartsWith("ECX 导出失败: ", StringComparison.Ordinal) &&
                m.Contains("ECX 不支持内置函数", StringComparison.Ordinal)), Is.EqualTo(expectedCount));
            Assert.That(messages.Any(m => m.StartsWith("ECX 导出失败: ") && m.Contains("ecx-limit.ecs") && m.EndsWith(fullExport.Diagnostics.First(d => d.IsError).Message)), Is.True);
        });
    }

    [Test]
    public async Task BuildAsync_AfterCompileFailureDoesNotReusePreviousSnapshot()
    {
        FakeLogService log = new();
        ScriptService service = new(log);

        Assert.That(await service.CompileAsync("A 20\n", null), Is.True);
        Assert.That(await service.CompileAsync("BREAK\n", null), Is.False);

        byte[] bytes = await service.BuildAsync(stripDebug: true);

        Assert.That(bytes, Is.Empty);
        Assert.That(log.Snapshot(), Does.Contain("ECX 导出失败: 没有可导出的已编译脚本"));
    }

    private sealed class CompileContinuationContext : SynchronizationContext
    {
        private readonly Channel<Action> _continuations = Channel.CreateUnbounded<Action>();

        public override void Post(SendOrPostCallback callback, object? state) =>
            _continuations.Writer.TryWrite(() => callback(state));

        public Task<Action> TakeContinuationAsync() =>
            _continuations.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }
}