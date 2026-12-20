using System.Globalization;
using UnitsNet;
using BigInteger = System.Numerics.BigInteger;

namespace BandwidthCalculator.Tests;

// Refresh-rate interpretation contracts for CVT reduced blanking v2/v3 and CTA-861 OVT.
//
// These tests use only the public API and rely only on facts that the repository source and
// documentation state:
// - Models.cs: Exact "uses the supplied rate exactly and performs no 1000/1001 inference".
//   Automatic does the same "unless it is recognisable as a standard 1000/1001 video rate".
//   VideoOptimized treats the supplied rate as the nominal integer and applies 1000/1001.
// - DisplayTimingCalculator.ToShortestDecimalFraction treats a supplied double as its shortest
//   round-trip decimal ("the decimal the caller wrote"). Inputs here are produced by
//   double.Parse(text, InvariantCulture), and each fixture checks that ToString("R") returns
//   that text.
// - The reduced-blanking constants come from CalculateCvt: an 80-pixel default horizontal
//   blank; RBv2 keeps one-pixel width and RBv3 uses 8-pixel cells; a 460 us minimum vertical
//   blank; and a 15-line (1 + 8 + 6) minimum. Per field with field rate F and field lines Vf:
//     VBlank = max(15, floor(460 * Vf * F / (1_000_000 - 460 * F)) + 1)
//   Progressive VT = Vf + VBlank. Interlaced VT = 2 * (Vf + VBlank) + 1, because the
//   half-line is added per field and the frame total is rounded from twice the field total.
//   An interlaced input rate is the frame rate (InputValidator and CalculateCvt double it to
//   get the field rate). The clock is rate * HT * VT Hz using the frame rate and frame total,
//   times 1000/1001 for a video fraction. RBv2 floors it to 1 kHz and RBv3 rounds it up.
// - The oracle below evaluates those formulas with exact BigInteger rationals built from the
//   literal rate text. It does not read totals from the calculator's output. Each fixture
//   checks that the blanking ratio is at least 0.001 from an integer, so the calculator's
//   double arithmetic cannot change which side of a boundary a case falls on.
//
// Hand derivations behind the pinned InlineData values. Every value in the review brief was
// re-derived and none was wrong.
//   RBv2 640x480p @1001:  q = 460*480*1001/(1e6-460460) = 221020800/539540 = 409.65 -> VB 410,
//                         VT 890, HT 720. 1001*720*890 = 641,440,800 Hz -> floor 641,440 kHz.
//   RBv2 640x480i @1001:  field 2002, Vf 240: q = 221020800/79080 = 2794.90 -> VB 2795,
//                         VT 2*(240+2795)+1 = 6071. 1001*720*6071 = 4,375,491,120 Hz
//                         -> floor 4,375,491 kHz.
//   Nominal 1002 (true 1002000/1001 Hz): progressive q = 221241600/539080 = 410.41 -> VT 891.
//                         floor(1002*720*891/1001) = floor(642803040/1001) = 642,160 kHz
//                         (rem 880). Interlaced field 2004: q = 221241600/78160 = 2830.62
//                         -> VT 6143. floor(1002*720*6143/1001) = floor(4431805920/1001)
//                         = 4,427,378 kHz (rem 542).
//   1920x1069 @59.94:     q = 29474895.6/972427.6 = 30.31 -> VT 1100. 59.94*2000*1100 is
//                         exactly 131,868,000 Hz.
//   1920x1079 @50.1:      q = 24866634/976954 = 25.45 -> VT 1105. 50.1*2000*1105 is exactly
//                         110,721,000 Hz.
//   1920x1080i @30:       field 60, Vf 540: q = 14904000/972400 = 15.33 -> VB 16, VT 1113.
//                         30*2000*1113 = 66,780,000 Hz (on grid). With 1000/1001:
//                         floor(66780000/1001) = 66,713 kHz (rem 287).
//   1366x768i @30:        Vf 384: q = 10598400/972400 = 10.90 -> 11, so the minimum gives 15
//                         and VT 799. RBv2 HT 1446: 30*1446*799 = 34,660,620 Hz -> floor
//                         34,660 kHz. RBv3 HT 1360+80 = 1440: 30*1440*799 = 34,516,800 Hz
//                         -> ceiling 34,517 kHz.
//   Binary doubles: 59.94 is 8435805052018360 * 2^-47, from 2997/50 * 2^47 =
//                   ...360.32 rounded down, so it lies BELOW 59.94. 50.1 is
//                   7050948166601933 * 2^-47, from ...932.8 rounded up, so it lies ABOVE 50.1.
//   60000d/1001d: 60000/1001 * 2^47 = 8435813487831848.15, so the double lies about
//                 1.08e-15 below the rational. Its shortest round-trip text is
//                 "59.94005994005994", which is about 6e-17 below 60000/1001.
public sealed class TimingDecimalContractTests
{
    private const TimingStandard RbV2 = TimingStandard.CvtReducedBlankingV2;
    private const TimingStandard RbV3 = TimingStandard.CvtReducedBlankingV3;

    // PREDICTED RED (2 rows). 1001 is an exact integer, not 1002 * 1000/1001
    // (= 1000.999000999...). Automatic must therefore resolve exactly as Exact does. Today
    // TryInferVideoNominal rounds 1001 * 1.001 to 1002, which is a multiple of 6, and
    // |1001 - 1000.999001| = 0.000999 is within its 0.001 Hz tolerance. Automatic then blanks
    // for 1002 Hz and applies 1000/1001:
    //   progressive 720x891 at 642,160,000 Hz; interlaced 720x6143 at 4,427,378,000 Hz.
    // The Exact assertions run first and are expected to pass, so a failure here isolates the
    // Automatic path.
    [Theory]
    [InlineData(ScanMode.Progressive, 720, 890, 641_440_000d)]
    [InlineData(ScanMode.Interlaced, 720, 6071, 4_375_491_000d)]
    public void Rbv2_automatic_whole_1001_Hz_matches_Exact_and_is_not_a_1002_video_fraction(
        ScanMode scanMode,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        double expectedPixelClockHz)
    {
        Raster oracle = DeriveReducedBlanking(
            RbV2, 640, 480, scanMode, blankingFrameRate: Rate("1001"), clockRate: Rate("1001"), videoFraction: false);
        Assert.Equal(new Raster(expectedHorizontalTotal, expectedVerticalTotal, expectedPixelClockHz), oracle);

        DisplayTiming exact = Resolve(RbV2, 640, 480, 1001d, RefreshRateConvention.Exact, scanMode);
        AssertRaster(oracle, exact);

        DisplayTiming automatic = Resolve(RbV2, 640, 480, 1001d, RefreshRateConvention.Automatic, scanMode);
        AssertRaster(oracle, automatic);
    }

    // CONTROL, predicted green (2 rows). The genuinely non-integer rate 1002000/1001 Hz must
    // still be inferred as nominal 1002 with 1000/1001 applied. Automatic must equal
    // VideoOptimized(1002), so a fix cannot simply stop recognising nominal 1002.
    [Theory]
    [InlineData(ScanMode.Progressive, 720, 891, 642_160_000d)]
    [InlineData(ScanMode.Interlaced, 720, 6143, 4_427_378_000d)]
    public void Rbv2_automatic_noninteger_1002_video_fraction_is_still_inferred(
        ScanMode scanMode,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        double expectedPixelClockHz)
    {
        double requestedRateHz = 1_002_000d / 1001d;
        Assert.NotEqual(Math.Truncate(requestedRateHz), requestedRateHz);

        Raster oracle = DeriveReducedBlanking(
            RbV2, 640, 480, scanMode, blankingFrameRate: Rate("1002"), clockRate: Rate("1002"), videoFraction: true);
        Assert.Equal(new Raster(expectedHorizontalTotal, expectedVerticalTotal, expectedPixelClockHz), oracle);

        DisplayTiming automatic = Resolve(RbV2, 640, 480, requestedRateHz, RefreshRateConvention.Automatic, scanMode);
        AssertRaster(oracle, automatic);

        DisplayTiming videoOptimized = Resolve(RbV2, 640, 480, 1002d, RefreshRateConvention.VideoOptimized, scanMode);
        AssertRaster(oracle, videoOptimized);
    }

    // CONTROL, predicted green (4 rows). This pins the shortest-decimal interpretation of an
    // Exact rate. Each decimal raster lies exactly on the 1 kHz grid. The binary double lies on
    // one side of it (59.94 below, 50.1 above). An exact-binary implementation would therefore
    // lose 1 kHz on the RBv2 59.94 row (floor) and gain 1 kHz on the RBv3 50.1 row (ceiling).
    // The opposite-direction rows on the same rasters are unaffected by either interpretation.
    [Theory]
    [InlineData(RbV2, 1069, "59.94", 1100, 131_868_000d, 131_867L)]
    [InlineData(RbV3, 1069, "59.94", 1100, 131_868_000d, 131_868L)]
    [InlineData(RbV3, 1079, "50.1", 1105, 110_721_000d, 110_722L)]
    [InlineData(RbV2, 1079, "50.1", 1105, 110_721_000d, 110_721L)]
    public void Exact_rate_is_read_as_its_shortest_round_trip_decimal(
        TimingStandard timing,
        int verticalPixels,
        string rateText,
        int expectedVerticalTotal,
        double expectedPixelClockHz,
        long exactBinaryOracleKilohertz)
    {
        double rateHz = ParseRate(rateText);
        Rational decimalRate = Rate(rateText);

        Raster oracle = DeriveReducedBlanking(
            timing, 1920, verticalPixels, ScanMode.Progressive, decimalRate, decimalRate, videoFraction: false);
        Assert.Equal(new Raster(2000, expectedVerticalTotal, expectedPixelClockHz), oracle);
        Assert.True(
            IsOnKilohertzGrid(decimalRate, oracle.HorizontalTotal, oracle.VerticalTotal, videoFraction: false),
            "Fixture must be an exact decimal grid point.");

        // The discriminating premise is that the exact binary value of the parsed double
        // rounds differently.
        Assert.Equal(
            exactBinaryOracleKilohertz,
            QuantizeKilohertz(
                ExactBinaryValue(rateHz),
                oracle.HorizontalTotal,
                oracle.VerticalTotal,
                videoFraction: false,
                roundUp: timing == RbV3));

        DisplayTiming result = Resolve(timing, 1920, verticalPixels, rateHz, RefreshRateConvention.Exact);
        AssertRaster(oracle, result);
    }

    // CONTROL, predicted green (2 rows). A computed rate passed as Exact keeps the decimal
    // policy. 60000d/1001d is read as "59.94005994005994", NOT as the rational 60000/1001 it
    // was computed from. At 1920x973 the vertical total is 1001, so the rational clock
    // (60000/1001) * 2000 * 1001 is exactly 120,000,000 Hz. The shortest decimal is about
    // 6e-17 below that rational, so its raster is 119,999,999.99999999988 Hz. RBv2 floors it
    // to 119,999 kHz, and RBv3 rounds it up to 120,000 kHz. Callers who mean the rational must
    // use Automatic or VideoOptimized; see the next test.
    [Theory]
    [InlineData(RbV2, 119_999_000d, 120_000_000d)]
    [InlineData(RbV3, 120_000_000d, 120_000_000d)]
    public void Exact_computed_rate_uses_its_shortest_decimal_not_the_original_rational(
        TimingStandard timing,
        double expectedPixelClockHz,
        double rationalOracleClockHz)
    {
        const string shortestText = "59.94005994005994";
        double rateHz = 60_000d / 1001d;
        Assert.Equal(shortestText, rateHz.ToString("R", CultureInfo.InvariantCulture));
        Assert.Equal(BitConverter.DoubleToInt64Bits(rateHz), BitConverter.DoubleToInt64Bits(ParseRate(shortestText)));

        Rational decimalRate = Rate(shortestText);
        Rational originalRational = new(60_000, 1001);
        Assert.True(
            decimalRate.Numerator * originalRational.Denominator < originalRational.Numerator * decimalRate.Denominator,
            "Fixture premise: the shortest decimal lies below 60000/1001.");

        Raster oracle = DeriveReducedBlanking(
            timing, 1920, 973, ScanMode.Progressive, decimalRate, decimalRate, videoFraction: false);
        Assert.Equal(new Raster(2000, 1001, expectedPixelClockHz), oracle);
        Assert.Equal(
            rationalOracleClockHz,
            QuantizeKilohertz(originalRational, oracle.HorizontalTotal, oracle.VerticalTotal, false, timing == RbV3) * 1000d);

        DisplayTiming result = Resolve(timing, 1920, 973, rateHz, RefreshRateConvention.Exact);
        AssertRaster(oracle, result);
    }

    // CONTROL, predicted green. Automatic is the supported path for recovering the rational: the
    // same 60000d/1001d input infers nominal 60. At 60 Hz, q = 26854800/972400 = 27.62, so
    // VB = 28 and VT stays 1001. The clock is 60 * 2000 * 1001 * 1000/1001 = exactly
    // 120,000,000 Hz, which equals VideoOptimized(60).
    [Fact]
    public void Rbv2_automatic_recovers_the_60000_over_1001_rational()
    {
        Raster oracle = DeriveReducedBlanking(
            RbV2, 1920, 973, ScanMode.Progressive, blankingFrameRate: Rate("60"), clockRate: Rate("60"), videoFraction: true);
        Assert.Equal(new Raster(2000, 1001, 120_000_000d), oracle);
        Assert.True(IsOnKilohertzGrid(Rate("60"), 2000, 1001, videoFraction: true));

        AssertRaster(oracle, Resolve(RbV2, 1920, 973, 60_000d / 1001d, RefreshRateConvention.Automatic));
        AssertRaster(oracle, Resolve(RbV2, 1920, 973, 60d, RefreshRateConvention.VideoOptimized));
    }

    // CONTROL, predicted green (5 rows). These are interlaced integer frame rates. The input is
    // the frame rate, and the field rate is twice that. Automatic 30 is not within 0.001 Hz of
    // 30 * 1000/1001, so it is not inferred. The 1920x1080i clock is on the grid. The 1366x768i
    // clocks are off it and follow each standard's rounding direction.
    [Theory]
    [InlineData(RbV2, RefreshRateConvention.Exact, 1920, 1080, 2000, 1113, 66_780_000d)]
    [InlineData(RbV2, RefreshRateConvention.Automatic, 1920, 1080, 2000, 1113, 66_780_000d)]
    [InlineData(RbV3, RefreshRateConvention.Automatic, 1920, 1080, 2000, 1113, 66_780_000d)]
    [InlineData(RbV2, RefreshRateConvention.Automatic, 1366, 768, 1446, 799, 34_660_000d)]
    [InlineData(RbV3, RefreshRateConvention.Automatic, 1366, 768, 1440, 799, 34_517_000d)]
    public void Interlaced_integer_frame_rate_controls(
        TimingStandard timing,
        RefreshRateConvention convention,
        int horizontalPixels,
        int verticalPixels,
        int expectedHorizontalTotal,
        int expectedVerticalTotal,
        double expectedPixelClockHz)
    {
        Raster oracle = DeriveReducedBlanking(
            timing, horizontalPixels, verticalPixels, ScanMode.Interlaced, Rate("30"), Rate("30"), videoFraction: false);
        Assert.Equal(new Raster(expectedHorizontalTotal, expectedVerticalTotal, expectedPixelClockHz), oracle);

        DisplayTiming result = Resolve(
            timing, horizontalPixels, verticalPixels, 30d, convention, ScanMode.Interlaced);
        AssertRaster(oracle, result);
        Assert.Equal(ScanMode.Interlaced, result.ScanMode);
        AssertRelative(2d * (double)result.FrameFrequency.Hertz, (double)result.FieldFrequency.Hertz);
        if (IsOnKilohertzGrid(Rate("30"), oracle.HorizontalTotal, oracle.VerticalTotal, videoFraction: false))
        {
            AssertRelative(30d, (double)result.FrameFrequency.Hertz);
            AssertRelative(60d, (double)result.FieldFrequency.Hertz);
        }
    }

    // CONTROL, predicted green (2 rows). RBv2 interlaced 29.97 Automatic infers nominal 30.
    // Blanking therefore uses a 60 Hz field rate, matching the integer-30 raster 2000x1113, and
    // the clock is floor(30 * 2000 * 1113 / 1001) = 66,713 kHz. This must equal
    // VideoOptimized(30).
    [Theory]
    [InlineData("29.97", RefreshRateConvention.Automatic)]
    [InlineData("30", RefreshRateConvention.VideoOptimized)]
    public void Rbv2_interlaced_29_97_uses_nominal_30_blanking_and_a_1001_clock(
        string rateText,
        RefreshRateConvention convention)
    {
        Raster oracle = DeriveReducedBlanking(
            RbV2, 1920, 1080, ScanMode.Interlaced, Rate("30"), Rate("30"), videoFraction: true);
        Assert.Equal(new Raster(2000, 1113, 66_713_000d), oracle);

        DisplayTiming result = Resolve(
            RbV2, 1920, 1080, ParseRate(rateText), convention, ScanMode.Interlaced);
        AssertRaster(oracle, result);
        AssertRelative(2d * (double)result.FrameFrequency.Hertz, (double)result.FieldFrequency.Hertz);
    }

    // CONTROL, predicted green (2 rows). OVT whole-number precedence near multiples of 1000 Hz:
    // integer 1999 and 2001 must resolve exactly as Exact and report that integer frame rate.
    // Both lie below the 1 / 460 us validator limit (about 2173.9 Hz), and 640 is a multiple
    // of 8.
    [Theory]
    [InlineData(1999)]
    [InlineData(2001)]
    public void Ovt_automatic_whole_rate_near_2000_Hz_matches_Exact(int rateHz)
    {
        DisplayTiming exact = Resolve(TimingStandard.Cta861OptimizedVideoTiming, 640, 480, rateHz, RefreshRateConvention.Exact);
        DisplayTiming automatic = Resolve(TimingStandard.Cta861OptimizedVideoTiming, 640, 480, rateHz, RefreshRateConvention.Automatic);

        Assert.InRange((double)exact.FrameFrequency.Hertz, rateHz - 1e-6d, rateHz + 1e-6d);
        Assert.InRange((double)automatic.FrameFrequency.Hertz, rateHz - 1e-6d, rateHz + 1e-6d);
        Assert.Equal(exact.HorizontalTotal, automatic.HorizontalTotal);
        Assert.Equal(exact.VerticalTotal, automatic.VerticalTotal);
        Assert.Equal(
            BitConverter.DoubleToInt64Bits((double)exact.PixelClock.Hertz),
            BitConverter.DoubleToInt64Bits((double)automatic.PixelClock.Hertz));
    }

    // CONTROL, predicted green (3 rows). The shortest-decimal helper sees input.RefreshRate.Hertz,
    // not the caller's double. It is only "the decimal the caller wrote" if UnitsNet's
    // Frequency.FromHertz(x).Hertz returns the identical double bits.
    [Theory]
    [InlineData("59.94")]
    [InlineData("23.976")]
    [InlineData("50.1")]
    public void UnitsNet_FromHertz_preserves_the_exact_double_bits(string rateText)
    {
        double rateHz = ParseRate(rateText);
        double roundTripped = (double)Frequency.FromHertz(rateHz).Hertz;

        Assert.Equal(BitConverter.DoubleToInt64Bits(rateHz), BitConverter.DoubleToInt64Bits(roundTripped));
        Assert.Equal(rateText, roundTripped.ToString("R", CultureInfo.InvariantCulture));
    }

    private static Raster DeriveReducedBlanking(
        TimingStandard timing,
        int horizontalPixels,
        int verticalPixels,
        ScanMode scanMode,
        Rational blankingFrameRate,
        Rational clockRate,
        bool videoFraction)
    {
        Assert.True(timing is RbV2 or RbV3);
        bool interlaced = scanMode == ScanMode.Interlaced;
        int fieldLines = interlaced ? verticalPixels / 2 : verticalPixels;
        BigInteger fieldRateNumerator = blankingFrameRate.Numerator * (interlaced ? 2 : 1);
        BigInteger fieldRateDenominator = blankingFrameRate.Denominator;

        // q = 460 * Vf * F / (1_000_000 - 460 * F), with F = fieldRateNumerator / fieldRateDenominator.
        BigInteger ratioNumerator = 460 * (BigInteger)fieldLines * fieldRateNumerator;
        BigInteger ratioDenominator = 1_000_000 * fieldRateDenominator - 460 * fieldRateNumerator;
        Assert.True(ratioDenominator.Sign > 0, "Fixture field period must exceed the 460 us blank.");
        BigInteger ratioFloor = BigInteger.DivRem(ratioNumerator, ratioDenominator, out BigInteger remainder);
        Assert.True(
            remainder * 1000 >= ratioDenominator && (ratioDenominator - remainder) * 1000 >= ratioDenominator,
            "Fixture blanking ratio must be at least 0.001 from an integer.");

        int verticalBlank = Math.Max(15, checked((int)ratioFloor + 1));
        int verticalTotal = interlaced
            ? checked(2 * (fieldLines + verticalBlank) + 1)
            : checked(fieldLines + verticalBlank);
        int horizontalTotal = timing == RbV2
            ? checked(horizontalPixels + 80)
            : checked(horizontalPixels / 8 * 8 + 80);
        long kilohertz = QuantizeKilohertz(clockRate, horizontalTotal, verticalTotal, videoFraction, roundUp: timing == RbV3);
        return new Raster(horizontalTotal, verticalTotal, kilohertz * 1000d);
    }

    private static long QuantizeKilohertz(
        Rational rate,
        int horizontalTotal,
        int verticalTotal,
        bool videoFraction,
        bool roundUp)
    {
        (BigInteger numerator, BigInteger denominator) = KilohertzFraction(rate, horizontalTotal, verticalTotal, videoFraction);
        BigInteger kilohertz = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
        if (roundUp && !remainder.IsZero)
            kilohertz += BigInteger.One;
        return checked((long)kilohertz);
    }

    private static bool IsOnKilohertzGrid(Rational rate, int horizontalTotal, int verticalTotal, bool videoFraction)
    {
        (BigInteger numerator, BigInteger denominator) = KilohertzFraction(rate, horizontalTotal, verticalTotal, videoFraction);
        return (numerator % denominator).IsZero;
    }

    private static (BigInteger Numerator, BigInteger Denominator) KilohertzFraction(
        Rational rate,
        int horizontalTotal,
        int verticalTotal,
        bool videoFraction)
    {
        BigInteger numerator = rate.Numerator * horizontalTotal * verticalTotal;
        BigInteger denominator = rate.Denominator * 1000;
        if (videoFraction)
        {
            numerator *= 1000;
            denominator *= 1001;
        }

        return (numerator, denominator);
    }

    // Exact rational value of the literal decimal text, such as "59.94" -> 5994/100.
    private static Rational Rate(string decimalText)
    {
        int point = decimalText.IndexOf('.');
        string digits = point < 0 ? decimalText : decimalText.Remove(point, 1);
        int scale = point < 0 ? 0 : decimalText.Length - point - 1;
        return new Rational(
            BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture),
            BigInteger.Pow(10, scale));
    }

    // Exact value of a positive normal IEEE 754 double: significand * 2^exponent.
    private static Rational ExactBinaryValue(double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        int biasedExponent = (int)((bits >> 52) & 0x7FF);
        Assert.True(value > 0d && biasedExponent is > 0 and < 0x7FF, "Fixture must be a positive normal double.");
        BigInteger significand = (bits & 0xF_FFFF_FFFF_FFFFL) | (1L << 52);
        int exponent = biasedExponent - 1075;
        return exponent >= 0
            ? new Rational(significand << exponent, BigInteger.One)
            : new Rational(significand, BigInteger.One << -exponent);
    }

    // The input path the brief specifies, which also proves the text is the shortest round-trip form.
    private static double ParseRate(string text)
    {
        double value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        Assert.Equal(text, value.ToString("R", CultureInfo.InvariantCulture));
        return value;
    }

    private static void AssertRaster(Raster expected, DisplayTiming actual)
    {
        Assert.Equal(expected.HorizontalTotal, actual.HorizontalTotal);
        Assert.Equal(expected.VerticalTotal, actual.VerticalTotal);
        Assert.Equal(expected.PixelClockHz, (double)actual.PixelClock.Hertz);
    }

    private static void AssertRelative(double expected, double actual) =>
        Assert.True(
            Math.Abs(actual - expected) <= Math.Abs(expected) * 1e-12d,
            $"Expected {expected:R} but was {actual:R}.");

    private static DisplayTiming Resolve(
        TimingStandard timing,
        int horizontalPixels,
        int verticalPixels,
        double rateHz,
        RefreshRateConvention convention,
        ScanMode scanMode = ScanMode.Progressive) =>
        global::BandwidthCalculator.BandwidthCalculator.Calculate(
            new CalculationInput(
                VerticalPixels: verticalPixels,
                HorizontalPixels: horizontalPixels,
                RefreshRate: Frequency.FromHertz(rateHz),
                ColorBitDepth: 8,
                ColorEncoding: ColorEncoding.Rgb,
                ChromaSubsampling: ChromaSubsampling.Cs444,
                Timing: timing,
                ScanMode: scanMode,
                RefreshRateConvention: convention)).Timing;

    private readonly record struct Rational(BigInteger Numerator, BigInteger Denominator);

    private readonly record struct Raster(int HorizontalTotal, int VerticalTotal, double PixelClockHz);
}
