#nullable enable
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EasyCon.Capture.mac;

/// <summary>使用与锁定的 OpenCV AVFoundation 后端一致的设备集合及排序，不打开摄像头。</summary>
[SupportedOSPlatform("macos")]
internal static class AvFoundationDevices
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    // AVCaptureDevice AVAuthorizationStatus：0=NotDetermined 1=Denied 2=Restricted 3=Authorized。
    private const nint StatusNotDetermined = 0;
    private const nint StatusDenied = 1;
    private const nint StatusRestricted = 2;
    private const nint StatusAuthorized = 3;

    // 标准 Block_literal 头部 32 字节 + 我们自己的 4 字节请求 id（偏移 32）。
    private const int BlockSize = 40;

    // ConnectedServer 的 _api HttpClient 超时为 30s；权限等待需在此之前结束，让服务端能返回可读错误。
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(25);

    private static readonly nint VideoMediaType;
    private static readonly nint MuxedMediaType;
    private static readonly nint StackBlockIsa;
    private static readonly nint BlockDescriptor;
    private static readonly nint AccessInvokePtr;
    private static readonly AccessBlockDelegate AccessCallback = OnAccessGranted;
    private static readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> PendingRequests = new();
    private static int _nextRequestId;

    private delegate void AccessBlockDelegate(nint block, byte granted);

    static AvFoundationDevices()
    {
        // 保持框架加载到进程退出；枚举可先于 OpenCV 的首次使用发生。
        nint framework = NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");
        VideoMediaType = Marshal.ReadIntPtr(NativeLibrary.GetExport(framework, "AVMediaTypeVideo"));
        MuxedMediaType = Marshal.ReadIntPtr(NativeLibrary.GetExport(framework, "AVMediaTypeMuxed"));

        // requestAccessForMediaType:completionHandler: 的完成回调是异步 block，AVFoundation 不依赖我们
        // 额外引用托管对象：用 flags=0 的标准栈 block 布局即可，不捕获上下文，块内存由回调自行释放。
        nint libSystem = NativeLibrary.Load(LibSystem);
        StackBlockIsa = NativeLibrary.GetExport(libSystem, "_NSConcreteStackBlock");
        AccessInvokePtr = Marshal.GetFunctionPointerForDelegate(AccessCallback);
        BlockDescriptor = Marshal.AllocHGlobal(16);
        Marshal.WriteIntPtr(BlockDescriptor, 0, IntPtr.Zero);       // reserved
        Marshal.WriteIntPtr(BlockDescriptor, 8, (nint)BlockSize);   // size
    }

    public static IReadOnlyList<(string Name, string? StableId, int Index)> Enumerate()
    {
        nint pool = Send(GetClass("NSAutoreleasePool"), Selector("new"));
        try
        {
            nint deviceClass = GetClass("AVCaptureDevice");
            nint video = SendPointer(deviceClass, Selector("devicesWithMediaType:"), VideoMediaType);
            nint muxed = SendPointer(deviceClass, Selector("devicesWithMediaType:"), MuxedMediaType);
            nint devices = SendPointer(video, Selector("arrayByAddingObjectsFromArray:"), muxed);

            // OpenCvSharp5 5.0.0.20261011 的 OpenCV 提交 40738fb：video + muxed，
            // 随后使用 NSString compare: 按 uniqueID 升序排列。不能按名称或系统返回顺序分配索引。
            nint key = SendString(GetClass("NSString"), Selector("stringWithUTF8String:"), "uniqueID");
            nint sort = SendSort(GetClass("NSSortDescriptor"), Selector("sortDescriptorWithKey:ascending:"), key, true);
            nint descriptors = SendPointer(GetClass("NSArray"), Selector("arrayWithObject:"), sort);
            nint ordered = SendPointer(devices, Selector("sortedArrayUsingDescriptors:"), descriptors);
            int count = checked((int)SendCount(ordered, Selector("count")));
            List<(string, string?, int)> result = new(count);
            for (int index = 0; index < count; index++)
            {
                nint device = SendIndex(ordered, Selector("objectAtIndex:"), (nuint)index);
                string name = ReadString(Send(device, Selector("localizedName"))) ?? $"摄像头 {index}";
                string? id = ReadString(Send(device, Selector("uniqueID")));
                result.Add((name, id, index));
            }
            return result;
        }
        finally
        {
            SendVoid(pool, Selector("drain"));
        }
    }

    /// <summary>
    /// 在打开采集设备前确保摄像头权限已授予：首次（NotDetermined）主动请求并同步等待用户选择，
    /// 允许后返回让调用方立即完成首次连接，而不是先让 OpenCV 失败再要求用户重连。
    /// 调用方必须在后台线程调用（内部阻塞等待弹窗回调）。
    /// </summary>
    public static void EnsureAccess(TimeSpan? timeout = null)
    {
        nint status = VideoAuthorizationStatus();
        if (status == StatusAuthorized) return;
        if (status is StatusDenied or StatusRestricted) ThrowIfAccessUnavailable();

        // TCC 对缺少 NSCameraUsageDescription 的宿主进程会直接终止进程（如 dotnet run 下的 dotnet 宿主），
        // 提前转为可读异常，避免把进程崩溃当成「连接失败」。
        if (!HasCameraUsageDescription())
            throw new InvalidOperationException(
                "当前进程缺少 Info.plist 的 NSCameraUsageDescription，无法请求摄像头权限；请使用打包后的 EasyCon.app");

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int id = Interlocked.Increment(ref _nextRequestId);
        PendingRequests[id] = tcs;

        nint block = Marshal.AllocHGlobal(BlockSize);
        Marshal.Copy(new byte[BlockSize], 0, block, BlockSize);
        Marshal.WriteIntPtr(block, 0, StackBlockIsa);
        Marshal.WriteInt32(block, 8, 0); // flags=0：无 copy/dispose，无 signature
        Marshal.WriteIntPtr(block, 16, AccessInvokePtr);
        Marshal.WriteIntPtr(block, 24, BlockDescriptor);
        Marshal.WriteInt32(block, 32, id);

        try
        {
            SendVoid3(GetClass("AVCaptureDevice"), Selector("requestAccessForMediaType:completionHandler:"),
                VideoMediaType, block);
        }
        catch
        {
            PendingRequests.TryRemove(id, out _);
            Marshal.FreeHGlobal(block);
            throw;
        }

        bool granted;
        try
        {
            granted = tcs.Task.WaitAsync(timeout ?? DefaultRequestTimeout).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            // 不释放 block：弹窗仍在屏幕上，用户稍后点击时系统回调仍会触发，由回调释放内存。
            PendingRequests.TryRemove(id, out _);
            throw new UnauthorizedAccessException(
                "等待摄像头权限授权超时，请在 macOS 授权弹窗中允许 EasyCon 访问摄像头后重新连接");
        }

        if (!granted && VideoAuthorizationStatus() != StatusAuthorized)
            ThrowIfAccessUnavailable();
    }

    public static void ThrowIfAccessUnavailable()
    {
        nint status = VideoAuthorizationStatus();
        if (status == StatusNotDetermined)
            throw new UnauthorizedAccessException("尚未获得摄像头权限，请在 macOS 授权弹窗中允许 EasyCon 访问摄像头");
        if (status is StatusDenied or StatusRestricted)
            throw new UnauthorizedAccessException("摄像头访问被 macOS 拒绝或限制，请在系统设置 → 隐私与安全性 → 摄像头中允许 EasyCon（CLI 请允许对应终端）");
    }

    private static nint VideoAuthorizationStatus()
        => SendPointer(GetClass("AVCaptureDevice"), Selector("authorizationStatusForMediaType:"), VideoMediaType);

    private static bool HasCameraUsageDescription()
    {
        nint mainBundle = Send(GetClass("NSBundle"), Selector("mainBundle"));
        if (mainBundle == 0) return false;
        nint value = SendPointer(mainBundle, Selector("objectForInfoDictionaryKey:"),
            SendString(GetClass("NSString"), Selector("stringWithUTF8String:"), "NSCameraUsageDescription"));
        return value != 0;
    }

    private static void OnAccessGranted(nint block, byte granted)
    {
        // 原生回调绝不能向 AVFoundation 抛托管异常；只负责唤醒等待线程并释放块内存。
        try
        {
            int id = Marshal.ReadInt32(block, 32);
            Marshal.FreeHGlobal(block);
            if (PendingRequests.TryRemove(id, out TaskCompletionSource<bool>? tcs))
                tcs.TrySetResult(granted != 0);
        }
        catch { }
    }

    private static string? ReadString(nint value)
        => value == 0 ? null : Marshal.PtrToStringUTF8(Send(value, Selector("UTF8String")));

    private static nint GetClass(string name)
    {
        nint value = GetNativeClass(name);
        return value != 0 ? value : throw new InvalidOperationException($"macOS 系统框架未提供 {name}，无法枚举视频来源");
    }

    // objc_msgSend 必须使用每个方法的确切签名，尤其不能把 arm64 的固定参数当作可变参数传递。
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern nint GetNativeClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendPointer(nint receiver, nint selector, nint value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid3(nint receiver, nint selector, nint arg1, nint arg2);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendIndex(nint receiver, nint selector, nuint index);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendString(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendSort(nint receiver, nint selector, nint key, [MarshalAs(UnmanagedType.I1)] bool ascending);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nuint SendCount(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(nint receiver, nint selector);
}