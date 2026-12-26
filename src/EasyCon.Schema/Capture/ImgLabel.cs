using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyCon.Capture;

public record ImgLabel
{
    public SearchMethod searchMethod { get; set; } = SearchMethod.CCoeffNormed;

    private string _imgBase64 = string.Empty;
    public string ImgBase64
    {
        get => _imgBase64;
        set => _imgBase64 = value;
    }

    public int RangeX { get; set; } = 0;
    public int RangeY { get; set; } = 0;
    public int RangeWidth { get; set; } = 0;
    public int RangeHeight { get; set; } = 0;

    public int TargetX { get; set; } = 0;
    public int TargetY { get; set; } = 0;
    public int TargetWidth { get; set; } = 0;
    public int TargetHeight { get; set; } = 0;

    public bool UseGrayscale { get; set; } = false;
    public bool UseBinary { get; set; } = false;
    public bool UseGaussianBlur { get; set; } = false;
    public bool UseOther { get; set; } = false;

    [JsonIgnore]
    public string name { get; set; } = "5号路蛋屋主人";

    [JsonIgnore]
    public string path { get; set; } = "";

    public bool Valid()
    {
        if (ImgBase64.Length == 0 && searchMethod.IsImageMethod()) return false;
        return true;
    }

    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static ImgLabel Load(string path)
    {
        var temp = JsonSerializer.Deserialize<ImgLabel>(File.ReadAllText(path)) ?? throw new Exception("标签解析失败");
        temp.name = Path.GetFileNameWithoutExtension(path);
        temp.path = Path.GetDirectoryName(path) ?? string.Empty;
        return temp;
    }
}

public static class ILExt
{
    [RequiresUnreferencedCode("使用 JSON 序列化")]
    [RequiresDynamicCode("使用 JSON 序列化")]
    public static void Save(this ImgLabel self, string path)
    {
        if (self.path != "")
        {
            path = self.path;
        }
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }
        if (self.searchMethod.ILTxtType())
        {
            self.ImgBase64 = "";
        }

        File.WriteAllText($"{Path.Combine(path, self.name)}.IL", JsonSerializer.Serialize(self));
    }

    private static bool ILTxtType(this SearchMethod method)
    {
        return method == SearchMethod.TesserDetect;
    }
}