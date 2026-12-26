using EasyCon.Capture;
using EasyCon.Core.Config;
using EasyCon2.Avalonia.Services;

namespace EasyCon2.Avalonia.Core.Tests;

public partial class ScriptServiceTests
{
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    [Test]
    public async Task ExistingPngRoi_CompilesAndNeedsNoLiveCaptureOrDevice()
    {
        FakeLogService log = new();
        ScriptService service = new(log);
        string code = $"$img = \"{TinyPngBase64}\"\n$part = ROI($img, 0, 0, 8, 8)\nPRINT $part";
        Assert.That(await service.CompileAsync(code, null), Is.True, string.Join(" | ", log.Snapshot()));

        ScriptRequirements requirements = service.GetRequirements();
        Assert.Multiple(() =>
        {
            Assert.That(requirements.HasKeyAction, Is.False);
            Assert.That(requirements.NeedImageRecognition, Is.False);
            Assert.That(requirements.CanRun, Is.True);
        });
    }

    [TestCase("OCR_INIT \"eng\"", false)]
    [TestCase("$image = FRAME()\nPRINT $image", true)]
    [TestCase("$text = OCR(0, 0, 8, 8)\nPRINT $text", true)]
    public async Task GuiRequirements_OnlyGateOperationsThatActuallyReadCapture(string code, bool needsCapture)
    {
        ScriptService service = new(new FakeLogService());
        Assert.That(await service.CompileAsync(code, null), Is.True);
        Assert.That(service.GetRequirements().NeedImageRecognition, Is.EqualTo(needsCapture));
        Assert.That(service.GetRequirements().CanRun, Is.EqualTo(!needsCapture));
    }

    [Test]
    public async Task OcrInit_CompilesWithoutRequiringCapture()
    {
        FakeLogService log = new();
        ScriptService service = new(log);
        Assert.That(await service.CompileAsync("OCR_INIT \"eng\"\nPRINT 1", null), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(service.GetRequirements().NeedImageRecognition, Is.False);
            Assert.That(service.GetRequirements().CanRun, Is.True);
            Assert.That(log.Snapshot(), Does.Contain("编译完成"));
        });
    }

    [Test]
    public void GuiSettings_UseTheSameSourceConsistencyValidationAsCliProfiles()
    {
        CaptureSourceDescriptor source = new("DSHOW:stable-A", "source-A", 1, CaptureBackend.DSHOW, true, "saved-revision");
        ConfigState valid = new() { ControllerProfile = new("COM3"), CaptureProfile = new(source, 1, "DSHOW") };
        FakeLogService log = new();
        UserSettingsService settings = new(load: () => valid, log: log);
        settings.Load(state => Assert.That(state.CaptureProfile!.Source, Is.EqualTo(source)));
        ConfigState invalid = valid with { CaptureProfile = valid.CaptureProfile! with { Index = 7 } };
        UserSettingsService badSettings = new(load: () => invalid, log: log);
        badSettings.Load(state => Assert.That(state.CaptureProfile, Is.Null));
        Assert.That(log.Snapshot().Any(line => line.Contains("缓存索引") && line.Contains("矛盾")), Is.True);
    }
}