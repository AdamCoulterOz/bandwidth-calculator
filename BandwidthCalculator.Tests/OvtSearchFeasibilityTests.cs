using UnitsNet;

namespace BandwidthCalculator.Tests;

// CTA-861 OVT raster search: a vertical row with no valid horizontal total must not end the search.
//
// These oracles restate in hand arithmetic the rules the calculator already uses
// (DisplayTimingCalculator.CalculateCtaOptimizedVideoTiming). They do not validate those rules
// against the CTA-861 specification. For an ungrouped integer rate r (group rate r, vertical
// granularity 1), with active H x V:
//   VB   = max(20, ceil(460 * V * r / (1_000_000 - 460 * r)));  VT0 = V + VB
//   HT0  = H + max(80, 32 + 32 * ceil(195_000 / (r * VT0)))
//   g    = max(8, least power of two >= r * HT0 * VT0 / 650e6); HT0 is rounded up to a multiple of g
//   (HT, VT) is valid when g | HT, HT >= HT0, VT >= VT0, r * HT * VT is a whole number of kHz,
//   and r * HT * VT <= 650e6 * 2^v2(HT), where 2^v2(HT) is the largest power of two dividing HT
//   (the processing-chunk rate). The least HT * VT wins. If its clock is at least 590 MHz and
//   HT < HT420 = roundup(H + max(128, 2 * (32 + 32 * packets)), g), the search repeats from HT420.
// Because 1000 / gcd(1000, r) = 1000 for both rates here, a row VT needs need = 1000 / gcd(1000, VT)
// to divide HT, so odd(need) divides odd(HT). The chunk limit is odd(HT) <= floor(650e6 / (r * VT)).
//
// 640x480 @1999 Hz:
//   q = 460*480*1999 / (1e6 - 919_540) = 441_379_200 / 80_460 = 5485.697 -> VB 5486, VT0 5966.
//   r * VT0 = 11_926_034 > 195_000 -> 1 packet, HT0 = 640 + 80 = 720.
//   1999 * 720 * 5966 = 8_586_744_480; / 650e6 = 13.2 -> g = 16. HT420 = roundup(640 + 128, 16) = 768.
//   Row 5966: gcd(1000, 5966) = 2 -> need 500, odd 125 > floor(650e6 / 11_926_034) = 54.
//     No HT of any size is valid, and the old scan ran until int overflow.
//   Pass 1 (HT >= 720): beating 720 * VT0 needs HT 720 = 2^4 * 45, so 25 | VT -> VT 5975.
//     720x5975 = 4_302_000 at 8_599_698_000 Hz, which is >= 590 MHz with HT 720 < 768 -> retry.
//   Pass 2 (HT >= 768): a raster below 784 * 5966 needs HT 768 = 2^8 * 3, so 125 | VT -> VT 6000.
//     The chunk rate is 1999 * 6000 * 3 = 35_982_000. Result 768x6000, 1999 * 4_608_000 = 9_211_392_000 Hz.
// 640x480 @2001 Hz:
//   q = 460*480*2001 / (1e6 - 920_460) = 441_820_800 / 79_540 = 5554.700 -> VB 5555, VT0 6035.
//   r * VT0 = 12_076_035 -> 1 packet, HT0 720; 2001 * 720 * 6035 = 8_694_745_200 -> 13.4 -> g 16.
//   Row 6035: gcd 5 -> need 200, odd 25 <= 53. Least HT is a multiple of lcm(16, 200) = 400 -> 800.
//   Row 6036: gcd 4 -> need 250, odd 125 > floor(650e6 / 12_078_036) = 53. Infeasible, yet
//     720 * 6036 = 4_345_920 < 4_828_000, so the old loop entered it after finding 800x6035.
//   Pass 1: HT 720 needs 25 | VT -> VT 6050. 720x6050 = 4_356_000 at 8_716_356_000 Hz -> retry.
//   Pass 2: a raster below 784 * 6035 needs HT 768 -> 125 | VT -> VT 6125, chunk 2001 * 6125 * 3.
//     Result 768x6125, 2001 * 4_704_000 = 9_412_704_000 Hz.
// 640x16000 @2100 Hz (2100 * 460 = 966_000 < 1e6, so the validator accepts it):
//   q = 460*16000*2100 / 34_000 = 15_456_000_000 / 34_000 = 454_588.235 -> VB 454_589, VT0 470_589.
//   floor(650e6 / 2100) = 309_523 < VT0. Even odd(HT) = 1 gives 2100 * 470_589 = 988_236_900 > 650e6,
//   so no row has a valid HT and the input must be rejected.
public sealed class OvtSearchFeasibilityTests
{
    private const long MaximumChunkRateHz = 650_000_000L;
    private const long Minimum420PixelClockHz = 590_000_000L;
    private const int RegionHorizontalSteps = 8;
    private const int RegionVerticalRows = 250;

    // Predicted green after the fix (4 rows). Before the fix, both rates threw from the
    // horizontal-total overflow guard.
    [Theory]
    [InlineData(1999, RefreshRateConvention.Exact, 5966, 5975, 6000, 9_211_392_000L)]
    [InlineData(1999, RefreshRateConvention.Automatic, 5966, 5975, 6000, 9_211_392_000L)]
    [InlineData(2001, RefreshRateConvention.Exact, 6035, 6050, 6125, 9_412_704_000L)]
    [InlineData(2001, RefreshRateConvention.Automatic, 6035, 6050, 6125, 9_412_704_000L)]
    public void Ovt_rows_without_a_valid_horizontal_total_do_not_end_the_search(
        int rateHz,
        RefreshRateConvention convention,
        int expectedMinimumVerticalTotal,
        int expectedFirstPassVerticalTotal,
        int expectedVerticalTotal,
        long expectedPixelClockHz)
    {
        int minimumVerticalTotal = MinimumVerticalTotal(rateHz, 480);
        Assert.Equal(expectedMinimumVerticalTotal, minimumVerticalTotal);

        long packets = CeilingDivide(195_000L, (long)rateHz * minimumVerticalTotal);
        Assert.Equal(1L, packets);
        int minimumHorizontalTotal = 640 + Math.Max(80, 32 + 32 * (int)packets);
        int horizontalGranularity = Math.Max(
            8,
            LeastPowerOfTwoAtLeast(CeilingDivide((long)rateHz * minimumHorizontalTotal * minimumVerticalTotal, MaximumChunkRateHz)));
        Assert.Equal(16, horizontalGranularity);
        minimumHorizontalTotal = RoundUp(minimumHorizontalTotal, horizontalGranularity);
        Assert.Equal(720, minimumHorizontalTotal);
        int minimumHorizontalTotal420 = RoundUp(640 + Math.Max(128, 2 * (32 + 32 * (int)packets)), horizontalGranularity);
        Assert.Equal(768, minimumHorizontalTotal420);

        Candidate firstPass = SmallestRaster(rateHz, minimumHorizontalTotal, horizontalGranularity, minimumVerticalTotal);
        Assert.Equal(new Candidate(720, expectedFirstPassVerticalTotal), firstPass);
        Assert.True(rateHz * firstPass.Raster >= Minimum420PixelClockHz, "Fixture premise: pass 1 reaches 590 MHz.");
        Assert.True(firstPass.HorizontalTotal < minimumHorizontalTotal420, "Fixture premise: pass 1 triggers the 4:2:0 retry.");

        Candidate oracle = SmallestRaster(rateHz, minimumHorizontalTotal420, horizontalGranularity, minimumVerticalTotal);
        Assert.Equal(new Candidate(768, expectedVerticalTotal), oracle);
        Assert.Equal(expectedPixelClockHz, rateHz * oracle.Raster);

        DisplayTiming timing = Ovt(640, 480, rateHz, convention);
        Assert.Equal(oracle.HorizontalTotal, timing.HorizontalTotal);
        Assert.Equal(oracle.VerticalTotal, timing.VerticalTotal);
        Assert.Equal((double)expectedPixelClockHz, (double)timing.PixelClock.Hertz);
        Assert.InRange((double)timing.FrameFrequency.Hertz, rateHz - 1e-6d, rateHz + 1e-6d);
    }

    // Arithmetic premises for the rows named above. A row is feasible exactly when
    // odd(need) <= floor(650e6 / (r * VT)). The bounded enumeration is only a consistency check:
    // the number theory is the proof that the infeasible rows have no valid HT of any size.
    [Theory]
    [InlineData(1999, 5966, 500, 125, 54, false)]
    [InlineData(2001, 6035, 200, 25, 53, true)]
    [InlineData(2001, 6036, 250, 125, 53, false)]
    [InlineData(1999, 6000, 1, 1, 54, true)]
    [InlineData(2001, 6125, 8, 1, 53, true)]
    public void Ovt_row_feasibility_premises(
        int rateHz,
        int verticalTotal,
        long expectedNeed,
        long expectedOddNeed,
        long expectedMaximumOddFactor,
        bool expectedFeasible)
    {
        Assert.Equal(1L, GreatestCommonDivisor(1000, rateHz));
        long need = 1000 / GreatestCommonDivisor(1000, verticalTotal);
        long oddNeed = need / (need & -need);
        long maximumOddFactor = MaximumChunkRateHz / ((long)rateHz * verticalTotal);

        Assert.Equal(expectedNeed, need);
        Assert.Equal(expectedOddNeed, oddNeed);
        Assert.Equal(expectedMaximumOddFactor, maximumOddFactor);
        Assert.Equal(expectedFeasible, oddNeed <= maximumOddFactor);

        int validCount = 0;
        for (int horizontalTotal = 720; horizontalTotal <= 65_536; horizontalTotal += 16)
        {
            if (IsValid(rateHz, horizontalTotal, verticalTotal))
                validCount++;
        }

        Assert.Equal(expectedFeasible, validCount > 0);
    }

    // Before the fix, the search found 800x6035 and then entered the infeasible row 6036.
    [Fact]
    public void Ovt_2001_Hz_has_a_candidate_before_its_first_infeasible_row()
    {
        Assert.True(IsValid(2001, 800, 6035));
        Assert.Equal(4_828_000L, 800L * 6035);
        Assert.True(720L * 6036 <= 800L * 6035, "The row-6036 lower bound does not end the search.");
    }

    // Predicted green after the fix (2 rows). VT0 is above floor(650e6 / 2100), so the rows
    // to search are empty and the search ends before its first row. The old implementation
    // instead scanned row 470_589 to its int overflow guard and reported an unrepresentable
    // horizontal total. The message check tells those two failures apart without timing anything.
    [Theory]
    [InlineData(RefreshRateConvention.Exact)]
    [InlineData(RefreshRateConvention.Automatic)]
    public void Ovt_with_every_row_above_the_chunk_rate_is_rejected(RefreshRateConvention convention)
    {
        Assert.True(2100L * 460 < 1_000_000L, "Fixture premise: the validator accepts 2100 Hz.");
        int minimumVerticalTotal = MinimumVerticalTotal(2100, 16_000);
        Assert.Equal(470_589, minimumVerticalTotal);
        Assert.Equal(309_523L, MaximumChunkRateHz / 2100);
        Assert.Equal(988_236_900L, 2100L * minimumVerticalTotal);
        Assert.True(2100L * minimumVerticalTotal > MaximumChunkRateHz);

        ArgumentOutOfRangeException exception =
            Assert.Throws<ArgumentOutOfRangeException>(() => Ovt(640, 16_000, 2100, convention));
        Assert.Contains("processing-chunk rate", exception.Message);
    }

    // Controls, predicted green. The first two rows reuse the published oracles from
    // TimingCorrectnessTests.Cta_optimized_video_timing_matches_Cta861I_reference_algorithm. Their
    // clocks are pinned to the exact hertz value here (r * HT * VT), which is tighter than 6 dp of MHz.
    // The 24 Hz rows apply the current rules by hand to the grouped-rate path: group 30, vertical
    // step 20. VB = max(20, ceil(460*1080*30 / 986_200)) = max(20, 16) = 20, so VT0 = 1100. Then
    // ceil(195_000 / 33_000) = 6 packets, HT0 = 1920 + 224 = 2144 = 2^5 * 67, and g = 8. With
    // R = 100 and gcd(100, 1100) = 100, every HT passes the kHz-clock test, and 67 <= 19_696.
    // That gives 2144x1100 at 30 Hz = 70_752_000 Hz, below 590 MHz, and the reported VT is
    // 1100 * 30 / 24 = 1375.
    [Theory]
    [InlineData(1920, 1080, 60, RefreshRateConvention.Exact, 2080, 1120, 139_776_000L)]
    [InlineData(3840, 2160, 120, RefreshRateConvention.Exact, 3968, 2300, 1_095_168_000L)]
    [InlineData(1920, 1080, 24, RefreshRateConvention.Exact, 2144, 1375, 70_752_000L)]
    [InlineData(1920, 1080, 24, RefreshRateConvention.Automatic, 2144, 1375, 70_752_000L)]
    public void Ovt_ordinary_integer_rate_controls(
        int horizontalPixels,
        int verticalPixels,
        int rateHz,
        RefreshRateConvention convention,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        long expectedPixelClockHz)
    {
        Assert.Equal(expectedPixelClockHz, (long)rateHz * expectedHorizontalTotal * expectedVerticalTotal);

        DisplayTiming timing = Ovt(horizontalPixels, verticalPixels, rateHz, convention);

        Assert.Equal(expectedHorizontalTotal, timing.HorizontalTotal);
        Assert.Equal(expectedVerticalTotal, timing.VerticalTotal);
        Assert.Equal((double)expectedPixelClockHz, (double)timing.PixelClock.Hertz);
        Assert.InRange((double)timing.FrameFrequency.Hertz, rateHz - 1e-6d, rateHz + 1e-6d);
    }

    // Controls, predicted green. These are the published 1000/1001 rows from TimingCorrectnessTests,
    // still held to the published 6-dp MHz and frame-rate precision. They also check that the clock
    // is within 1 mHz of 60 * 3960 * 2240 * 1000/1001.
    [Theory]
    [InlineData(59.94d, RefreshRateConvention.Automatic)]
    [InlineData(60d, RefreshRateConvention.VideoOptimized)]
    public void Ovt_published_video_fraction_controls(double rateHz, RefreshRateConvention convention)
    {
        DisplayTiming timing = Ovt(3840, 2160, rateHz, convention);

        Assert.Equal(3960, timing.HorizontalTotal);
        Assert.Equal(2240, timing.VerticalTotal);
        Assert.Equal(531.692307692d, (double)timing.PixelClock.Megahertz, 6);
        Assert.Equal(59.94005994d, (double)timing.FrameFrequency.Hertz, 6);
        Assert.InRange(
            (double)timing.PixelClock.Hertz,
            532_224_000d * 1000d / 1001d - 1e-3d,
            532_224_000d * 1000d / 1001d + 1e-3d);
    }

    // Brute force over HT in [minimumHT, minimumHT + 8g] and VT in [VT0, VT0 + 250]. With best
    // raster B, any valid pair outside the region has HT * VT > B: either HT > maxHT >= floor(B / VT0),
    // so HT * VT >= HT * VT0 > B, or VT > maxVT >= floor(B / minimumHT), so HT * VT >= minimumHT * VT > B.
    // The minimum and its uniqueness are therefore global, and both are asserted.
    private static Candidate SmallestRaster(
        int rateHz,
        int minimumHorizontalTotal,
        int horizontalGranularity,
        int minimumVerticalTotal)
    {
        int maximumHorizontalTotal = minimumHorizontalTotal + RegionHorizontalSteps * horizontalGranularity;
        int maximumVerticalTotal = minimumVerticalTotal + RegionVerticalRows;
        Candidate? best = null;
        int ties = 0;

        for (int verticalTotal = minimumVerticalTotal; verticalTotal <= maximumVerticalTotal; verticalTotal++)
        {
            for (int horizontalTotal = minimumHorizontalTotal;
                 horizontalTotal <= maximumHorizontalTotal;
                 horizontalTotal += horizontalGranularity)
            {
                if (!IsValid(rateHz, horizontalTotal, verticalTotal))
                    continue;

                Candidate candidate = new(horizontalTotal, verticalTotal);
                if (best is null || candidate.Raster < best.Value.Raster)
                {
                    best = candidate;
                    ties = 1;
                }
                else if (candidate.Raster == best.Value.Raster)
                {
                    ties++;
                }
            }
        }

        Assert.True(best.HasValue, "The proof region must contain a valid raster.");
        Candidate selected = best.Value;
        Assert.True(selected.Raster / minimumVerticalTotal <= maximumHorizontalTotal, "Region is too narrow to be exhaustive.");
        Assert.True(selected.Raster / minimumHorizontalTotal <= maximumVerticalTotal, "Region is too short to be exhaustive.");
        Assert.Equal(1, ties);
        return selected;
    }

    private static bool IsValid(int rateHz, int horizontalTotal, int verticalTotal)
    {
        long clockHz = (long)rateHz * horizontalTotal * verticalTotal;
        long chunkDivisor = horizontalTotal & -horizontalTotal;
        return clockHz % 1000 == 0 && clockHz <= MaximumChunkRateHz * chunkDivisor;
    }

    // VT0 for an ungrouped integer rate, as an exact rational. The fractional part must be at least
    // 0.001 from an integer, so the calculator's double ceiling cannot round to the other side.
    private static int MinimumVerticalTotal(int rateHz, int verticalPixels)
    {
        long numerator = 460L * verticalPixels * rateHz;
        long denominator = 1_000_000L - 460L * rateHz;
        Assert.True(denominator > 0, "Fixture premise: the refresh period exceeds 460 us.");
        long floor = Math.DivRem(numerator, denominator, out long remainder);
        Assert.True(
            remainder * 1000 >= denominator && (denominator - remainder) * 1000 >= denominator,
            "Fixture blanking ratio must be at least 0.001 from an integer.");
        return checked(verticalPixels + (int)Math.Max(20L, floor + 1));
    }

    private static long CeilingDivide(long numerator, long denominator) => (numerator + denominator - 1) / denominator;

    private static int LeastPowerOfTwoAtLeast(long value)
    {
        int result = 1;
        while (result < value)
            result *= 2;
        return result;
    }

    private static int RoundUp(int value, int multiple) => (value + multiple - 1) / multiple * multiple;

    private static long GreatestCommonDivisor(long left, long right)
    {
        while (right != 0)
            (left, right) = (right, left % right);
        return left;
    }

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

    private readonly record struct Candidate(int HorizontalTotal, int VerticalTotal)
    {
        public long Raster => (long)HorizontalTotal * VerticalTotal;
    }
}
