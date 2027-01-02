using System.Security.Cryptography;
using System.Text;

namespace EasyCon.Capture;

/// <summary>纯 BCL 采集后端标识；与 OpenCvSharp.VideoCaptureAPIs 的映射留在 Capture 执行层。</summary>
public enum CaptureBackend
{
    ANY = 0,
    V4L2 = 200,
    DC1394 = 300,
    DSHOW = 700,
    AVFOUNDATION = 1200,
    MSMF = 1400,
}

public static class CaptureBackends
{
    public static IReadOnlyList<string> GetBackendOptions()
        => OperatingSystem.IsMacOS() ? ["ANY", "AVFOUNDATION"]
            : OperatingSystem.IsLinux() ? ["ANY", "V4L2"]
            : ["ANY", "DSHOW", "MSMF", "DC1394"];

    public static string NormalizeBackendName(string? name)
        => GetBackendOptions().FirstOrDefault(option => string.Equals(option, name, StringComparison.OrdinalIgnoreCase)) ?? "ANY";

    public static CaptureBackend Parse(string? name)
    {
        if (name != null)
        {
            if (string.Equals(name, "V4L", StringComparison.OrdinalIgnoreCase))
                return CaptureBackend.V4L2;
            if (Enum.GetNames<CaptureBackend>().Contains(name, StringComparer.OrdinalIgnoreCase)
                && Enum.TryParse(name, true, out CaptureBackend backend))
                return backend;
        }
        throw new InvalidDataException($"未知采集后端 {name}");
    }

    public static CaptureBackend Resolve(CaptureBackend requested)
        => requested != CaptureBackend.ANY ? requested
            : OperatingSystem.IsWindows() ? CaptureBackend.DSHOW
            : OperatingSystem.IsLinux() ? CaptureBackend.V4L2 : CaptureBackend.AVFOUNDATION;
}

public sealed record CaptureSourceDescriptor(string Id, string Name, int Index, CaptureBackend Backend,
    bool Persistent, string EnumerationRevision)
{
    public string DisplayKey => $"{Name} [{Backend}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Id)))[..8]}]";
}