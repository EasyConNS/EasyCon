using EasyCon.Capture;
using EasyCon.Core.Hosting;
using EasyCon.Core.Maa;
using EasyCon.Script;
using OpenCvSharp;
using System.Text.Json;

namespace EasyCon.Tests.Maa;

/// <summary>编译期标签格式校验：server/CLI 编译链路在 @label 引用处直接报 ECX0119，不再等到运行期转换。</summary>
[TestFixture]
public sealed class MaaLabelFormatTests
{
    private string _root = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "maa-format-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "ImgLabel"));
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    [Test]
    public void ValidLabel_CompilePasses()
    {
        SaveLabel(MakeLabel());
        CompileResult result = CompileWithChecker("IF @sample > 90\n    A 80\nENDIF");
        Assert.That(result.Diagnostics.HasErrors(), Is.False);
    }

    [Test]
    public void InvalidRoi_ReportsECX0119AtReference()
    {
        ImgLabel label = MakeLabel();
        label.RangeWidth = 0;
        SaveLabel(label);
        CompileResult result = CompileWithChecker("IF @sample > 90\n    A 80\nENDIF");
        Diagnostic error = result.Diagnostics.Single(d => d.IsError);
        Assert.That(error.Code, Is.EqualTo(DiagnosticCodes.ImageLabelInvalid));
        Assert.That(error.Message, Does.Contain("ROI"));
        Assert.That(error.Location.StartLine, Is.EqualTo(0));
    }

    [Test]
    public void OversizedTemplate_ReportsECX0119()
    {
        ImgLabel label = MakeLabel();
        label.ImgBase64 = Convert.ToBase64String(new Mat(24, 32, MatType.CV_8UC3, Scalar.All(71)).ToBytes(".png"));
        SaveLabel(label);
        CompileResult result = CompileWithChecker("IF @sample > 90\n    A 80\nENDIF");
        Diagnostic error = result.Diagnostics.Single(d => d.IsError);
        Assert.That(error.Code, Is.EqualTo(DiagnosticCodes.ImageLabelInvalid));
        Assert.That(error.Message, Does.Contain("大于 ROI"));
    }

    [Test]
    public void UnsupportedMethod_ReportsECX0119()
    {
        ImgLabel label = MakeLabel();
        label.searchMethod = (SearchMethod)999;
        SaveLabel(label);
        CompileResult result = CompileWithChecker("IF @sample > 90\n    A 80\nENDIF");
        Diagnostic error = result.Diagnostics.Single(d => d.IsError);
        Assert.That(error.Code, Is.EqualTo(DiagnosticCodes.ImageLabelInvalid));
        Assert.That(error.Message, Does.Contain("不支持算法"));
    }

    [Test]
    public void FullyTransparentMask_ReportsECX0119()
    {
        ImgLabel label = MakeLabel();
        label.searchMethod = SearchMethod.MaskedSqDiffNormed;
        label.ImgBase64 = Convert.ToBase64String(new Mat(12, 16, MatType.CV_8UC4, Scalar.All(0)).ToBytes(".png"));
        SaveLabel(label);
        CompileResult result = CompileWithChecker("IF @sample > 90\n    A 80\nENDIF");
        Diagnostic error = result.Diagnostics.Single(d => d.IsError);
        Assert.That(error.Code, Is.EqualTo(DiagnosticCodes.ImageLabelInvalid));
        Assert.That(error.Message, Does.Contain("模板完全透明"));
    }

    [Test]
    public void UnknownLabel_StillReportsNotFound()
    {
        SaveLabel(MakeLabel());
        CompileResult result = CompileWithChecker("IF @absent > 90\n    A 80\nENDIF");
        Diagnostic error = result.Diagnostics.Single(d => d.IsError);
        Assert.That(error.Code, Is.EqualTo(DiagnosticCodes.ImageLabelNotFound));
    }

    [Test]
    public void FormatChecker_OcrLabel_NeedsNoProfileAtCompileTime()
    {
        ImgLabel label = MakeLabel();
        label.searchMethod = SearchMethod.TesserDetect;
        SaveLabel(label);
        Func<string, string?> checker = MaaLabelConverter.FormatChecker(Discover());
        Assert.That(checker("sample"), Is.Null);
    }

    [Test]
    public void FormatChecker_MissingLabel_ReportsError()
    {
        Func<string, string?> checker = MaaLabelConverter.FormatChecker(Discover());
        Assert.That(checker("absent"), Is.EqualTo("标签资源不存在"));
    }

    private CompileResult CompileWithChecker(string code)
    {
        LabelDiscovery discovery = Discover();
        CompileOptions options = ScriptCompileProfiles.Interactive(
            discovery.Selected.Select(source => source.Name),
            labelFormatCheck: MaaLabelConverter.FormatChecker(discovery));
        return Compilation.CompileSource(code, options);
    }

    private LabelDiscovery Discover() => LegacyLabelCatalog.FromParents(_root);

    private static ImgLabel MakeLabel()
    {
        using Mat template = new(12, 16, MatType.CV_8UC3, Scalar.All(71));
        return new ImgLabel
        {
            searchMethod = SearchMethod.CCoeffNormed,
            ImgBase64 = Convert.ToBase64String(template.ToBytes(".png")),
            RangeX = 30,
            RangeY = 20,
            RangeWidth = 16,
            RangeHeight = 12,
            TargetWidth = 16,
            TargetHeight = 12,
        };
    }

    private void SaveLabel(ImgLabel label)
        => File.WriteAllText(Path.Combine(_root, "ImgLabel", "sample.IL"), JsonSerializer.Serialize(label));
}