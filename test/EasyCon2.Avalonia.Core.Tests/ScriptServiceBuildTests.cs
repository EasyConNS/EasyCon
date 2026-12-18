using EasyCon.Core.Script;
using EasyCon2.Avalonia.Services;
using System.Threading.Channels;

namespace EasyCon2.Avalonia.Core.Tests;

public partial class ScriptServiceTests
{
    [TestCase("RETURN 99\n", true)]
    [TestCase("BREAK\n", false)]
    public async Task CompileAndBuildAsync_UsesRequestedPlanAfterAnotherCompileCompletes(string otherText, bool otherCompiles)
    {
        using ManualResetEventSlim finishCompilation = new();
        FakeLogService log = new(message =>
        {
            if (message == "编译完成" && !finishCompilation.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("等待测试线程允许完成编译超时");
        });
        ScriptService service = CreateService(log, new FakeDeviceService(), new FakeCaptureService());
        const string scriptText = "RETURN 42\n";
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
        EcxExportResult expected = EcxExportService.Export(scriptText, null, [], stripDebug: true);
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
        ScriptService service = CreateService(log, new FakeDeviceService(), new FakeCaptureService());
        string path = CreateScriptFile("editor.ecs", "BREAK\n");
        const string editorText = "RETURN 42\n";

        Assert.That(await service.CompileAsync(editorText, path), Is.True);
        byte[] guiBytes = await service.BuildAsync(stripDebug: true);
        EcxExportResult cliEquivalent = EcxExportService.Export(editorText, path, [], stripDebug: true);

        Assert.Multiple(() =>
        {
            Assert.That(cliEquivalent.Success, Is.True, string.Join("; ", cliEquivalent.Diagnostics));
            Assert.That(guiBytes, Is.EqualTo(cliEquivalent.Bytes));
            Assert.That(log.Snapshot(), Does.Not.Contain("v1 Assemble"));
            Assert.That(log.Snapshot(), Does.Contain("ECX 导出完成: " + guiBytes.Length + " 字节"));
        });
    }

    [Test]
    public async Task BuildAsync_RejectsVisionAfterSuccessfulPcCompilation()
    {
        FakeLogService log = new();
        ScriptService service = CreateService(log, new FakeDeviceService(), new FakeCaptureService());

        Assert.That(await service.CompileAsync("RETURN OCR_INIT(\"eng\")\n", null), Is.True);
        Assert.That(await service.BuildAsync(stripDebug: true), Is.Empty);
        Assert.That(log.Snapshot().Any(message => message.Contains("无法生成单片机离线字节码", StringComparison.Ordinal)),
            Is.True);
    }

    [TestCase(3, 2, 0)]
    [TestCase(9, 8, 0)]
    [TestCase(12, 8, 3)]
    public async Task CompileAndBuildAsync_LimitsOfflineDiagnosticNotesInLog(int callCount, int visibleCount, int omittedCount)
    {
        FakeLogService log = new();
        ScriptService service = CreateService(log, new FakeDeviceService(), new FakeCaptureService());
        string[] variables = Enumerable.Range(1, callCount).Select(i => $"$data{i}").ToArray();
        string reads = string.Concat(variables.Select((name, index) => $"{name} = READFILE(\"host{index}.txt\")\n"));
        string scriptText = "# 宿主文件读取\n\n" + reads + "RETURN " + string.Join(" + ", variables) + "\n";
        string path = CreateScriptFile("notes.ecs", scriptText);

        var (compiled, bytes) = await service.CompileAndBuildAsync(scriptText, path, stripDebug: true);
        EcxExportResult fullExport = EcxExportService.Export(scriptText, path, [], stripDebug: true);
        List<string> messages = log.Snapshot();
        IEnumerable<string> visibleLines = messages.Where(message => message.StartsWith("  notes.ecs:", StringComparison.Ordinal))
            .Select(message => message.Split(':', 3)[1]);
        string[] summaries = messages.Where(message => message.StartsWith("  另有 ", StringComparison.Ordinal)).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(compiled, Is.True);
            Assert.That(bytes, Is.Empty);
            Assert.That(fullExport.Diagnostics.Single(diagnostic => diagnostic.IsError).Notes, Has.Length.EqualTo(callCount - 1));
            Assert.That(messages.Any(message => message.StartsWith("ECX 导出失败: notes.ecs:3: ", StringComparison.Ordinal) &&
                message.Contains("无法生成单片机离线字节码", StringComparison.Ordinal)), Is.True);
            Assert.That(visibleLines, Is.EqualTo(Enumerable.Range(4, visibleCount).Select(line => line.ToString())));
            if (omittedCount == 0)
                Assert.That(summaries, Is.Empty);
            else
                Assert.That(summaries, Is.EqualTo(new[]
                {
                    $"  另有 {omittedCount} 处附注。保存脚本后，用 ezcon compile --diagnostic-format json <脚本路径> 查看全部。",
                }));
        });
    }

    [Test]
    public async Task BuildAsync_AfterCompileFailureDoesNotReusePreviousSnapshot()
    {
        FakeLogService log = new();
        ScriptService service = CreateService(log, new FakeDeviceService(), new FakeCaptureService());

        Assert.That(await service.CompileAsync("RETURN 42\n", null), Is.True);
        Assert.That(await service.CompileAsync("BREAK\n", null), Is.False);

        byte[] bytes = await service.BuildAsync(stripDebug: true);

        Assert.That(bytes, Is.Empty);
        Assert.That(log.Snapshot(), Does.Contain("ECX 导出失败: 没有可导出的已编译脚本"));
    }

    [Test]
    public async Task BuildAsync_RunCompilationDoesNotReplaceEditorSnapshot()
    {
        FakeLogService log = new();
        ScriptService service = CreateService(log, new FakeDeviceService(), new FakeCaptureService());
        const string editorText = "RETURN 42\n";
        const string runText = "RETURN 99\n";

        Assert.That(await service.CompileAsync(editorText, null), Is.True);
        service.RunFromContent(runText);
        await WaitUntilAsync(() => log.Snapshot().Contains("===开始运行脚本==="), "运行脚本应开始编译");
        await WaitUntilAsync(() => !service.IsRunning, "运行脚本应结束");

        byte[] guiBytes = await service.BuildAsync(stripDebug: true);
        EcxExportResult editorExport = EcxExportService.Export(editorText, null, [], stripDebug: true);
        EcxExportResult runExport = EcxExportService.Export(runText, null, [], stripDebug: true);

        Assert.Multiple(() =>
        {
            Assert.That(editorExport.Success, Is.True, string.Join("\n", editorExport.Diagnostics));
            Assert.That(runExport.Success, Is.True, string.Join("\n", runExport.Diagnostics));
            Assert.That(guiBytes, Is.EqualTo(editorExport.Bytes));
            Assert.That(guiBytes, Is.Not.EqualTo(runExport.Bytes));
        });
    }

    [Test]
    public async Task BuildAsync_FailedRunCompilationDoesNotClearEditorSnapshot()
    {
        FakeLogService log = new();
        ScriptService service = CreateService(log, new FakeDeviceService(), new FakeCaptureService());
        const string editorText = "RETURN 42\n";

        Assert.That(await service.CompileAsync(editorText, null), Is.True);
        service.RunFromContent("BREAK\n");
        await WaitUntilAsync(() => log.Snapshot().Contains("===开始运行脚本==="), "运行脚本应开始编译");
        await WaitUntilAsync(() => !service.IsRunning, "失败的运行脚本应结束");

        byte[] guiBytes = await service.BuildAsync(stripDebug: true);
        EcxExportResult editorExport = EcxExportService.Export(editorText, null, [], stripDebug: true);

        Assert.That(editorExport.Success, Is.True, string.Join("\n", editorExport.Diagnostics));
        Assert.That(guiBytes, Is.EqualTo(editorExport.Bytes));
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