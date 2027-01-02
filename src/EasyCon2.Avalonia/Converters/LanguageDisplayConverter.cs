using Avalonia.Data.Converters;
using System.Globalization;

namespace EasyCon2.Avalonia.Converters;

/// <summary>语言代码的界面显示名：配置与绑定仍使用稳定代码，仅展示时转换为语言自称。</summary>
public class LanguageDisplayConverter : IValueConverter
{
    public static readonly LanguageDisplayConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value as string switch
        {
            "zh_CN" => "简体中文",
            "en_US" => "English",
            _ => value?.ToString() ?? string.Empty,
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}