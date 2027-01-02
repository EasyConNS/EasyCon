#nullable enable
using System.Buffers.Binary;

namespace EasyCon.Protocol;

/// <summary>
/// 采集原始帧线格式（WebSocket 二进制消息 = 40 字节头 + 紧凑像素字节）。
/// 跳过 JPEG 编解码：服务端直接拷贝 Mat 像素，客户端按通道数重建 Mat。
/// 多字节整数一律小端。像素按行紧凑排列（stride = width * channels），不含行填充。
/// </summary>
public static class RawFrameCodec
{
    public const int HeaderSize = 40;
    public const byte Version = 1;
    private const uint Magic = 0x31464345; // "ECF1" 小端

    public static void WriteHeader(Span<byte> buffer, int width, int height, int channels,
        int pixelBytes, long frameId, long sourceEpoch)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0..4], Magic);
        buffer[4] = Version;
        buffer[5] = (byte)channels;
        buffer[6] = 0;
        buffer[7] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(buffer[8..12], width);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[12..16], height);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[16..20], width * channels);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[20..24], pixelBytes);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[24..32], frameId);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[32..40], sourceEpoch);
    }

    /// <summary>解析消息头；魔数/版本/尺寸非法时返回 false。pixels 为头之后的剩余字节。</summary>
    public static bool TryParse(ReadOnlyMemory<byte> message, out RawCaptureFrame frame)
    {
        frame = default!;
        if (message.Length < HeaderSize) return false;
        ReadOnlySpan<byte> h = message.Span[..HeaderSize];
        if (BinaryPrimitives.ReadUInt32LittleEndian(h[0..4]) != Magic) return false;
        if (h[4] != Version) return false;
        int channels = h[5];
        if (channels is not (1 or 3 or 4)) return false;
        int width = BinaryPrimitives.ReadInt32LittleEndian(h[8..12]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(h[12..16]);
        int pixelBytes = BinaryPrimitives.ReadInt32LittleEndian(h[20..24]);
        if (width <= 0 || height <= 0 || pixelBytes != width * channels * height) return false;
        if (message.Length != HeaderSize + pixelBytes) return false;
        long frameId = BinaryPrimitives.ReadInt64LittleEndian(h[24..32]);
        long epoch = BinaryPrimitives.ReadInt64LittleEndian(h[32..40]);
        frame = new RawCaptureFrame(width, height, channels, frameId, epoch, message[HeaderSize..]);
        return true;
    }
}

/// <summary>一帧原始像素及其身份。Pixels 为紧凑排列（stride = width * channels）。</summary>
public sealed record RawCaptureFrame(
    int Width,
    int Height,
    int Channels,
    long FrameId,
    long SourceEpoch,
    ReadOnlyMemory<byte> Pixels);