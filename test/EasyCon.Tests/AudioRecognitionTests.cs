using EasyCon.Capture.Audio;
using System.Buffers.Binary;

namespace EasyCon.Tests;

[TestFixture]
public class AudioRecognitionTests
{
    [Test]
    public async Task PeakIsNonConsumingAndSurvivesMoreThanFifteenSecondsOfLowerScores()
    {
        AudioTestRig rig = new();
        using AudioRecognition recognition = rig.Open();
        Assert.That(recognition.Score, Is.Zero);
        rig.Feed(AudioTestRig.MakeSound(frequencyShift: 30));
        await AudioTestRig.UntilAsync(() => recognition.Score > 0);
        int first = recognition.Score;
        rig.Feed(rig.Sound, eraseAfterDelivery: true);
        await AudioTestRig.UntilAsync(() => recognition.Score == (int)Math.Floor(rig.ReferenceScore()));
        int peak = recognition.Score;
        Assert.That(peak, Is.GreaterThan(first));
        Assert.That(recognition.Score, Is.EqualTo(peak));
        for (int second = 0; second < 16; second++)
        {
            int polls = recognition.PollCompleted;
            rig.Feed(new byte[16000]);
            // Wait until a poll that starts after this feed has drained the bounded queue.
            await AudioTestRig.UntilAsync(() => recognition.PollCompleted >= polls + 2);
            Assert.That(recognition.Score, Is.EqualTo(peak));
        }
        Assert.That(rig.Time, Is.GreaterThan(AudioTestRig.Epoch + 15_000_000_000L));
    }

    [Test]
    public async Task ScriptAndDiagnosticMonitorShareTheSameIntegerScore()
    {
        AudioTestRig rig = new();
        using AudioRecognition recognition = rig.Open();
        using AudioMatchMonitor diagnostic = new(rig.Source, rig.Template, () => rig.ClockTicks);
        byte[] sound = AudioTestRig.MakeSound(frequencyShift: 30);
        AudioTemplateMatcher matcher = new(rig.Template, rig.Source.State.Format!);
        double rawPeak = 0;
        matcher.Append(sound, match => rawPeak = Math.Max(rawPeak, match.Score * 100));
        int expected = (int)Math.Floor(rawPeak);
        Assert.That(rawPeak, Is.GreaterThan(expected).And.LessThan(expected + 1));

        rig.Feed(sound);
        AudioMatchUpdate update = diagnostic.Poll();
        await AudioTestRig.UntilAsync(() => recognition.Score == expected);
        Assert.That(update.Score, Is.EqualTo(expected));
        Assert.That(recognition.Score, Is.EqualTo(update.Score));
        foreach (AudioMatchHit hit in update.Hits)
            Assert.That(hit.Score, Is.LessThanOrEqualTo(expected).And.GreaterThanOrEqualTo(hit.Threshold));
    }

    [Test]
    public async Task AudioBeforeLoadAndDelayedCallbacksCannotCompleteTheNewTemplate()
    {
        AudioTestRig rig = new();
        rig.Feed(rig.Sound);
        long oldTimestamp = rig.Time;
        using AudioRecognition recognition = rig.Open();
        rig.Source.Emit(new AudioChunk(oldTimestamp, rig.Source.State.Format!, rig.Sound, rig.Sound.Length) { Session = rig.Source.State });
        rig.Advance(300);
        rig.Source.Emit(rig.Sound); // First half precedes LOAD and must be trimmed.
        int polls = recognition.PollCompleted;
        await AudioTestRig.UntilAsync(() => recognition.PollCompleted >= polls + 2);
        Assert.That(recognition.Score, Is.Zero);
        rig.Feed(rig.Sound);
        await AudioTestRig.UntilAsync(() => recognition.Score > 98);
    }

    [Test]
    public async Task DisposedGenerationAndOldDevicePacketsCannotPolluteReload()
    {
        AudioTestRig rig = new();
        AudioRecognition old = rig.Open();
        Action<AudioChunk>? callbacks = rig.Source.SnapshotCallbacks();
        AudioCaptureState oldState = rig.Source.State;
        rig.Feed(rig.Sound);
        old.Dispose();
        rig.Source.Reconnect();
        using AudioRecognition next = rig.Open();
        rig.Advance(600);
        AudioChunk delayed = new(rig.Time, oldState.Format!, rig.Sound, rig.Sound.Length) { Session = oldState };
        callbacks?.Invoke(delayed);
        rig.Source.Emit(delayed);
        int polls = next.PollCompleted;
        await AudioTestRig.UntilAsync(() => next.PollCompleted >= polls + 2);
        Assert.That(next.Score, Is.Zero);
        rig.Feed(rig.Sound);
        await AudioTestRig.UntilAsync(() => next.Score > 98);
        Assert.That(rig.Source.Subscribers, Is.EqualTo(1));
    }

    [TestCase("disconnect")]
    [TestCase("reconnect")]
    [TestCase("invalid")]
    [TestCase("overflow")]
    [TestCase("stall")]
    [TestCase("identity")]
    public async Task InputFailuresAreTerminalAndNeverReturnAnOldHighScore(string fault)
    {
        AudioTestRig rig = new();
        using AudioRecognition recognition = rig.Open();
        rig.Feed(rig.Sound);
        await AudioTestRig.UntilAsync(() => recognition.Score > 98);
        rig.Advance(10);
        switch (fault)
        {
            case "disconnect": rig.Source.SetState(new(AudioCaptureStatus.Disconnected)); break;
            case "reconnect": rig.Source.Reconnect(); break;
            case "invalid": rig.Source.Emit([1]); break;
            case "overflow": rig.Source.Emit(new byte[48000]); break;
            case "stall": rig.Advance(1001); break;
            case "identity": rig.Source.Emit(new AudioChunk(rig.Time, rig.Source.State.Format!, new byte[160], 160)); break;
        }
        // invalid/overflow/identity 由后台消费者处理后才终结；先等订阅释放再断言，避免竞态。
        await AudioTestRig.UntilAsync(() => rig.Source.Subscribers == 0);
        Assert.Throws<InvalidOperationException>(() => _ = recognition.Score);
        rig.Source.Reconnect();
        Assert.Throws<InvalidOperationException>(() => _ = recognition.Score);
        Assert.That(rig.Source.StateSubscribers, Is.Zero);
        Assert.That(rig.Source.Disposed, Is.False);
    }

    [Test]
    public async Task InvalidSamplesFailOnTheBackgroundConsumerAndAreVisibleToTheReader()
    {
        AudioTestRig rig = new(new AudioFormat(8000, 1, 32, "float"));
        using AudioRecognition recognition = rig.Open();
        byte[] invalid = new byte[3200];
        BinaryPrimitives.WriteSingleLittleEndian(invalid, float.NaN);
        rig.Feed(invalid);
        await AudioTestRig.UntilAsync(() => rig.Source.Subscribers == 0);
        Assert.That(Assert.Throws<InvalidOperationException>(() => _ = recognition.Score)!.Message, Does.Contain("无效音频"));
    }

    [Test]
    public async Task CancellationReleasesOnlyOwnedListenersEvenBeforeTheWorkerStarts()
    {
        AudioTestRig rig = new();
        using AudioHistoryBuffer editor = new(rig.Source);
        using CancellationTokenSource stop = new();
        using AudioRecognition recognition = rig.Open(stop.Token);
        stop.Cancel();
        await AudioTestRig.UntilAsync(() => rig.Source.Subscribers == 1);
        Assert.Throws<OperationCanceledException>(() => _ = recognition.Score);
        recognition.Dispose();
        recognition.Dispose();
        Assert.That(rig.Source.StateSubscribers, Is.EqualTo(1));
        Assert.That(rig.Source.Disposed, Is.False);
    }
}