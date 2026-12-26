using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyCon.Capture;

public readonly record struct FrameSize(int Width, int Height);

public readonly record struct FrameCrop(int X, int Y, int Width, int Height);

public enum FrameInterpolation
{
    Nearest = 0,
    Linear = 1,
    Cubic = 2,
    Area = 3,
    Lanczos4 = 4,
    LinearExact = 5,
}

/// <summary>明确的采集变换。非 16:9 输入需要配置裁剪，不隐式拉伸或猜测黑边。</summary>
public sealed record FrameNormalization(
    [property: JsonConverter(typeof(FrameCropJsonConverter))] FrameCrop? Crop = null,
    int Rotation = 0,
    FrameInterpolation Interpolation = FrameInterpolation.Nearest)
{
    public const int Width = 1920;
    public const int Height = 1080;
    public string Id => FormattableString.Invariant($"bgr8-1080p-v1:{Crop?.X},{Crop?.Y},{Crop?.Width},{Crop?.Height}:{Rotation}:{(int)Interpolation}");
}

/// <summary>配置显式序列化裁剪坐标（x/y/width/height），兼容旧 OpenCvSharp.Rect 字段名。</summary>
public sealed class FrameCropJsonConverter : JsonConverter<FrameCrop?>
{
    public override FrameCrop? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement value = document.RootElement;
        int Get(string camel, string pascal) => (value.TryGetProperty(camel, out JsonElement field) ? field : value.GetProperty(pascal)).GetInt32();
        return new FrameCrop(Get("x", "X"), Get("y", "Y"), Get("width", "Width"), Get("height", "Height"));
    }

    public override void Write(Utf8JsonWriter writer, FrameCrop? value, JsonSerializerOptions options)
    {
        if (value == null) { writer.WriteNullValue(); return; }
        writer.WriteStartObject();
        writer.WriteNumber("x", value.Value.X);
        writer.WriteNumber("y", value.Value.Y);
        writer.WriteNumber("width", value.Value.Width);
        writer.WriteNumber("height", value.Value.Height);
        writer.WriteEndObject();
    }
}

/// <summary>与像素一起发布的帧身份。时间表示宿主收到帧的单调时间，不是硬件曝光时间。</summary>
public sealed record FrameMetadata(
    string SourceId,
    long SourceEpoch,
    long FrameId,
    long CapturedAtTicks,
    long ClockFrequency,
    FrameSize OriginalSize,
    FrameSize CanonicalSize,
    string NormalizationId,
    string PixelFormat = "BGR8");