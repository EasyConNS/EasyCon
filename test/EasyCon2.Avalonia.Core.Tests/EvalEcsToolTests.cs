using EasyCon.Core.Capabilities;
using EasyCon.Core.LLM.Agent.Tools;
using System.Text.Json;

namespace EasyCon2.Avalonia.Core.Tests;

/// <summary>eval_ecs 工具在 UI/Ai 侧的委托边界：只解析参数并调用宿主注入的 server 执行栈。</summary>
[TestFixture]
public class EvalEcsToolTests
{
    private static Dictionary<string, JsonElement> Args(params (string Key, object Value)[] pairs)
    {
        var dict = new Dictionary<string, JsonElement>();
        foreach (var (key, value) in pairs)
            dict[key] = JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();
        return dict;
    }

    [Test]
    public async Task ExecuteAsync_DelegatesCodeAndProvidersToInjectedExecutor()
    {
        string? seenCode = null;
        ICaptureSource? seenCapture = null;
        IOcrService? seenOcr = null;
        CancellationToken seenToken = default;
        CaptureSource capture = new();
        using OcrStub ocr = new();
        using CancellationTokenSource cts = new();
        EvalEcsTool tool = new(() => capture, () => ocr, (code, c, o, token) =>
        {
            seenCode = code;
            seenCapture = c;
            seenOcr = o;
            seenToken = token;
            return Task.FromResult(ToolResult.Ok("2"));
        });

        ToolResult result = await tool.ExecuteAsync(Args(("code", "$v = 1 + 1\nPRINT $v")), cts.Token);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(ToolResultStatus.Success));
            Assert.That(result.Content, Is.EqualTo("2"));
            Assert.That(seenCode, Is.EqualTo("$v = 1 + 1\nPRINT $v"));
            Assert.That(seenCapture, Is.SameAs(capture));
            Assert.That(seenOcr, Is.SameAs(ocr));
            Assert.That(seenToken, Is.EqualTo(cts.Token));
        });
    }

    [Test]
    public async Task ExecuteAsync_PreservesExecutorErrorStatus()
    {
        EvalEcsTool tool = new(() => null, () => null,
            (_, _, _, _) => Task.FromResult(ToolResult.Error("[错误] 编译失败")));

        ToolResult result = await tool.ExecuteAsync(Args(("code", "$x = ===")));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(ToolResultStatus.Error));
            Assert.That(result.Content, Does.Contain("编译失败"));
        });
    }

    [Test]
    public async Task EmptyCode_ReturnsErrorWithoutCallingExecutor()
    {
        int calls = 0;
        EvalEcsTool tool = new(() => null, () => null, (_, _, _, _) =>
        {
            calls++;
            return Task.FromResult(ToolResult.Ok("unexpected"));
        });

        ToolResult result = await tool.ExecuteAsync(Args(("code", "")));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(ToolResultStatus.Error));
            Assert.That(calls, Is.Zero);
        });
    }

    private sealed class CaptureSource : ICaptureSource
    {
        public string? CaptureFrame(int x, int y, int width, int height) => null;
    }

    private sealed class OcrStub : IOcrService
    {
        public string Backend => "stub";
        public int LastConfidence => 0;
        public bool Init(OcrConfig cfg) => false;
        public string Recognize(ImageRef image, OcrQuery query) => "";
        public void Dispose() { }
    }
}