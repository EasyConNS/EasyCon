using EasyCon.Capture.Audio;

namespace EasyCon2.Avalonia.Connection;

/// <summary>Null-object audio source for unit tests that construct a view model without an audio source.</summary>
public sealed class UnavailableAudioCaptureSource : IAudioCaptureSource
{
    public bool IsSupported => false;
    public AudioCaptureState State { get; } = new(AudioCaptureStatus.Disconnected);

    public event Action<AudioCaptureState>? StateChanged;
    public event Action<AudioLevel>? LevelChanged;
    public event Action<AudioChunk>? DataAvailable;

    public IReadOnlyList<AudioDeviceInfo> GetAvailableDevices() => [];

    public bool TryConnect(string deviceId, CancellationToken cancellationToken = default) => false;

    public Task DisconnectAsync() => Task.CompletedTask;

    public Task<bool> DisconnectIfConnectingAsync() => Task.FromResult(false);

    public void Dispose()
    {
        _ = StateChanged;
        _ = LevelChanged;
        _ = DataAvailable;
    }
}