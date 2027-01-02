using EasyCon.Capture;
using EasyCon.Core.Maa;
using OpenCvSharp;
using System.Diagnostics;
using System.Text.Json;

namespace EasyCon.Tests.Maa;

/// <summary>
/// 识图延迟分段基准（手动运行）：dotnet test test/EasyCon.Tests --filter "FullyQualifiedName~MaaRecognitionLatencyTests"
/// 量化 PNG 编解码、Maa 任务往返与完整 MatchImage 路径的各段开销，优化前后对照。
/// </summary>
[TestFixture]
[Explicit("Performance benchmark; run manually with the filter above.")]
[Category("Manual")]
public sealed class MaaRecognitionLatencyTests
{
    private string _root = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "maa-latency-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "ImgLabel"));
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    [Test]
    public void SegmentLatency_NoiseFrame_SmallTemplate()
    {
        using Mat template = NoiseTemplate(64, 48);
        SaveLabel(template, roiWidth: 320, roiHeight: 240);
        LabelGeneration generation = ConvertLabels();
        using Mat frame = NoiseFrame();
        using (Mat target = new(frame, new Rect(30, 20, 64, 48))) template.CopyTo(target);
        byte[] png = frame.ToBytes(".png");
        ImgLabel label = ImgLabel.Load(Path.Combine(_root, "ImgLabel", "sample.IL"));
        MaaLabelEntry entry = generation.Labels["sample"];

        using MaaRecognitionSession session = new(generation.Directory, generation.Labels);
        using MaaVisionService service = new(generation);

        Report("PNG encode 1920x1080", () => frame.ToBytes(".png"));
        Report("PNG decode 1920x1080", () => Cv2.ImDecode(png, ImreadModes.Color));
        Report("SHA256(png)", () => System.Security.Cryptography.SHA256.HashData(png));
        Report("Direct OpenCV (LegacyTemplateMatcher)", () => LegacyTemplateMatcher.Match(label, frame));
        Report("Maa DirectHit via PNG", () => session.RecognizeAsync(
            new("DirectHit", "{}", png, "bench", null, generation.Id), default).GetAwaiter().GetResult());
        Report("Maa DirectHit via raw Mat", () => session.RecognizeAsync(
            new("DirectHit", "{}", default, "bench", null, generation.Id, frame), default).GetAwaiter().GetResult());
        Report("Maa native TemplateMatch via PNG", () => session.RecognizeAsync(
            new(entry.NativeType!, entry.NativeParameters!, png, "bench", null, generation.Id), default).GetAwaiter().GetResult());
        Report("Maa native TemplateMatch via raw", () => session.RecognizeAsync(
            new(entry.NativeType!, entry.NativeParameters!, default, "bench", null, generation.Id, frame), default).GetAwaiter().GetResult());
        Report("Maa compat Custom via PNG", () => session.RecognizeAsync(
            new(entry.CompatType, entry.CompatParameters, png, "bench", null, generation.Id), default).GetAwaiter().GetResult());
        Report("Maa compat Custom via raw", () => session.RecognizeAsync(
            new(entry.CompatType, entry.CompatParameters, default, "bench", null, generation.Id, frame), default).GetAwaiter().GetResult());
        Report("Full MatchImage via PNG", () => service.MatchImage("sample", png));
        Report("Full MatchImage via Mat", () => service.MatchImage("sample", frame));
    }

    private static void Report(string name, Action action, int iterations = 20)
    {
        for (int i = 0; i < 3; i++) action();
        double[] samples = new double[iterations];
        for (int i = 0; i < iterations; i++)
        {
            long start = Stopwatch.GetTimestamp();
            action();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(samples);
        TestContext.Out.WriteLine($"{name,-42} median {samples[iterations / 2],8:F2} ms   p90 {samples[(int)(iterations * 0.9)],8:F2} ms");
    }

    private static Mat NoiseFrame()
    {
        Mat frame = new(1080, 1920, MatType.CV_8UC3);
        Random random = new(42);
        byte[] noise = new byte[1920 * 1080 * 3];
        random.NextBytes(noise);
        System.Runtime.InteropServices.Marshal.Copy(noise, 0, frame.Data, noise.Length);
        return frame;
    }

    private static Mat NoiseTemplate(int width, int height)
    {
        Mat template = new(height, width, MatType.CV_8UC3);
        Random random = new(71);
        byte[] noise = new byte[width * height * 3];
        random.NextBytes(noise);
        System.Runtime.InteropServices.Marshal.Copy(noise, 0, template.Data, noise.Length);
        return template;
    }

    private void SaveLabel(Mat template, int roiWidth, int roiHeight)
    {
        ImgLabel label = new()
        {
            searchMethod = SearchMethod.CCoeffNormed,
            ImgBase64 = Convert.ToBase64String(template.ToBytes(".png")),
            RangeX = 30,
            RangeY = 20,
            RangeWidth = roiWidth,
            RangeHeight = roiHeight,
            TargetWidth = template.Width,
            TargetHeight = template.Height,
        };
        File.WriteAllText(Path.Combine(_root, "ImgLabel", "sample.IL"), JsonSerializer.Serialize(label));
    }

    private LabelGeneration ConvertLabels()
        => MaaLabelConverter.Build(LegacyLabelCatalog.FromParents(_root), Path.Combine(_root, "cache"), LegacyCompatibilityProfile.LegacyGui).Generation!;
}