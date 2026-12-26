using OpenCvSharp;

namespace EasyCon.Capture;

public static class CaptureBackendMapping
{
    public static CaptureBackend ToPure(this VideoCaptureAPIs api) => api switch
    {
        VideoCaptureAPIs.DSHOW => CaptureBackend.DSHOW,
        VideoCaptureAPIs.MSMF => CaptureBackend.MSMF,
        VideoCaptureAPIs.DC1394 => CaptureBackend.DC1394,
        VideoCaptureAPIs.V4L or VideoCaptureAPIs.V4L2 => CaptureBackend.V4L2,
        VideoCaptureAPIs.AVFOUNDATION => CaptureBackend.AVFOUNDATION,
        _ => CaptureBackend.ANY,
    };

    public static VideoCaptureAPIs ToOpenCv(this CaptureBackend backend) => backend switch
    {
        CaptureBackend.DSHOW => VideoCaptureAPIs.DSHOW,
        CaptureBackend.MSMF => VideoCaptureAPIs.MSMF,
        CaptureBackend.DC1394 => VideoCaptureAPIs.DC1394,
        CaptureBackend.V4L2 => VideoCaptureAPIs.V4L2,
        CaptureBackend.AVFOUNDATION => VideoCaptureAPIs.AVFOUNDATION,
        _ => VideoCaptureAPIs.ANY,
    };
}