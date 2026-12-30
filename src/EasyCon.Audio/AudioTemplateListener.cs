namespace EasyCon.Capture.Audio;

/// <summary>
/// Non-remote host wrapper over the local template matcher for in-process/test capture sources.
/// GUI production paths use server-side audio recognition instead.
/// </summary>
public sealed class AudioTemplateListener : IDisposable
{
    private readonly AudioMatchMonitor _monitor;

    public AudioTemplateListener(IAudioCaptureSource source, AudioMatchTemplate template)
        => _monitor = new AudioMatchMonitor(source, template);

    public AudioMatchSettings Settings
    {
        get => _monitor.Settings;
        set => _monitor.Settings = value;
    }

    public AudioMatchUpdate Poll(CancellationToken cancellationToken = default)
        => _monitor.Poll(cancellationToken);

    public bool IsCurrent(AudioMatchUpdate update) => _monitor.IsCurrent(update);

    public void Dispose() => _monitor.Dispose();
}