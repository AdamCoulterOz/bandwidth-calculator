using UnitsNet;

namespace BandwidthCalculator.Tests;

public sealed class NumericBoundaryTests
{
    // These inputs pass input validation: the refresh period is just longer than the
    // standard's blanking interval, and active height plus minimum blanking fits in int.
    // The derived per-line period is tiny, though, so the derived vertical blanking line
    // count (roughly 1.0e10 for CVT and 4.8e9 for RBv2) cannot be represented as an int
    // vertical total. INTERFACE.md documents ArgumentOutOfRangeException for
    // unrepresentable geometry, matching how CTA-861 OVT translates its overflow.
    [Theory]
    [InlineData(TimingStandard.Cvt, 1920, 1_000_000, 1818d)]
    [InlineData(TimingStandard.CvtReducedBlankingV2, 1920, 2_000_000, 2173d)]
    public void Calculate_rejects_derived_vertical_total_that_cannot_be_represented(
        TimingStandard timing,
        int horizontalPixels,
        int verticalPixels,
        double refreshRateHertz)
    {
        CalculationInput input = Input(timing, horizontalPixels, verticalPixels, refreshRateHertz);

        Assert.Throws<ArgumentOutOfRangeException>(() => Calculate(input));
    }

    // Controls: the existing normal 1920x1080 geometry, and lower heights at the same
    // boundary refresh rates whose derived vertical totals (roughly 2.0e9 and 1.9e9)
    // still fit below int.MaxValue. These must remain accepted.
    [Theory]
    [InlineData(TimingStandard.Cvt, 1920, 1080, 60d)]
    [InlineData(TimingStandard.CvtReducedBlankingV2, 1920, 1080, 60d)]
    [InlineData(TimingStandard.Cvt, 1920, 200_000, 1818d)]
    [InlineData(TimingStandard.CvtReducedBlankingV2, 1920, 800_000, 2173d)]
    public void Calculate_accepts_neighbouring_geometry_whose_derived_totals_fit(
        TimingStandard timing,
        int horizontalPixels,
        int verticalPixels,
        double refreshRateHertz)
    {
        CalculationResult result = Calculate(Input(timing, horizontalPixels, verticalPixels, refreshRateHertz));

        Assert.Equal(verticalPixels, result.Timing.VerticalActive);
        Assert.True(result.Timing.HorizontalTotal > result.Timing.HorizontalActive);
        Assert.True(result.Timing.VerticalTotal > result.Timing.VerticalActive);
        AssertPositiveFinite(result.Timing.PixelClock.Hertz);
        AssertPositiveFinite(result.Timing.HorizontalFrequency.Hertz);
        AssertPositiveFinite(result.Timing.FrameFrequency.Hertz);
        AssertPositiveFinite(result.Timing.FieldFrequency.Hertz);
        AssertPositiveFinite(result.Bandwidth.Maximum.BitsPerSecond);
        AssertPositiveFinite(result.Bandwidth.Line.BitsPerSecond);
        AssertPositiveFinite(result.Bandwidth.Active.BitsPerSecond);
        AssertPositiveFinite(result.Bandwidth.MinimumDsc.BitsPerSecond);
    }

    private static void AssertPositiveFinite(double value)
    {
        Assert.True(double.IsFinite(value), $"Expected a finite value but was {value}.");
        Assert.True(value > 0d, $"Expected a positive value but was {value}.");
    }

    private static CalculationInput Input(
        TimingStandard timing,
        int horizontalPixels,
        int verticalPixels,
        double refreshRateHertz) =>
        new(
            VerticalPixels: verticalPixels,
            HorizontalPixels: horizontalPixels,
            RefreshRate: Frequency.FromHertz(refreshRateHertz),
            ColorBitDepth: 10,
            ColorEncoding: ColorEncoding.Rgb,
            ChromaSubsampling: ChromaSubsampling.Cs444,
            Timing: timing);

    private static CalculationResult Calculate(CalculationInput input) =>
        global::BandwidthCalculator.BandwidthCalculator.Calculate(input);
}
