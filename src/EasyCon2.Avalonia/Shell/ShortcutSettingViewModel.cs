using CommunityToolkit.Mvvm.ComponentModel;
using EasyCon2.Avalonia.Markup;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace EasyCon2.Avalonia.Shell;

/// <summary>窗口级快捷键绑定：由 MainWindow 在加载与设置变化时重建 KeyBindings。</summary>
public sealed record ShortcutBinding(string Gesture, ICommand Command, object? Parameter = null);

/// <summary>用户可自定义的一条快捷键：文本校验、归一化与生效值。</summary>
public partial class ShortcutSettingViewModel : ObservableObject
{
    private readonly Action<ShortcutSettingViewModel> _onGestureChanged;

    public string ActionKey { get; }
    public string LabelKey { get; }
    public string DefaultGesture { get; }

    /// <summary>最近一次有效且已生效的规范写法；空字符串表示禁用。</summary>
    public string NormalizedGesture { get; private set; }

    [ObservableProperty]
    private string _label = string.Empty;

    [ObservableProperty]
    private string _gesture = string.Empty;

    [ObservableProperty]
    private bool _isValid = true;

    [ObservableProperty]
    private string _validationMessage = string.Empty;

    public ShortcutSettingViewModel(
        string actionKey,
        string labelKey,
        string label,
        string defaultGesture,
        string? configuredGesture,
        Action<ShortcutSettingViewModel> onGestureChanged)
    {
        ActionKey = actionKey;
        LabelKey = labelKey;
        _onGestureChanged = onGestureChanged;
        Label = label;
        DefaultGesture = defaultGesture;
        string candidate = configuredGesture ?? defaultGesture;
        if (TryNormalize(candidate, out string normalized))
        {
            _gesture = candidate;
            NormalizedGesture = normalized;
            _isValid = true;
            _validationMessage = string.Empty;
        }
        else
        {
            _gesture = defaultGesture;
            NormalizedGesture = defaultGesture;
            _isValid = true;
            _validationMessage = string.Empty;
        }
    }

    partial void OnGestureChanged(string value)
    {
        if (TryNormalize(value, out string normalized))
        {
            IsValid = true;
            ValidationMessage = string.Empty;
            NormalizedGesture = normalized;
            _onGestureChanged(this);
        }
        else
        {
            IsValid = false;
            ValidationMessage = L10n.T("Text.Shortcut.Invalid");
        }
    }

    public void RefreshLocalizedTexts()
    {
        Label = L10n.T(LabelKey);
        if (!IsValid)
            ValidationMessage = L10n.T("Text.Shortcut.Invalid");
    }

    /// <summary>把快捷键文本归一化为「Ctrl+Shift+K」形式；空字符串表示禁用，格式无效返回 false。</summary>
    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = string.Empty;
        string text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return true;

        string[] parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(string.IsNullOrEmpty))
            return false;

        bool ctrl = false;
        bool shift = false;
        bool alt = false;
        bool meta = false;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    if (ctrl) return false;
                    ctrl = true;
                    break;
                case "shift":
                    if (shift) return false;
                    shift = true;
                    break;
                case "alt":
                    if (alt) return false;
                    alt = true;
                    break;
                case "meta":
                case "win":
                case "cmd":
                    if (meta) return false;
                    meta = true;
                    break;
                default:
                    return false;
            }
        }

        string? key = NormalizeKey(parts[^1]);
        if (key == null)
            return false;

        List<string> ordered = [];
        if (ctrl) ordered.Add("Ctrl");
        if (shift) ordered.Add("Shift");
        if (alt) ordered.Add("Alt");
        if (meta) ordered.Add("Meta");
        ordered.Add(key);
        normalized = string.Join('+', ordered);
        return true;
    }

    private static string? NormalizeKey(string raw)
    {
        string token = raw.Trim();
        if (token.Length == 0)
            return null;
        if (token.Length == 1)
        {
            char c = token[0];
            if (char.IsLetter(c))
                return char.ToUpperInvariant(c).ToString();
            if (char.IsDigit(c) || ",./-=[\\];'`".Contains(c))
                return c.ToString();
            return null;
        }

        string lower = token.ToLowerInvariant();
        return lower switch
        {
            "space" => "Space",
            "tab" => "Tab",
            "enter" or "return" => "Enter",
            "escape" or "esc" => "Escape",
            "back" or "backspace" => "Backspace",
            "delete" or "del" => "Delete",
            "insert" or "ins" => "Insert",
            "home" => "Home",
            "end" => "End",
            "pageup" or "pgup" => "PageUp",
            "pagedown" or "pgdn" => "PageDown",
            "up" => "Up",
            "down" => "Down",
            "left" => "Left",
            "right" => "Right",
            _ when TryNormalizeFunctionKey(lower, out string functionKey) => functionKey,
            _ => null,
        };
    }

    private static bool TryNormalizeFunctionKey(string token, out string normalized)
    {
        normalized = string.Empty;
        if (token.Length < 2 || token[0] != 'f')
            return false;
        if (!int.TryParse(token[1..], out int number) || number < 1 || number > 24)
            return false;
        normalized = "F" + number;
        return true;
    }
}