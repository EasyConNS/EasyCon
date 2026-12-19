using EasyCon.Lsp;
using EasyCon.Lsp.Analysis;
using EasyCon.Script.Syntax;
using EmmyLua.LanguageServer.Framework.Protocol.Message.Completion;
using EmmyLua.LanguageServer.Framework.Protocol.Model;

namespace EasyCon.Lsp.Tests;

[TestFixture]
public class CompletionProviderTests
{
    private static CompilationUnit ParseRoot(string source)
    {
        return SyntaxTree.Parse(source).Root;
    }

    [Test]
    public void GetCompletions_IncludesKeywords()
    {
        var completions = CompletionProvider.GetCompletions(null);

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("IF"));
            Assert.That(labels, Does.Contain("FUNC"));
            Assert.That(labels, Does.Contain("WHILE"));
            Assert.That(labels, Does.Contain("FOR"));
            Assert.That(labels, Does.Contain("RETURN"));
        });
    }

    [Test]
    public void GetCompletions_IncludesBuiltinFunctions()
    {
        var completions = CompletionProvider.GetCompletions(null);

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("WAIT"));
            Assert.That(labels, Does.Contain("PRINT"));
            Assert.That(labels, Does.Contain("ALERT"));
            Assert.That(labels, Does.Contain("RAND"));
            // 与 BuiltinFunctions.Manifest 同步的真实内建面（旧断言里的 TIME 并非内建函数）
            Assert.That(labels, Does.Contain("FOPEN"));
            Assert.That(labels, Does.Contain("OCR_CONF"));
            Assert.That(labels, Does.Contain("AUDIO_LOAD"));
            Assert.That(labels, Does.Contain("AUDIO_SCORE"));
            Assert.That(labels, Does.Contain("AUDIO_UNLOAD"));
            Assert.That(labels, Does.Not.Contain("AUDIO"));
            Assert.That(labels, Does.Not.Contain("AUDIO_WAIT"));
            Assert.That(labels, Does.Not.Contain("AUDIO_WAIT_SCORE"));
            // 内建洞函数（__ 前缀）不对用户暴露
            Assert.That(labels, Does.Not.Contain("__TESSERACT__"));
            Assert.That(labels, Does.Not.Contain("__CAPTURE__"));
        });

        var waitItem = completions.Items.First(i => i.Label == "WAIT");
        Assert.That(Constants.BuiltinFunctions.Single(item => item.Name == "AUDIO_SCORE").Doc,
            Does.Contain("INT").And.Contain("向下取整").And.Not.Contain("DOUBLE"));
        Assert.Multiple(() =>
        {
            Assert.That(waitItem.Kind, Is.EqualTo(CompletionItemKind.Function));
            Assert.That(waitItem.Detail, Is.Not.Null);
        });
    }

    [Test]
    public void GetCompletions_OmitsRuntimeValueSyscalls()
    {
        IEnumerable<string> labels = CompletionProvider.GetCompletions(null).Items.Select(item => item.Label);
        Assert.That(labels, Does.Not.Contain("APP").And.Not.Contain("TIME"));
    }

    [Test]
    public void GetCompletions_FiltersByPrefix()
    {
        var completions = CompletionProvider.GetCompletions(null, "WH");

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("WHILE"));
            Assert.That(labels, Does.Not.Contain("FUNC"));
        });
    }

    [Test]
    public void GetCompletions_IncludesFfiTypes()
    {
        var completions = CompletionProvider.GetCompletions(null);

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("INT"));
            Assert.That(labels, Does.Contain("BOOL"));
            Assert.That(labels, Does.Contain("STRING"));
            Assert.That(labels, Does.Contain("VOID"));
        });
    }

    [Test]
    public void GetCompletions_IncludesGamepadKeys()
    {
        var completions = CompletionProvider.GetCompletions(null);

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("A"));
            Assert.That(labels, Does.Contain("B"));
            Assert.That(labels, Does.Contain("X"));
            Assert.That(labels, Does.Contain("Y"));
            Assert.That(labels, Does.Contain("ZL"));
            Assert.That(labels, Does.Contain("ZR"));
            Assert.That(labels, Does.Contain("PLUS"));
            Assert.That(labels, Does.Contain("MINUS"));
        });
    }

    [Test]
    public void GetCompletions_IncludesStickKeys()
    {
        var completions = CompletionProvider.GetCompletions(null);

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("LS"));
            Assert.That(labels, Does.Contain("RS"));
        });
    }

    [Test]
    public void GetCompletions_IncludesDirections()
    {
        var completions = CompletionProvider.GetCompletions(null);

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("UP"));
            Assert.That(labels, Does.Contain("DOWN"));
            Assert.That(labels, Does.Contain("LEFT"));
            Assert.That(labels, Does.Contain("RIGHT"));
        });
    }

    [Test]
    public void GetCompletions_IncludesAstSymbols()
    {
        var root = ParseRoot("_MAX = 100\nFUNC myFunc($a)\nENDFUNC\n$var = 1");
        var completions = CompletionProvider.GetCompletions(root);

        var labels = completions.Items.Select(i => i.Label).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(labels, Does.Contain("_MAX"));
            Assert.That(labels, Does.Contain("myFunc"));
            Assert.That(labels, Does.Contain("$a"));
            Assert.That(labels, Does.Contain("$var"));
        });
    }

    [Test]
    public void GetCompletions_NullRoot_OnlyStaticItems()
    {
        var completions = CompletionProvider.GetCompletions(null);

        var expectedCount = Constants.Keywords.Length
                          + Constants.BuiltinFunctions.Length
                          + Constants.FfiTypes.Length
                          + Constants.GamepadKeys.Length
                          + Constants.StickKeys.Length
                          + Constants.Directions.Length
                          + Constants.KeyMods.Length;
        Assert.That(completions.Items, Has.Count.EqualTo(expectedCount));
    }

    [Test]
    public void GetCompletions_IsNotIncomplete()
    {
        var completions = CompletionProvider.GetCompletions(null);
        Assert.That(completions.IsIncomplete, Is.False);
    }
}