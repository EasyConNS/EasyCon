#nullable enable
using System.Buffers.Binary;

namespace EasyCon.Protocol;

/// <summary>
/// 音频流二进制帧线格式（WebSocket 二进制消息 = 64 字节头 + PCM16 LE 字节）。
/// 多字节整数小端；SampleCount 为每声道采样帧数。
/// </summary>
public static class AudioFrameCodec
{
    public const int HeaderSize = 64;
    public const byte Version = 1;
    private const uint Magic = 0x31464145; // "EAF1" 小端

    public static void WriteHeader(
        Span<byte> buffer,
        int sampleRate,
        int channels,
        int bitsPerSample,
        int sampleCount,
        int payloadBytes,
        long timestampNs,
        long sequence)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0..4], Magic);
        buffer[4] = Version;
        buffer[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[6..8], 64);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[8..12], sampleRate);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[12..14], (ushort)channels);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[14..16], (ushort)bitsPerSample);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[16..20], sampleCount);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[20..24], payloadBytes);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[24..32], timestampNs);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[32..40], sequence);
        buffer[40..64].Clear();
    }

    public static bool TryParse(ReadOnlyMemory<byte> message, out RawAudioFrame frame)
    {
        frame = default!;
        if (message.Length < HeaderSize) return false;
        ReadOnlySpan<byte> h = message.Span[..HeaderSize];
        if (BinaryPrimitives.ReadUInt32LittleEndian(h[0..4]) != Magic) return false;
        if (h[4] != Version) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(h[6..8]) != HeaderSize) return false;
        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(h[8..12]);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(h[12..14]);
        int bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(h[14..16]);
        int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(h[16..20]);
        int payloadBytes = BinaryPrimitives.ReadInt32LittleEndian(h[20..24]);
        if (sampleRate <= 0 || channels <= 0 || bitsPerSample <= 0 || sampleCount < 0 || payloadBytes < 0)
            return false;
        if (message.Length != HeaderSize + payloadBytes) return false;
        long timestampNs = BinaryPrimitives.ReadInt64LittleEndian(h[24..32]);
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(h[32..40]);
        frame = new RawAudioFrame(sampleRate, channels, bitsPerSample, sampleCount, timestampNs, sequence, message[HeaderSize..]);
        return true;
    }
}

public sealed record RawAudioFrame(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    int SampleCount,
    long TimestampNs,
    long Sequence,
    ReadOnlyMemory<byte> Pcm);