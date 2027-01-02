using System.Reflection;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// 访问 EasyCon2.Avalonia 内嵌的只读文本/二进制资源（原 EasyCon2.UI.Common resx 迁移而来）。
/// </summary>
public static class EmbeddedResources
{
    private static readonly Assembly Assembly = typeof(EmbeddedResources).Assembly;

    public static byte[] GetBytes(string name)
    {
        using Stream? stream = Assembly.GetManifestResourceStream(name);
        if (stream is null)
            throw new FileNotFoundException($"找不到内嵌资源: {name}");
        using MemoryStream memory = new();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public static string GetText(string name)
    {
        using Stream? stream = Assembly.GetManifestResourceStream(name);
        if (stream is null)
            throw new FileNotFoundException($"找不到内嵌资源: {name}");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}