using System.Globalization;
using System.Text;
using UnitsNet;

namespace BandwidthCalculator.Tests;

// Pixel-clock quantization at the exact 1 kHz grid for CVT reduced blanking v2/v3.
//
// Assumptions are limited to what the repository source and documentation state:
// - DisplayTimingCalculator.CalculateCvt rounds the RBv2 pixel clock DOWN to a 0.001 MHz
//   (1 kHz) step and the RBv3 pixel clock UP to the same step. These tests rely only on
//   that step and direction. They assert no other standards facts.
// - With an integer requested rate R and no 1000/1001 inference, the unrounded clock is
//   exactly R * HorizontalTotal * VerticalTotal Hz. The oracle therefore uses exact integer
//   arithmetic on the RETURNED totals: floor (RBv2) or ceiling (RBv3) of R*HT*VT / 1000 kHz.
//   When R*HT*VT is a multiple of 1000, the clock is already on the grid, so neither
//   rounding direction may move it.
// - For an RBv2 1000/1001 rate, CONTEXT.md and INTERFACE.md describe nominal integer N with
//   1000/1001 applied to the clock, while blanking uses N. The clock is then
//   N*HT*VT*1000/1001 Hz, so the oracle is floor(N*HT*VT / 1001) kHz.
// - Fractional requested rates use a decimal oracle: rate * HT * VT Hz is exact in decimal.
// - Pinned totals are hand-derived from the source constants: 80-pixel default horizontal
//   blank, 460 us minimum vertical blank, and a 15-line (1 + 8 + 6) minimum. In rational form
//   that is VBlank = floor(460*V*R / (1_000_000 - 460*R)) + 1, never less than 15. No pinned
//   case lies near an integer boundary of that ratio.
//
// Why the predicted-red cases fail today: the code forms the double nearest to R*HT*VT/1e6
// MHz and divides it by the double nearest to 0.001 (which is slightly above 0.001). For an
// exact-grid clock X kHz, the correctly rounded quotient can land one ulp below X (Floor then
// loses 1 kHz) or one ulp above X (Ceiling then gains 1 kHz).
public sealed class ClockQuantizationBoundaryTests
{
    private const TimingStandard RbV2 = TimingStandard.CvtReducedBlankingV2;
    private const TimingStandard RbV3 = TimingStandard.CvtReducedBlankingV3;

    // PREDICTED RED (4 rows). Each row is an exact-grid clock that today's binary arithmetic
    // pushes across the grid point in the direction the standard's rounding then exposes.
    //  - 1920x1080@50: 50*2000*1106 = 110,600,000 Hz. The double 110.6 is about
    //    110.599999999999994; dividing by the double 0.001 rounds to 110599.99999999998545,
    //    and Floor returns 110,599 kHz.
    //  - 3440x1440@50: 50*3520*1474 = 259,424,000 Hz. The quotient rounds to 259424 - 2^-35,
    //    and Floor returns 259,423 kHz.
    //  - 1920x1024@120 RBv3: 120*2000*1084 = 260,160,000 Hz. The double 260.16 rounds up and
    //    the quotient rounds to 260160 + 2^-35, so Ceiling returns 260,161 kHz.
    [Theory]
    [InlineData(RbV2, RefreshRateConvention.Automatic, 1920, 1080, 50, 2000, 1106, 110_600L)]
    [InlineData(RbV2, RefreshRateConvention.Exact, 1920, 1080, 50, 2000, 1106, 110_600L)]
    [InlineData(RbV2, RefreshRateConvention.Exact, 3440, 1440, 50, 3520, 1474, 259_424L)]
    [InlineData(RbV3, RefreshRateConvention.Automatic, 1920, 1024, 120, 2000, 1084, 260_160L)]
    public void Exact_kilohertz_grid_clock_is_neither_lost_nor_gained(
        TimingStandard timing,
        RefreshRateConvention convention,
        int horizontalPixels,
        int verticalPixels,
        int rateHz,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        long expectedKilohertz) =>
        AssertExactGridCase(
            timing,
            convention,
            horizontalPixels,
            verticalPixels,
            rateHz,
            expectedHorizontalTotal,
            expectedVerticalTotal,
            expectedKilohertz);

    // CONTROL, predicted green (4 rows). These are the same exact-grid rasters, plus the
    // existing 1920x1080@60 RBv3 vector, where today's binary error falls on the harmless side
    // (or is zero) for that standard's rounding direction. A fix must keep them exact.
    [Theory]
    [InlineData(RbV3, RefreshRateConvention.Automatic, 1920, 1080, 50, 2000, 1106, 110_600L)]
    [InlineData(RbV3, RefreshRateConvention.Automatic, 3440, 1440, 50, 3520, 1474, 259_424L)]
    [InlineData(RbV2, RefreshRateConvention.Automatic, 1920, 1024, 120, 2000, 1084, 260_160L)]
    [InlineData(RbV3, RefreshRateConvention.Automatic, 1920, 1080, 60, 2000, 1111, 133_320L)]
    public void Exact_kilohertz_grid_controls_keep_the_exact_clock(
        TimingStandard timing,
        RefreshRateConvention convention,
        int horizontalPixels,
        int verticalPixels,
        int rateHz,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        long expectedKilohertz) =>
        AssertExactGridCase(
            timing,
            convention,
            horizontalPixels,
            verticalPixels,
            rateHz,
            expectedHorizontalTotal,
            expectedVerticalTotal,
            expectedKilohertz);

    // CONTROL, predicted green (2 rows). Integer-rate clocks that are off the grid must still be
    // rounded in the source's direction:
    // 68,540,400 Hz -> floor 68,540 kHz; 234,590,400 Hz -> ceiling 234,591 kHz.
    [Theory]
    [InlineData(RbV2, 1366, 768, 60, 1446, 790, 68_540L)]
    [InlineData(RbV3, 2560, 1440, 60, 2640, 1481, 234_591L)]
    public void Off_grid_integer_rate_clock_follows_the_source_rounding_direction(
        TimingStandard timing,
        int horizontalPixels,
        int verticalPixels,
        int rateHz,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        long expectedKilohertz)
    {
        DisplayTiming result = Resolve(timing, horizontalPixels, verticalPixels, rateHz, RefreshRateConvention.Exact);

        Assert.Equal(expectedHorizontalTotal, result.HorizontalTotal);
        Assert.Equal(expectedVerticalTotal, result.VerticalTotal);
        long rasterHz = checked((long)rateHz * result.HorizontalTotal * result.VerticalTotal);
        Assert.NotEqual(0L, rasterHz % 1000L);
        Assert.Equal(expectedKilohertz, RoundToSourceStep(timing, rasterHz, 1000L));
        AssertReturnedKilohertz(expectedKilohertz, result.PixelClock);
    }

    // CONTROL, predicted green (8 rows). Legitimate clocks only 2.212 Hz or 0.2212 Hz from a
    // grid point must not be snapped onto it. At 1920x1080 (totals 2000x1106):
    //   49.999999  Hz -> 110,599,997.788  Hz; 50.000001  Hz -> 110,600,002.212  Hz
    //   49.9999999 Hz -> 110,599,999.7788 Hz; 50.0000001 Hz -> 110,600,000.2212 Hz
    // These rows catch a fix that adds a near-integer tolerance instead of exact arithmetic.
    [Theory]
    [InlineData(RbV2, "49.999999", 110_599L)]
    [InlineData(RbV3, "49.999999", 110_600L)]
    [InlineData(RbV2, "50.000001", 110_600L)]
    [InlineData(RbV3, "50.000001", 110_601L)]
    [InlineData(RbV2, "49.9999999", 110_599L)]
    [InlineData(RbV3, "49.9999999", 110_600L)]
    [InlineData(RbV2, "50.0000001", 110_600L)]
    [InlineData(RbV3, "50.0000001", 110_601L)]
    public void Small_fractional_rate_clock_is_not_snapped_onto_the_kilohertz_grid(
        TimingStandard timing,
        string rateHzText,
        long expectedKilohertz)
    {
        decimal rateHz = decimal.Parse(rateHzText, NumberStyles.Float, CultureInfo.InvariantCulture);
        DisplayTiming result = Resolve(timing, 1920, 1080, (double)rateHz, RefreshRateConvention.Exact);

        Assert.Equal(2000, result.HorizontalTotal);
        Assert.Equal(1106, result.VerticalTotal);
        decimal exactKilohertz = rateHz * result.HorizontalTotal * result.VerticalTotal / 1000m;
        decimal distanceToGridHz = Math.Min(
            exactKilohertz - decimal.Floor(exactKilohertz),
            decimal.Ceiling(exactKilohertz) - exactKilohertz) * 1000m;
        Assert.True(distanceToGridHz >= 0.1m, $"Fixture must be off-grid by at least 0.1 Hz; was {distanceToGridHz} Hz.");
        long oracle = (long)(timing == RbV2 ? decimal.Floor(exactKilohertz) : decimal.Ceiling(exactKilohertz));
        Assert.Equal(expectedKilohertz, oracle);
        AssertReturnedKilohertz(expectedKilohertz, result.PixelClock);
    }

    // CONTROL, predicted green (3 rows). RBv2 1000/1001 rates use nominal-rate blanking and a
    // floored N*HT*VT/1001 kHz clock:
    //   60*2000*1111 = 133,320,000 -> 133,186 rem 814
    //   60*4176*2222 = 556,744,320 -> 556,188 rem 132
    //   24*3920*2185 = 205,564,800 -> 205,359 rem 441
    [Theory]
    [InlineData(1920, 1080, 59.94d, RefreshRateConvention.Automatic, 60, 2000, 1111, 133_186L)]
    [InlineData(4096, 2160, 60d, RefreshRateConvention.VideoOptimized, 60, 4176, 2222, 556_188L)]
    [InlineData(3840, 2160, 23.976d, RefreshRateConvention.Automatic, 24, 3920, 2185, 205_359L)]
    public void Rbv2_video_fraction_clock_floors_the_nominal_raster_over_1001(
        int horizontalPixels,
        int verticalPixels,
        double requestedRateHz,
        RefreshRateConvention convention,
        int nominalRateHz,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        long expectedKilohertz)
    {
        DisplayTiming result = Resolve(RbV2, horizontalPixels, verticalPixels, requestedRateHz, convention);

        Assert.Equal(expectedHorizontalTotal, result.HorizontalTotal);
        Assert.Equal(expectedVerticalTotal, result.VerticalTotal);
        long nominalRaster = checked((long)nominalRateHz * result.HorizontalTotal * result.VerticalTotal);
        Assert.NotEqual(0L, nominalRaster % 1001L);
        Assert.Equal(expectedKilohertz, nominalRaster / 1001L);
        AssertReturnedKilohertz(expectedKilohertz, result.PixelClock);
    }

    // PREDICTED RED. This bounded sweep covers 2 standards x 21 common sizes x 15 integer rates =
    // 630 Exact-convention cases and uses only the exact-grid subset. It includes the
    // hand-verified RBv2 1920x1080@50 and 3440x1440@50 failures. The failure message lists every
    // grid case that lost or gained a kilohertz.
    [Fact]
    public void Integer_rate_sweep_exact_grid_cases_keep_the_exact_kilohertz()
    {
        SweepCase[] grid = Sweep.Value.Where(sweepCase => sweepCase.IsExactGrid).ToArray();
        Assert.NotEmpty(grid);

        SweepCase[] failures = grid.Where(sweepCase => !sweepCase.Holds).ToArray();
        Assert.True(failures.Length == 0, Report("exact-grid sweep cases moved off the exact clock", failures, grid.Length));
    }

    // CONTROL, predicted green. This covers the same sweep's off-grid subset. Each case has
    // fractional kHz of at least 0.001, so binary error cannot cross a grid point, and the source
    // direction must apply.
    [Fact]
    public void Integer_rate_sweep_off_grid_cases_follow_the_source_rounding_direction()
    {
        SweepCase[] offGrid = Sweep.Value.Where(sweepCase => !sweepCase.IsExactGrid).ToArray();
        Assert.NotEmpty(offGrid);

        SweepCase[] failures = offGrid.Where(sweepCase => !sweepCase.Holds).ToArray();
        Assert.True(failures.Length == 0, Report("off-grid sweep cases were rounded incorrectly", failures, offGrid.Length));
    }

    private static readonly (int Horizontal, int Vertical)[] SweepSizes =
    [
        (1280, 720), (1280, 800), (1280, 1024), (1360, 768), (1366, 768), (1440, 900), (1600, 900),
        (1600, 1200), (1680, 1050), (1920, 1080), (1920, 1200), (2048, 1080), (2560, 1080), (2560, 1440),
        (2560, 1600), (3440, 1440), (3840, 1600), (3840, 2160), (4096, 2160), (5120, 2160), (5120, 2880),
    ];

    private static readonly int[] SweepRatesHz = [24, 25, 30, 48, 50, 60, 72, 75, 90, 100, 120, 144, 165, 200, 240];

    private static readonly Lazy<IReadOnlyList<SweepCase>> Sweep = new(RunSweep);

    private static IReadOnlyList<SweepCase> RunSweep()
    {
        List<SweepCase> cases = [];
        foreach (TimingStandard timing in new[] { RbV2, RbV3 })
        foreach ((int horizontal, int vertical) in SweepSizes)
        foreach (int rateHz in SweepRatesHz)
        {
            DisplayTiming result = Resolve(timing, horizontal, vertical, rateHz, RefreshRateConvention.Exact);
            long rasterHz = checked((long)rateHz * result.HorizontalTotal * result.VerticalTotal);
            (long returnedKilohertz, double offsetHz) = NearestKilohertz(result.PixelClock);
            cases.Add(new SweepCase(
                timing,
                horizontal,
                vertical,
                rateHz,
                result.HorizontalTotal,
                result.VerticalTotal,
                rasterHz,
                RoundToSourceStep(timing, rasterHz, 1000L),
                returnedKilohertz,
                offsetHz));
        }

        return cases;
    }

    private static void AssertExactGridCase(
        TimingStandard timing,
        RefreshRateConvention convention,
        int horizontalPixels,
        int verticalPixels,
        int rateHz,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        long expectedKilohertz)
    {
        DisplayTiming result = Resolve(timing, horizontalPixels, verticalPixels, rateHz, convention);

        Assert.Equal(expectedHorizontalTotal, result.HorizontalTotal);
        Assert.Equal(expectedVerticalTotal, result.VerticalTotal);
        long rasterHz = checked((long)rateHz * result.HorizontalTotal * result.VerticalTotal);
        Assert.Equal(0L, rasterHz % 1000L);
        Assert.Equal(expectedKilohertz, rasterHz / 1000L);
        AssertReturnedKilohertz(expectedKilohertz, result.PixelClock);
    }

    private static void AssertReturnedKilohertz(long expectedKilohertz, Frequency pixelClock)
    {
        (long returnedKilohertz, double offsetHz) = NearestKilohertz(pixelClock);
        Assert.True(
            Math.Abs(offsetHz) < 1d,
            $"Pixel clock {(double)pixelClock.Hertz:R} Hz is not on the 1 kHz grid.");
        Assert.Equal(expectedKilohertz, returnedKilohertz);
    }

    private static (long Kilohertz, double OffsetHz) NearestKilohertz(Frequency pixelClock)
    {
        double hertz = (double)pixelClock.Hertz;
        double kilohertz = Math.Round(hertz / 1000d, MidpointRounding.AwayFromZero);
        return (checked((long)kilohertz), hertz - kilohertz * 1000d);
    }

    private static long RoundToSourceStep(TimingStandard timing, long numerator, long denominator) =>
        timing switch
        {
            RbV2 => numerator / denominator,
            RbV3 => (numerator + denominator - 1L) / denominator,
            _ => throw new ArgumentOutOfRangeException(nameof(timing)),
        };

    private static string Report(string heading, IReadOnlyCollection<SweepCase> failures, int total)
    {
        StringBuilder builder = new();
        builder.AppendLine($"{failures.Count} of {total} {heading}:");
        foreach (SweepCase failure in failures)
            builder.AppendLine("  " + failure.Describe());
        return builder.ToString();
    }

    private static DisplayTiming Resolve(
        TimingStandard timing,
        int horizontalPixels,
        int verticalPixels,
        double rateHz,
        RefreshRateConvention convention) =>
        global::BandwidthCalculator.BandwidthCalculator.Calculate(
            new CalculationInput(
                VerticalPixels: verticalPixels,
                HorizontalPixels: horizontalPixels,
                RefreshRate: Frequency.FromHertz(rateHz),
                ColorBitDepth: 8,
                ColorEncoding: ColorEncoding.Rgb,
                ChromaSubsampling: ChromaSubsampling.Cs444,
                Timing: timing,
                RefreshRateConvention: convention)).Timing;

    private sealed record SweepCase(
        TimingStandard Timing,
        int HorizontalPixels,
        int VerticalPixels,
        int RateHz,
        int HorizontalTotal,
        int VerticalTotal,
        long RasterHz,
        long ExpectedKilohertz,
        long ReturnedKilohertz,
        double ReturnedOffsetHz)
    {
        public bool IsExactGrid => RasterHz % 1000L == 0L;

        // Source constants: RBv2 keeps one-pixel width with an 80-pixel blank; RBv3 uses 8-pixel
        // cells with its default 80-pixel blank.
        private int SourceHorizontalTotal => Timing == RbV2
            ? HorizontalPixels + 80
            : HorizontalPixels / 8 * 8 + 80;

        public bool Holds =>
            HorizontalTotal == SourceHorizontalTotal &&
            VerticalTotal > VerticalPixels &&
            Math.Abs(ReturnedOffsetHz) < 1d &&
            ReturnedKilohertz == ExpectedKilohertz;

        public string Describe() =>
            $"{(Timing == RbV2 ? "RBv2" : "RBv3")} {HorizontalPixels}x{VerticalPixels}@{RateHz} Hz " +
            $"totals {HorizontalTotal}x{VerticalTotal} (expected HT {SourceHorizontalTotal}): raster {RasterHz} Hz, " +
            $"expected {ExpectedKilohertz} kHz, returned {ReturnedKilohertz} kHz (grid offset {ReturnedOffsetHz:R} Hz)";
    }
}

// CTA-861 OVT Automatic refresh convention.
//
// Models.cs documents Automatic as "uses the supplied rate exactly unless it is recognisable as
// a standard 1000/1001 video rate supported by the selected timing standard", and Exact as "uses
// the supplied rate exactly". An ordinary integer request is not a standard 1000/1001 rate, so
// Automatic must resolve exactly as Exact does. The oracle is that metamorphic equality plus an
// independent check that an integer nominal rate yields that exact frame rate.
//
// The InputValidator accepts every row here. OVT is progressive-only, the width is a multiple of
// 8, the rate is below 1 / 460 us (about 2173.9 Hz), and the nominal rate is an integer.
//
// Today's TryInferAnyIntegerVideoNominal accepts any nominal N with |rate - N*1000/1001| <= 0.001
// Hz. So 1000 Hz becomes 1001 x 1000/1001, 2000 Hz becomes 2002 x 1000/1001, and the 0.001 Hz
// tolerance also captures 999 Hz (1000 x 1000/1001 = 999.000999) and 1001 Hz
// (1002 x 1000/1001 = 1000.999001). Blanking is then computed for the wrong nominal.
public sealed class OvtAutomaticRefreshConventionTests
{
    // PREDICTED RED (6 rows). For 1000 and 2000 Hz the reported frame rate still comes out
    // integer, so the totals comparison fails. Hand-derived lower bounds give Exact VT 889 at
    // 640x480, 1334 at 1280x720, and 2000 at 1920x1080, against Automatic minimums of 890,
    // 1335, and 2002. For 999 and 1001 Hz the frame-rate check fails first (by about 0.000999 Hz).
    [Theory]
    [InlineData(640, 480, 1000)]
    [InlineData(1280, 720, 1000)]
    [InlineData(1920, 1080, 1000)]
    [InlineData(640, 480, 2000)]
    [InlineData(640, 480, 999)]
    [InlineData(640, 480, 1001)]
    public void Automatic_integer_rate_near_a_multiple_of_1000_Hz_matches_Exact(
        int horizontalPixels,
        int verticalPixels,
        int rateHz) =>
        AssertAutomaticMatchesExact(horizontalPixels, verticalPixels, rateHz);

    // CONTROL, predicted green (4 rows). These ordinary integer rates are already resolved
    // exactly today.
    [Theory]
    [InlineData(1920, 1080, 60)]
    [InlineData(3840, 2160, 120)]
    [InlineData(1280, 720, 50)]
    [InlineData(640, 480, 500)]
    public void Automatic_ordinary_integer_rate_controls_match_Exact(
        int horizontalPixels,
        int verticalPixels,
        int rateHz) =>
        AssertAutomaticMatchesExact(horizontalPixels, verticalPixels, rateHz);

    // CONTROL, predicted green (5 rows). Standard 1000/1001 requests must still be recognised as
    // fractional. Automatic(requested) must equal VideoOptimized(nominal), share the integer
    // nominal's totals, scale its clock by exactly 1000/1001, and report nominal*1000/1001 Hz.
    // That includes 1,000,000/1001 Hz, so a fix cannot simply stop recognising nominal 1000.
    [Theory]
    [InlineData(3840, 2160, 59.94d, 60)]
    [InlineData(3840, 2160, 60000d / 1001d, 60)]
    [InlineData(1920, 1080, 23.976d, 24)]
    [InlineData(1920, 1080, 119.88d, 120)]
    [InlineData(640, 480, 1_000_000d / 1001d, 1000)]
    public void Automatic_standard_video_fraction_controls_remain_fractional(
        int horizontalPixels,
        int verticalPixels,
        double requestedRateHz,
        int nominalRateHz)
    {
        DisplayTiming automatic = Ovt(horizontalPixels, verticalPixels, requestedRateHz, RefreshRateConvention.Automatic);
        DisplayTiming videoOptimized = Ovt(horizontalPixels, verticalPixels, nominalRateHz, RefreshRateConvention.VideoOptimized);
        DisplayTiming integerNominal = Ovt(horizontalPixels, verticalPixels, nominalRateHz, RefreshRateConvention.Exact);

        double expectedFrameHz = nominalRateHz * 1000d / 1001d;
        Assert.InRange((double)automatic.FrameFrequency.Hertz, expectedFrameHz - 1e-6d, expectedFrameHz + 1e-6d);
        Assert.Equal(Shape(videoOptimized), Shape(automatic));
        Assert.Equal(
            (integerNominal.HorizontalTotal, integerNominal.VerticalTotal),
            (automatic.HorizontalTotal, automatic.VerticalTotal));

        double scaledFractionalClock = (double)automatic.PixelClock.Hertz * 1001d;
        double scaledIntegerClock = (double)integerNominal.PixelClock.Hertz * 1000d;
        Assert.True(
            Math.Abs(scaledFractionalClock - scaledIntegerClock) <= scaledIntegerClock * 1e-12d,
            $"Fractional clock {(double)automatic.PixelClock.Hertz:R} Hz is not 1000/1001 of {(double)integerNominal.PixelClock.Hertz:R} Hz.");
    }

    private static void AssertAutomaticMatchesExact(int horizontalPixels, int verticalPixels, int rateHz)
    {
        DisplayTiming exact = Ovt(horizontalPixels, verticalPixels, rateHz, RefreshRateConvention.Exact);
        DisplayTiming automatic = Ovt(horizontalPixels, verticalPixels, rateHz, RefreshRateConvention.Automatic);

        // Independent oracle: an integer nominal OVT rate produces exactly that frame rate.
        Assert.InRange((double)exact.FrameFrequency.Hertz, rateHz - 1e-6d, rateHz + 1e-6d);
        Assert.InRange((double)automatic.FrameFrequency.Hertz, rateHz - 1e-6d, rateHz + 1e-6d);
        Assert.Equal(Shape(exact), Shape(automatic));
    }

    private static (int HorizontalTotal, int VerticalTotal, double PixelClockHz) Shape(DisplayTiming timing) =>
        (timing.HorizontalTotal, timing.VerticalTotal, Math.Round((double)timing.PixelClock.Hertz));

    private static DisplayTiming Ovt(
        int horizontalPixels,
        int verticalPixels,
        double rateHz,
        RefreshRateConvention convention) =>
        global::BandwidthCalculator.BandwidthCalculator.Calculate(
            new CalculationInput(
                VerticalPixels: verticalPixels,
                HorizontalPixels: horizontalPixels,
                RefreshRate: Frequency.FromHertz(rateHz),
                ColorBitDepth: 8,
                ColorEncoding: ColorEncoding.Rgb,
                ChromaSubsampling: ChromaSubsampling.Cs444,
                Timing: TimingStandard.Cta861OptimizedVideoTiming,
                RefreshRateConvention: convention)).Timing;
}
