using System.Text;

namespace EasyCon.Script.Bytecode;

/// <summary>模块接口序列化的共享二进制读写原语（小端、UTF-8 长度前置字符串）。</summary>
internal static class EcsBinary
{
    internal static void WriteUtf8(BinaryWriter w, string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        if (bytes.Length > 0xFFFF)
            throw new InvalidOperationException($"标识符过长: {s}");
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    internal static string ReadUtf8(BinaryReader r)
    {
        int len = r.ReadUInt16();
        return Encoding.UTF8.GetString(r.ReadBytes(len));
    }

    internal static int ReadCount(BinaryReader r)
    {
        uint v = r.ReadUInt32();
        if (v > 100_000_000)
            throw new InvalidDataException("计数异常（可能已损坏）");
        return (int)v;
    }
}