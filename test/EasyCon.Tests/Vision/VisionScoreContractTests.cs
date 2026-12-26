using EasyCon.Capture;
using OpenCvSharp;

namespace EasyCon.Tests.Vision;

/// <summary>
/// 锁定旧评分转换的当前行为（只读契约，不修改生产代码）：
/// <list type="bullet">
/// <item>浮点公式：<c>LegacyAlgorithmAdapter.ToLegacyFloat</c>（src/EasyCon.Capture/LegacyAlgorithmAdapter.cs:12-22）。</item>
/// <item>整数取整：<c>LegacyAlgorithmAdapter.ToLegacyInteger</c>（同文件 :24-29）——LegacyGui 截断、LegacyCli 向上取整。</item>
/// <item>失败方式：非有限值与未知 profile 抛 InvalidDataException；不支持的方法抛 NotSupportedException；整数转换是 checked。</item>
/// </list>
/// 旧 OpenCV 直连路径（<c>MatchFacts</c> + <c>ILExtLeg.Search</c> 的 <c>md *= 100</c>）需要原生 OpenCvSharp，
/// 只用合成 Mat 做断言，因此标记 <c>[Explicit]</c> + <c>[Category("Manual")]</c>，默认不跑。
/// </summary>
[TestFixture]
public sealed class VisionScoreContractTests
{
    /// <summary>差值族：<c>(1 - r) * 100</c>（LegacyAlgorithmAdapter.cs:17）。</summary>
    private static readonly SearchMethod[] DifferenceMethods = [SearchMethod.SqDiffNormed, SearchMethod.MaskedSqDiffNormed];

    /// <summary>相关族：<c>r * 100</c>（LegacyAlgorithmAdapter.cs:18）。</summary>
    private static readonly SearchMethod[] CorrelationMethods = [SearchMethod.CCorrNormed, SearchMethod.TesserDetect];

    /// <summary>系数族：<c>((r + 1) / 2.0) * 100</c>（LegacyAlgorithmAdapter.cs:19）。</summary>
    private static readonly SearchMethod[] CoefficientMethods =
        [SearchMethod.CCoeffNormed, SearchMethod.EdgeDetectXY, SearchMethod.EdgeDetectLaplacian];

    /// <summary>二进分数 r 的精确期望值（都可被 double 精确表示，避免浮点误差进入断言）。</summary>
    private static readonly (double Raw, double Difference, double Correlation, double Coefficient)[] FloatRows =
    [
        (-1.0, 200.0, -100.0, 0.0),
        (-0.5, 150.0, -50.0, 25.0),
        (-0.125, 112.5, -12.5, 43.75),
        (0.0, 100.0, 0.0, 50.0),
        (0.5, 50.0, 50.0, 75.0),
        (0.875, 12.5, 87.5, 93.75),
        (1.0, 0.0, 100.0, 100.0),
    ];

    /// <summary>整数期望值：Gui = 截断（朝零），Cli = 向上取整；负分不钳零、超 100 不钳顶。</summary>
    private static readonly (SearchMethod Method, double Raw, int Gui, int Cli)[] IntegerRows =
    [
        // 差值族 (1 - r) * 100
        (SearchMethod.SqDiffNormed, 0.129, 87, 88),
        (SearchMethod.MaskedSqDiffNormed, 0.129, 87, 88),
        (SearchMethod.SqDiffNormed, 0.999, 0, 1),
        (SearchMethod.MaskedSqDiffNormed, 0.999, 0, 1),
        (SearchMethod.SqDiffNormed, 1.0, 0, 0),
        (SearchMethod.MaskedSqDiffNormed, 1.0, 0, 0),
        (SearchMethod.SqDiffNormed, 0.0, 100, 100),
        (SearchMethod.MaskedSqDiffNormed, 0.0, 100, 100),
        (SearchMethod.SqDiffNormed, -1.0, 200, 200),
        (SearchMethod.MaskedSqDiffNormed, -1.0, 200, 200),
        (SearchMethod.SqDiffNormed, 1.2345, -23, -23),
        (SearchMethod.MaskedSqDiffNormed, 1.2345, -23, -23),
        (SearchMethod.SqDiffNormed, 1.0001, 0, 0),
        // 相关族 r * 100
        (SearchMethod.CCorrNormed, 0.129, 12, 13),
        (SearchMethod.TesserDetect, 0.129, 12, 13),
        (SearchMethod.CCorrNormed, 0.635, 63, 64),
        (SearchMethod.TesserDetect, 0.635, 63, 64),
        (SearchMethod.CCorrNormed, 0.121, 12, 13),
        (SearchMethod.CCorrNormed, -0.129, -12, -12),
        (SearchMethod.TesserDetect, -0.129, -12, -12),
        (SearchMethod.CCorrNormed, -0.005, 0, 0),
        (SearchMethod.CCorrNormed, 1.0, 100, 100),
        (SearchMethod.CCorrNormed, -1.0, -100, -100),
        (SearchMethod.CCorrNormed, 1.5, 150, 150),
        // 系数族 ((r + 1) / 2) * 100
        (SearchMethod.CCoeffNormed, 0.25, 62, 63),
        (SearchMethod.EdgeDetectXY, 0.25, 62, 63),
        (SearchMethod.EdgeDetectLaplacian, 0.25, 62, 63),
        (SearchMethod.CCoeffNormed, 0.999, 99, 100),
        (SearchMethod.CCoeffNormed, -0.999, 0, 1),
        (SearchMethod.CCoeffNormed, 1.0, 100, 100),
        (SearchMethod.CCoeffNormed, -1.0, 0, 0),
        (SearchMethod.CCoeffNormed, 0.0, 50, 50),
    ];

    /// <summary>适配器明确拒绝的方法（LegacyAlgorithmAdapter.cs:20 的 default 分支）。</summary>
    private static readonly SearchMethod[] UnsupportedMethods =
    [
        SearchMethod.SqDiff,
        SearchMethod.CCorr,
        SearchMethod.CCoeff,
        SearchMethod.StrictMatch,
        SearchMethod.StrictMatchRND,
        SearchMethod.OpacityDiff,
        SearchMethod.SimilarMatch,
        SearchMethod.EdgeDetectCanny,
        (SearchMethod)999,
    ];

    public static IEnumerable<TestCaseData> FloatCases()
    {
        foreach ((double raw, double difference, double correlation, double coefficient) in FloatRows)
        {
            foreach (SearchMethod method in DifferenceMethods)
                yield return new TestCaseData(method, raw, difference);
            foreach (SearchMethod method in CorrelationMethods)
                yield return new TestCaseData(method, raw, correlation);
            foreach (SearchMethod method in CoefficientMethods)
                yield return new TestCaseData(method, raw, coefficient);
        }
    }

    public static IEnumerable<TestCaseData> IntegerCases()
    {
        foreach ((SearchMethod method, double raw, int gui, int cli) in IntegerRows)
            yield return new TestCaseData(method, raw, gui, cli);
    }

    public static IEnumerable<TestCaseData> UnsupportedMethodCases()
    {
        foreach (SearchMethod method in UnsupportedMethods)
            yield return new TestCaseData(method);
    }

    public static IEnumerable<TestCaseData> NonFiniteCases()
    {
        yield return new TestCaseData(double.NaN);
        yield return new TestCaseData(double.PositiveInfinity);
        yield return new TestCaseData(double.NegativeInfinity);
    }

    public static IEnumerable<TestCaseData> OverflowCases()
    {
        yield return new TestCaseData(3_000_000_000.0);
        yield return new TestCaseData(1e300);
    }

    [TestCaseSource(nameof(FloatCases))]
    public void ToLegacyFloat_LocksPerMethodFormula(SearchMethod method, double raw, double expected)
    {
        RawMatchResult result = new(raw, default, method);
        Assert.That(LegacyAlgorithmAdapter.ToLegacyFloat(result), Is.EqualTo(expected));
    }

    [TestCaseSource(nameof(IntegerCases))]
    public void ToLegacyInteger_LocksTruncatingGuiAndCeilingCli(SearchMethod method, double raw, int expectedGui, int expectedCli)
    {
        RawMatchResult result = new(raw, default, method);
        Assert.Multiple(() =>
        {
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(result, LegacyCompatibilityProfile.LegacyGui), Is.EqualTo(expectedGui));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(result, LegacyCompatibilityProfile.LegacyCli), Is.EqualTo(expectedCli));
        });
    }

    [Test]
    public void GuiProfile_TruncatesTowardZero_AndIsNotRounding()
    {
        RawMatchResult half = new(0.635, default, SearchMethod.CCorrNormed);
        double value = LegacyAlgorithmAdapter.ToLegacyFloat(half);

        Assert.Multiple(() =>
        {
            Assert.That(value, Is.EqualTo(63.5));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(half, LegacyCompatibilityProfile.LegacyGui), Is.EqualTo(63));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(half, LegacyCompatibilityProfile.LegacyCli), Is.EqualTo(64));
            // 两种四舍五入都会得到 64：GUI 走的是截断，改成四舍五入会静默改变脚本阈值行为。
            Assert.That((int)Math.Round(value), Is.EqualTo(64), "ToEven 四舍五入应得 64；GUI 实测是截断 63");
            Assert.That((int)Math.Round(value, MidpointRounding.AwayFromZero), Is.EqualTo(64), "AwayFromZero 四舍五入应得 64；GUI 实测是截断 63");
        });
    }

    [Test]
    public void CliProfile_CeilsEvenWhenRoundingWouldGoDown()
    {
        RawMatchResult low = new(0.121, default, SearchMethod.CCorrNormed);
        double value = LegacyAlgorithmAdapter.ToLegacyFloat(low);

        Assert.Multiple(() =>
        {
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(low, LegacyCompatibilityProfile.LegacyCli), Is.EqualTo(13));
            Assert.That((int)Math.Round(value), Is.EqualTo(12), "四舍五入应得 12；CLI 实测是向上取整 13");
        });
    }

    [Test]
    public void NegativeFractionalFloats_TruncateTowardZeroInBothProfiles()
    {
        RawMatchResult negative = new(-0.129, default, SearchMethod.CCorrNormed);
        RawMatchResult tiny = new(-0.005, default, SearchMethod.CCorrNormed);

        Assert.Multiple(() =>
        {
            Assert.That(LegacyAlgorithmAdapter.ToLegacyFloat(negative), Is.EqualTo(-12.9).Within(1e-9));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(negative, LegacyCompatibilityProfile.LegacyGui), Is.EqualTo(-12));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(negative, LegacyCompatibilityProfile.LegacyCli), Is.EqualTo(-12));
            // 两条 profile 只在「正的、非整数」浮点上分叉；负值截断与向上取整都朝零。
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(tiny, LegacyCompatibilityProfile.LegacyGui), Is.Zero);
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(tiny, LegacyCompatibilityProfile.LegacyCli), Is.Zero);
        });
    }

    [Test]
    public void Scores_AreNotClampedToTheZeroToHundredRange()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(new(-1.0, default, SearchMethod.CCorrNormed), LegacyCompatibilityProfile.LegacyGui), Is.EqualTo(-100));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(new(1.5, default, SearchMethod.CCorrNormed), LegacyCompatibilityProfile.LegacyGui), Is.EqualTo(150));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(new(-1.0, default, SearchMethod.SqDiffNormed), LegacyCompatibilityProfile.LegacyGui), Is.EqualTo(200));
            Assert.That(LegacyAlgorithmAdapter.ToLegacyInteger(new(1.2345, default, SearchMethod.MaskedSqDiffNormed), LegacyCompatibilityProfile.LegacyGui), Is.LessThan(0));
        });
    }

    [TestCaseSource(nameof(NonFiniteCases))]
    public void NonFiniteScores_AreRejectedBeforeConversion(double raw)
    {
        RawMatchResult result = new(raw, default, SearchMethod.CCoeffNormed);

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidDataException>(() => LegacyAlgorithmAdapter.ToLegacyFloat(result));
            Assert.Throws<InvalidDataException>(() => LegacyAlgorithmAdapter.ToLegacyInteger(result, LegacyCompatibilityProfile.LegacyGui));
            Assert.Throws<InvalidDataException>(() => LegacyAlgorithmAdapter.ToLegacyInteger(result, LegacyCompatibilityProfile.LegacyCli));
        });
    }

    [TestCaseSource(nameof(UnsupportedMethodCases))]
    public void UnsupportedMethods_ThrowNotSupported(SearchMethod method)
    {
        RawMatchResult result = new(0.25, default, method);

        Assert.Multiple(() =>
        {
            Assert.Throws<NotSupportedException>(() => LegacyAlgorithmAdapter.ToLegacyFloat(result));
            Assert.Throws<NotSupportedException>(() => LegacyAlgorithmAdapter.ToLegacyInteger(result, LegacyCompatibilityProfile.LegacyGui));
        });
    }

    [Test]
    public void ConvertibleMethodSet_IsExhaustivelyKnown()
    {
        SearchMethod[] supported = [.. DifferenceMethods, .. CorrelationMethods, .. CoefficientMethods];
        List<string> mismatches = [];

        foreach (SearchMethod method in Enum.GetValues<SearchMethod>())
        {
            bool expected = supported.Contains(method);
            bool actual = true;
            try { _ = LegacyAlgorithmAdapter.ToLegacyFloat(new(0.25, default, method)); }
            catch (NotSupportedException) { actual = false; }
            if (actual != expected) mismatches.Add($"{method}: 期望可转换={expected}，实际={actual}");
        }

        Assert.That(mismatches, Is.Empty, "SearchMethod 增删成员时必须同步 LegacyAlgorithmAdapter 的公式表与本测试的期望集合");
    }

    [TestCase((LegacyCompatibilityProfile)99)]
    [TestCase((LegacyCompatibilityProfile)(-1))]
    public void UnknownCompatibilityProfile_IsRejected(LegacyCompatibilityProfile profile)
    {
        RawMatchResult result = new(0.5, default, SearchMethod.CCoeffNormed);
        Assert.Throws<InvalidDataException>(() => LegacyAlgorithmAdapter.ToLegacyInteger(result, profile));
    }

    [TestCaseSource(nameof(OverflowCases))]
    public void IntegerConversion_IsCheckedAndThrowsOnOverflow(double raw)
    {
        RawMatchResult result = new(raw, default, SearchMethod.CCorrNormed);

        Assert.Multiple(() =>
        {
            Assert.Throws<OverflowException>(() => LegacyAlgorithmAdapter.ToLegacyInteger(result, LegacyCompatibilityProfile.LegacyGui));
            Assert.Throws<OverflowException>(() => LegacyAlgorithmAdapter.ToLegacyInteger(result, LegacyCompatibilityProfile.LegacyCli));
        });
    }

    /// <summary>
    /// 旧 OpenCV 直连路径（MatchFacts.cs:40-55 归一化到 0..1，Search.cs:122 再乘 100）在完全一致/完全反向
    /// 模板上必须与适配器一致。需要原生 OpenCvSharp，因此默认不跑；只用合成 Mat，不接触采集设备。
    /// </summary>
    [Test]
    [Explicit("需要原生 OpenCvSharp；只用合成 Mat，不接触采集设备")]
    [Category("Manual")]
    public void LegacyOpenCvPath_AgreesWithAdapterAtPerfectAndInverseCorrelation()
    {
        using Mat template = Pattern();
        using Mat frame = new(64, 64, MatType.CV_8UC3, Scalar.All(71));
        using (Mat target = new(frame, new Rect(8, 8, 16, 12))) template.CopyTo(target);
        // 反向帧与模板同尺寸 → 结果图 1×1，max 就是这一处反向相关值，不会被背景的其它位置抬上去。
        using Mat inverseFrame = Pattern(inverse: true);

        foreach (SearchMethod method in new[] { SearchMethod.SqDiffNormed, SearchMethod.CCorrNormed, SearchMethod.CCoeffNormed })
        {
            _ = MatchFacts.MatchTemplate(frame, template, method, out double degree);
            Assert.That(degree * 100, Is.EqualTo(100).Within(1e-3), $"{method} 完全一致模板应得 100");

            // 适配器吃的是原始相关值：差值族完美匹配 r = 0，相关/系数族完美匹配 r = 1。
            double perfectRaw = method == SearchMethod.SqDiffNormed ? 0.0 : 1.0;
            Assert.That(LegacyAlgorithmAdapter.ToLegacyFloat(new(perfectRaw, default, method)), Is.EqualTo(100));
        }

        _ = MatchFacts.MatchTemplate(inverseFrame, template, SearchMethod.CCoeffNormed, out double inverseDegree);
        Assert.That(inverseDegree * 100, Is.EqualTo(0).Within(1e-3), "完全反向模板的相关系数应为 -1 → ((r+1)/2)*100 = 0 分");
        Assert.That(LegacyAlgorithmAdapter.ToLegacyFloat(new(-1.0, default, SearchMethod.CCoeffNormed)), Is.EqualTo(0));
    }

    /// <summary>透明匹配走 MatchFacts.MatchTemplateMasked（MatchFacts.cs:11-19），公式同为 (1 - min) * 100。</summary>
    [Test]
    [Explicit("需要原生 OpenCvSharp；只用合成 Mat，不接触采集设备")]
    [Category("Manual")]
    public void LegacyMaskedPath_UsesTheSameDifferenceFormula()
    {
        using Mat template = Pattern();
        using Mat mask = new(12, 16, MatType.CV_8UC1, Scalar.All(255));
        using Mat frame = new(64, 64, MatType.CV_8UC3, Scalar.All(71));
        using (Mat target = new(frame, new Rect(8, 8, 16, 12))) template.CopyTo(target);

        _ = MatchFacts.MatchTemplateMasked(frame, template, mask, out double degree);

        Assert.That(degree * 100, Is.EqualTo(100).Within(1e-3));
        Assert.That(LegacyAlgorithmAdapter.ToLegacyFloat(new(0.0, default, SearchMethod.MaskedSqDiffNormed)), Is.EqualTo(100));
    }

    private static Mat Pattern(bool inverse = false)
    {
        Mat image = new(12, 16, MatType.CV_8UC3);
        Random random = new(71);
        for (int y = 0; y < 12; y++)
            for (int x = 0; x < 16; x++)
            {
                byte value = (byte)random.Next(20, 230);
                if (inverse) value = (byte)(255 - value);
                image.Set(y, x, new Vec3b(value, value, value));
            }
        return image;
    }
}