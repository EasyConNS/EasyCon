using EasyCon2.Avalonia.Shell;

namespace EasyCon2.Avalonia.UiTests;

[TestFixture]
public class ShortcutSettingViewModelTests
{
    [TestCase("ctrl+shift+k", "Ctrl+Shift+K")]
    [TestCase("Shift+Control+S", "Ctrl+Shift+S")]
    [TestCase("alt+meta+F5", "Alt+Meta+F5")]
    [TestCase("  ctrl + ,  ", "Ctrl+,")]
    [TestCase("cmd+space", "Meta+Space")]
    [TestCase("F12", "F12")]
    [TestCase("", "")]
    public void TryNormalize_ReturnsCanonicalGesture(string raw, string expected)
    {
        Assert.That(ShortcutSettingViewModel.TryNormalize(raw, out string normalized), Is.True);
        Assert.That(normalized, Is.EqualTo(expected));
    }

    [TestCase("Ctrl+Ctrl+S")]
    [TestCase("Ctrl+Shift")]
    [TestCase("Hyper+K")]
    [TestCase("Ctrl+")]
    [TestCase("Ctrl+F25")]
    public void TryNormalize_RejectsInvalidGesture(string raw)
    {
        Assert.That(ShortcutSettingViewModel.TryNormalize(raw, out _), Is.False);
    }

    [Test]
    public void InvalidGesture_KeepsPreviousEffectiveBindingAndReportsValidation()
    {
        int changes = 0;
        ShortcutSettingViewModel setting = new(
            "save",
            "Text.Shortcut.Save",
            "保存脚本",
            "Ctrl+S",
            null,
            _ => changes++);

        setting.Gesture = "shift+alt+s";
        Assert.Multiple(() =>
        {
            Assert.That(setting.IsValid, Is.True);
            Assert.That(setting.NormalizedGesture, Is.EqualTo("Shift+Alt+S"));
            Assert.That(changes, Is.EqualTo(1));
        });

        setting.Gesture = "Ctrl+Ctrl+S";
        Assert.Multiple(() =>
        {
            Assert.That(setting.IsValid, Is.False);
            Assert.That(setting.ValidationMessage, Is.Not.Empty);
            Assert.That(setting.NormalizedGesture, Is.EqualTo("Shift+Alt+S"));
            Assert.That(changes, Is.EqualTo(1));
        });

        setting.Gesture = string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(setting.IsValid, Is.True);
            Assert.That(setting.NormalizedGesture, Is.Empty);
            Assert.That(changes, Is.EqualTo(2));
        });
    }

    [Test]
    public void InvalidConfiguredGesture_FallsBackToDefault()
    {
        ShortcutSettingViewModel setting = new(
            "run",
            "Text.Shortcut.Run",
            "运行脚本",
            "F5",
            "not-a-gesture",
            _ => { });

        Assert.Multiple(() =>
        {
            Assert.That(setting.Gesture, Is.EqualTo("F5"));
            Assert.That(setting.NormalizedGesture, Is.EqualTo("F5"));
            Assert.That(setting.IsValid, Is.True);
        });
    }
}