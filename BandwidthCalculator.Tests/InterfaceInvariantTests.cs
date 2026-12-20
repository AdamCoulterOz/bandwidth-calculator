using System.Globalization;
using UnitsNet;

namespace BandwidthCalculator.Tests;

// Invariant checks for caller-supplied (custom) interface capabilities. Expectations come from the input
// geometry and the supplied capacities, not from the evaluator's code:
// - source bpp = bit depth x average components per pixel (4:4:4 = 3, 4:2:2 = 2, 4:2:0 = 1.5);
// - native bpp is the source bpp, except native HDMI YCbCr 4:2:2, which uses the documented 24-bit
//   minimum container (already pinned by InterfaceBoundaryRegressionTests);
// - DSC floors are from CONTEXT.md: 8 / 7 / 6 bpp for 4:4:4 / 4:2:2 / 4:2:0;
// - DSC bpp is quantized downward to 1/16 bpp and can never exceed the source bpp.
// Capacities are written as "bits per transported pixel" multiplied by the transport pixel rate
// (pixel clock for DisplayPort and HDMI TMDS, active-pixel rate for HDMI FRL; see INTERFACE.md).
public sealed class InterfaceInvariantTests
{
    private const double Quantum = 1d / 16d;
    private const double HalfQuantum = 1d / 32d;
    private const int SuppliedLaneCount = 3;
    private const string ModeName = "Boundary";

    // Each capacity sits half a quantum above an integer quantum step, at least 1/32 bpp from every
    // quantum, floor, source and container boundary, so the expected result does not depend on
    // floating-point rounding: support level, exact DSC bpp, ratio, and echoed link mode.
    // Every profile goes into one Calculate call, so the whole table is a single evaluation pass.
    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Mid_quantum_capacity_sweep_matches_independently_derived_support_and_DSC_bpp(
        InterfaceKind kind,
        LinkTransport transport,
        ColorEncoding encoding,
        ChromaSubsampling chromaSubsampling,
        int colorBitDepth,
        double sourceBitsPerPixel,
        double nativeBitsPerPixel,
        double floorBitsPerPixel)
    {
        CalculationInput input = Input(encoding, chromaSubsampling, colorBitDepth);
        CalculationResult baseline = Calculate(input, new InterfaceConfiguration());
        Frequency rate = TransportPixelRate(transport, baseline.Timing);

        int lastStep = checked((int)((nativeBitsPerPixel + 1d) * 16d));
        (int Step, double CapacityBitsPerPixel, BitRate Capacity)[] points =
        [
            .. Enumerable.Range(0, lastStep + 1).Select(step =>
            {
                double capacityBitsPerPixel = step * Quantum + HalfQuantum;
                return (step, capacityBitsPerPixel, Information.FromBits(capacityBitsPerPixel) * rate);
            }),
        ];

        CalculationResult result = Calculate(
            input,
            Configure(kind, points.Select(point => DscProfile(kind, transport, point.Capacity, input))));
        IReadOnlyList<InterfaceEvaluation> evaluations = Evaluations(result, kind);

        // Explicit profiles must not change the source timing or source information rates.
        Assert.Equal(baseline.Timing, result.Timing);
        Assert.Equal(baseline.Bandwidth, result.Bandwidth);
        Assert.Equal(points.Length, evaluations.Count);

        List<string> violations = [];
        for (int index = 0; index < points.Length; index++)
        {
            (int step, double capacityBitsPerPixel, BitRate capacity) = points[index];
            InterfaceEvaluation evaluation = evaluations[index];
            string? violation;

            if (capacityBitsPerPixel > nativeBitsPerPixel)
            {
                violation = CheckNative(evaluation, transport, capacity);
            }
            else
            {
                // floor(capacity bpp to 1/16) is exactly step/16 by construction; cap it at the source.
                double expectedBitsPerPixel = Math.Min(step * Quantum, sourceBitsPerPixel);
                violation = expectedBitsPerPixel < floorBitsPerPixel
                    ? CheckUnsupported(evaluation, InterfaceFailureKind.DscQualityFloor)
                    : CheckCompressed(evaluation, transport, capacity, rate, expectedBitsPerPixel, sourceBitsPerPixel);
            }

            if (violation is not null)
                violations.Add($"capacity {Format(capacityBitsPerPixel)} bpp ({Format(capacity.BitsPerSecond)} bit/s): {violation}");
        }

        AssertNoViolations(violations);
        AssertMonotonic(points.Select(point => (double)point.Capacity.BitsPerSecond), evaluations);
    }

    // Sub-quantum boundary: for each DSC quantum q above the floor, supply capacities within two ULPs
    // of q x transport pixel rate. Whatever the rounding, the exact capacity/pixel-rate ratio is strictly
    // between q - 1/16 and q + 1/16, so the largest fitting quantum is q - 1/16 or q (capped at the
    // source). q - 1/16 is at or above the floor and fits, so DSC support must never be lost there.
    // Native is admissible only around the native boundary itself. Results must also be monotonic in
    // supplied capacity. A failure lists every offending capacity as a reproducible counterexample.
    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Capacities_within_a_few_ulps_of_each_quantum_keep_a_fitting_quantum_and_stay_monotonic(
        InterfaceKind kind,
        LinkTransport transport,
        ColorEncoding encoding,
        ChromaSubsampling chromaSubsampling,
        int colorBitDepth,
        double sourceBitsPerPixel,
        double nativeBitsPerPixel,
        double floorBitsPerPixel)
    {
        CalculationInput input = Input(encoding, chromaSubsampling, colorBitDepth);
        CalculationResult baseline = Calculate(input, new InterfaceConfiguration());
        Frequency rate = TransportPixelRate(transport, baseline.Timing);

        int firstStep = checked((int)(floorBitsPerPixel * 16d)) + 1;
        int lastStep = checked((int)(Math.Min(sourceBitsPerPixel, nativeBitsPerPixel) * 16d));
        IEnumerable<int> steps = Enumerable.Range(firstStep, lastStep - firstStep + 1);
        if (nativeBitsPerPixel > sourceBitsPerPixel)
            steps = steps.Append(checked((int)(nativeBitsPerPixel * 16d)));

        (double QuantumBitsPerPixel, int UlpOffset, BitRate Capacity)[] points =
        [
            .. steps.SelectMany(step =>
            {
                double quantumBitsPerPixel = step * Quantum;
                double nominalBitsPerSecond = (Information.FromBits(quantumBitsPerPixel) * rate).BitsPerSecond;
                return Enumerable.Range(-2, 5).Select(offset =>
                    (quantumBitsPerPixel, offset, BitRate.FromBitsPerSecond(OffsetByUlps(nominalBitsPerSecond, offset))));
            }),
        ];

        IReadOnlyList<InterfaceEvaluation> evaluations = Evaluations(
            Calculate(input, Configure(kind, points.Select(point => DscProfile(kind, transport, point.Capacity, input)))),
            kind);
        Assert.Equal(points.Length, evaluations.Count);

        List<string> violations = [];
        for (int index = 0; index < points.Length; index++)
        {
            (double quantumBitsPerPixel, int offset, BitRate capacity) = points[index];
            InterfaceEvaluation evaluation = evaluations[index];
            double[] admissibleDsc =
            [
                Math.Min(quantumBitsPerPixel - Quantum, sourceBitsPerPixel),
                Math.Min(quantumBitsPerPixel, sourceBitsPerPixel),
            ];

            string? violation = evaluation.Support switch
            {
                InterfaceSupport.Native when quantumBitsPerPixel == nativeBitsPerPixel =>
                    CheckNative(evaluation, transport, capacity),
                InterfaceSupport.Compressed when evaluation.DscBitsPerPixel is double selected && admissibleDsc.Contains(selected) =>
                    CheckCompressed(evaluation, transport, capacity, rate, selected, sourceBitsPerPixel),
                _ => $"expected Compressed at {Format(admissibleDsc[0])} or {Format(admissibleDsc[1])} bpp"
                     + (quantumBitsPerPixel == nativeBitsPerPixel ? " or Native" : string.Empty)
                     + $" but was {Describe(evaluation)}",
            };

            if (violation is not null)
            {
                violations.Add(
                    $"q {Format(quantumBitsPerPixel)} bpp, {offset:+0;-0;0} ulp, capacity {Format(capacity.BitsPerSecond)} bit/s, "
                    + $"pixel rate {Format(rate.Hertz)} Hz: {violation}");
            }
        }

        AssertNoViolations(violations);
        AssertMonotonic(points.Select(point => (double)point.Capacity.BitsPerSecond), evaluations);
    }

    // Columns: kind, transport, encoding, sampling, depth, source bpp, native bpp, DSC floor bpp.
    // The HDMI 4:2:2 rows exercise the gap between source bpp and the 24-bit native container with DSC
    // enabled: DSC may be selected there, but never above the source bpp, and the compression ratio is
    // relative to the source rather than the container. The 6-bit row uses a caller-defined DSC input
    // depth outside the library's default DSC depth list.
    public static TheoryData<InterfaceKind, LinkTransport, ColorEncoding, ChromaSubsampling, int, double, double, double> Scenarios =>
        new()
        {
            { InterfaceKind.DisplayPort, LinkTransport.DisplayPortMainLink, ColorEncoding.Rgb, ChromaSubsampling.Cs444, 10, 30d, 30d, 8d },
            { InterfaceKind.DisplayPortAltModeOnUsbC, LinkTransport.DisplayPortMainLink, ColorEncoding.YCbCr, ChromaSubsampling.Cs444, 6, 18d, 18d, 8d },
            { InterfaceKind.Hdmi, LinkTransport.HdmiFixedRateLink, ColorEncoding.YCbCr, ChromaSubsampling.Cs420, 12, 18d, 18d, 6d },
            { InterfaceKind.Hdmi, LinkTransport.HdmiTmds, ColorEncoding.YCbCr, ChromaSubsampling.Cs422, 10, 20d, 24d, 7d },
            { InterfaceKind.Hdmi, LinkTransport.HdmiFixedRateLink, ColorEncoding.YCbCr, ChromaSubsampling.Cs422, 8, 16d, 24d, 7d },
        };

    // Adding a mode to a profile must never make support worse, mode order must not matter, native wins
    // over DSC whenever any mode fits natively, and DSC uses the mode that carries the highest quantum.
    // Lane counts differ per mode so the selected lane count and mixed-lane summary are observable.
    [Fact]
    public void Multi_mode_profiles_are_at_least_as_good_as_their_best_single_mode_and_order_independent()
    {
        CalculationInput input = Input(ColorEncoding.Rgb, ChromaSubsampling.Cs444, colorBitDepth: 10);
        CalculationResult baseline = Calculate(input, new InterfaceConfiguration());
        Frequency pixelClock = baseline.Timing.PixelClock;
        LinkModeCapabilities low = new("Low", LinkTransport.DisplayPortMainLink, Information.FromBits(12d + HalfQuantum) * pixelClock, laneCount: 1);
        LinkModeCapabilities high = new("High", LinkTransport.DisplayPortMainLink, Information.FromBits(20d + HalfQuantum) * pixelClock, laneCount: 2);
        LinkModeCapabilities native = new("Native", LinkTransport.DisplayPortMainLink, Information.FromBits(31d) * pixelClock, laneCount: 4);

        LinkModeCapabilities[][] modeSets =
        [
            [low],
            [high],
            [low, high],
            [high, low],
            [low, high, native],
            [native, low],
        ];
        IReadOnlyList<InterfaceEvaluation> evaluations = Calculate(
            input,
            new InterfaceConfiguration(displayPort: modeSets.Select(modes => new InterfaceCapabilities(
                InterfaceKind.DisplayPort,
                "Custom",
                modes,
                [new PixelFormatCapabilities(ColorEncoding.Rgb, ChromaSubsampling.Cs444, [10])],
                supportsDsc: true,
                dscInputBitDepths: [10])))).DisplayPort;

        AssertSelected(evaluations[0], InterfaceSupport.Compressed, low, 12d);
        AssertSelected(evaluations[1], InterfaceSupport.Compressed, high, 20d);
        AssertSelected(evaluations[2], InterfaceSupport.Compressed, high, 20d);
        AssertSelected(evaluations[3], InterfaceSupport.Compressed, high, 20d);
        AssertSelected(evaluations[4], InterfaceSupport.Native, native, null);
        AssertSelected(evaluations[5], InterfaceSupport.Native, native, null);

        Assert.Equal(1, evaluations[0].ProfileSummary?.LaneCount);
        Assert.Null(evaluations[2].ProfileSummary?.LaneCount);
        Assert.Equal("High", evaluations[2].ProfileSummary?.MaximumLinkMethod);
        Assert.Equal("Native", evaluations[4].ProfileSummary?.MaximumLinkMethod);
        Assert.Equal(30d / 20d, evaluations[2].DscCompressionRatio);
    }

    // The supplied DSC input depths and pixel formats gate DSC independently of capacity: a depth missing
    // from the DSC list blocks DSC but not native transport, and a DSC depth cannot rescue an unsupported
    // pixel format. RGB 10-bit is 30 bpp; 20 1/32 bpp needs DSC, 31 bpp fits natively.
    [Theory]
    [InlineData(new[] { 10 }, new[] { 8, 12 }, 20d + HalfQuantum, InterfaceSupport.No, InterfaceFailureKind.DscInputBitDepth, null)]
    [InlineData(new[] { 10 }, new[] { 8, 10, 12 }, 20d + HalfQuantum, InterfaceSupport.Compressed, InterfaceFailureKind.None, 20d)]
    [InlineData(new[] { 8 }, new[] { 10 }, 20d + HalfQuantum, InterfaceSupport.No, InterfaceFailureKind.PixelFormat, null)]
    [InlineData(new[] { 8 }, new[] { 10 }, 31d, InterfaceSupport.No, InterfaceFailureKind.PixelFormat, null)]
    [InlineData(new[] { 10 }, new[] { 8 }, 31d, InterfaceSupport.Native, InterfaceFailureKind.None, null)]
    public void Supplied_DSC_depths_and_pixel_formats_gate_selection_independently_of_capacity(
        int[] pixelFormatDepths,
        int[] dscInputDepths,
        double capacityBitsPerPixel,
        InterfaceSupport expectedSupport,
        InterfaceFailureKind expectedFailureKind,
        double? expectedDscBitsPerPixel)
    {
        CalculationInput input = Input(ColorEncoding.Rgb, ChromaSubsampling.Cs444, colorBitDepth: 10);
        CalculationResult baseline = Calculate(input, new InterfaceConfiguration());
        BitRate capacity = Information.FromBits(capacityBitsPerPixel) * baseline.Timing.PixelClock;
        InterfaceCapabilities profile = new(
            InterfaceKind.DisplayPort,
            "Custom",
            [new LinkModeCapabilities(ModeName, LinkTransport.DisplayPortMainLink, capacity, SuppliedLaneCount)],
            [new PixelFormatCapabilities(ColorEncoding.Rgb, ChromaSubsampling.Cs444, pixelFormatDepths)],
            supportsDsc: true,
            dscInputBitDepths: dscInputDepths);

        InterfaceEvaluation evaluation = Calculate(input, new InterfaceConfiguration(displayPort: [profile])).DisplayPort.Single();

        Assert.Equal(expectedSupport, evaluation.Support);
        Assert.Equal(expectedFailureKind, evaluation.FailureKind);
        Assert.Equal(expectedDscBitsPerPixel, evaluation.DscBitsPerPixel);
        Assert.Equal(expectedSupport == InterfaceSupport.No, evaluation.SelectedLinkMethod is null);
        Assert.NotNull(evaluation.ProfileSummary);
    }

    // Extreme capacities that LinkModeCapabilities accepts: a tiny but valid positive capacity (1 bit/s)
    // fails with the semantic reason implied by the supplied DSC flag and never yields a zero-bpp DSC
    // stream; the largest finite capacity is native and echoed exactly, with no overflow in comparisons.
    // Subnormal inputs never reach evaluation; their rejection is pinned separately below.
    [Theory]
    [InlineData(LinkTransport.DisplayPortMainLink, 1d, true)]
    [InlineData(LinkTransport.DisplayPortMainLink, 1d, false)]
    [InlineData(LinkTransport.DisplayPortMainLink, double.MaxValue, true)]
    [InlineData(LinkTransport.DisplayPortMainLink, double.MaxValue, false)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 1d, true)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 1d, false)]
    [InlineData(LinkTransport.HdmiFixedRateLink, double.MaxValue, true)]
    public void Extreme_finite_capacities_are_evaluated_without_degenerate_results(
        LinkTransport transport,
        double capacityBitsPerSecond,
        bool supportsDsc)
    {
        InterfaceKind kind = transport == LinkTransport.DisplayPortMainLink ? InterfaceKind.DisplayPort : InterfaceKind.Hdmi;
        CalculationInput input = Input(ColorEncoding.Rgb, ChromaSubsampling.Cs444, colorBitDepth: 10);
        BitRate capacity = BitRate.FromBitsPerSecond(capacityBitsPerSecond);
        InterfaceCapabilities profile = new(
            kind,
            "Custom",
            [new LinkModeCapabilities(ModeName, transport, capacity, SuppliedLaneCount)],
            [new PixelFormatCapabilities(ColorEncoding.Rgb, ChromaSubsampling.Cs444, [10])],
            supportsDsc,
            dscInputBitDepths: supportsDsc ? [10] : null);

        InterfaceEvaluation evaluation = Evaluations(Calculate(input, Configure(kind, [profile])), kind).Single();

        string? violation = capacityBitsPerSecond == double.MaxValue
            ? CheckNative(evaluation, transport, capacity)
            : CheckUnsupported(evaluation, supportsDsc ? InterfaceFailureKind.DscQualityFloor : InterfaceFailureKind.Bandwidth);
        Assert.True(violation is null, violation);
    }

    // The smallest positive double (subnormal) is rejected by the LinkModeCapabilities finite/positive
    // payload guard before any profile exists, so the DSC flag is never consulted. This pins the
    // observed contract only; it makes no claim about how the UnitsNet quantity represents the value.
    [Theory]
    [InlineData(LinkTransport.DisplayPortMainLink)]
    [InlineData(LinkTransport.HdmiFixedRateLink)]
    public void Subnormal_payload_bandwidth_is_rejected_by_the_positive_quantity_guard(LinkTransport transport)
    {
        BitRate capacity = BitRate.FromBitsPerSecond(double.Epsilon);

        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => new LinkModeCapabilities(ModeName, transport, capacity, SuppliedLaneCount));

        Assert.Equal("payloadBandwidth", exception.ParamName);
        Assert.StartsWith("Payload bandwidth must be finite and greater than zero.", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, new int[] { })]
    [InlineData(false, new[] { 10 })]
    [InlineData(true, new int[] { })]
    [InlineData(true, new[] { 0 })]
    [InlineData(true, new[] { -2, 8 })]
    public void Supplied_DSC_input_depths_must_be_positive_and_only_accompany_enabled_DSC(bool supportsDsc, int[] dscInputDepths)
    {
        Assert.Throws<ArgumentException>(() => new InterfaceCapabilities(
            InterfaceKind.DisplayPort,
            "Custom",
            [LinkModeCapabilities.DisplayPort(DisplayPortLinkRate.Hbr3, laneCount: 4)],
            [new PixelFormatCapabilities(ColorEncoding.Rgb, ChromaSubsampling.Cs444, [8])],
            supportsDsc,
            dscInputDepths));
    }

    [Theory]
    [InlineData(new int[] { })]
    [InlineData(new[] { 0 })]
    [InlineData(new[] { 8, -1 })]
    public void Supplied_pixel_format_depths_must_be_positive(int[] depths)
    {
        Assert.Throws<ArgumentException>(() => new PixelFormatCapabilities(ColorEncoding.Rgb, ChromaSubsampling.Cs444, depths));
    }

    // Custom capabilities are authoritative and accept any positive caller-defined depth; the library
    // must not clamp them to a hardware list. Duplicates collapse and depths are ordered.
    [Fact]
    public void Caller_defined_positive_depths_are_retained_without_hardware_clamping()
    {
        PixelFormatCapabilities format = new(ColorEncoding.Rgb, ChromaSubsampling.Cs444, [1000, 3, 3]);
        InterfaceCapabilities profile = new(
            InterfaceKind.DisplayPort,
            "Custom",
            [LinkModeCapabilities.DisplayPort(DisplayPortLinkRate.Hbr3, laneCount: 4)],
            [format],
            supportsDsc: true,
            dscInputBitDepths: [int.MaxValue, 1, 1]);
        int[] expectedFormatDepths = [3, 1000];
        int[] expectedDscDepths = [1, int.MaxValue];

        Assert.Equal(expectedFormatDepths, format.ColorBitDepths);
        Assert.Equal(expectedDscDepths, profile.DscInputBitDepths);
        Assert.True(profile.SupportsDscInput(Input(ColorEncoding.Rgb, ChromaSubsampling.Cs444, colorBitDepth: 1)));
        Assert.False(profile.SupportsDscInput(Input(ColorEncoding.Rgb, ChromaSubsampling.Cs444, colorBitDepth: 10)));
    }

    // DisplayPort and DisplayPort Alt Mode share a transport, so only the configuration slot check keeps
    // a supplied profile in its declared family.
    [Fact]
    public void Configuration_rejects_profiles_supplied_in_another_interface_family()
    {
        InterfaceCapabilities displayPort = InterfaceConfiguration.DisplayPortProfile("Dock", DisplayPortLinkRate.Hbr3);
        InterfaceCapabilities altMode = InterfaceConfiguration.DisplayPortAltModeProfile("USB-C", 2, DisplayPortLinkRate.Hbr3);
        InterfaceCapabilities hdmi = InterfaceConfiguration.HdmiTmdsProfile("TV", HdmiTmdsRate.MHz600);

        Assert.Throws<ArgumentException>(() => new InterfaceConfiguration(displayPort: [altMode]));
        Assert.Throws<ArgumentException>(() => new InterfaceConfiguration(displayPortAltModeOnUsbC: [displayPort]));
        Assert.Throws<ArgumentException>(() => new InterfaceConfiguration(hdmi: [displayPort]));
        Assert.Throws<ArgumentException>(() => new InterfaceConfiguration(displayPort: [hdmi]));
    }

    private static string? CheckNative(InterfaceEvaluation evaluation, LinkTransport transport, BitRate capacity)
    {
        if (evaluation.Support != InterfaceSupport.Native ||
            evaluation.DscBitsPerPixel is not null ||
            evaluation.DscCompressionRatio is not null ||
            !EchoesSuppliedMode(evaluation, transport, capacity))
        {
            return $"expected Native echoing the supplied mode but was {Describe(evaluation)}";
        }

        return null;
    }

    private static string? CheckCompressed(
        InterfaceEvaluation evaluation,
        LinkTransport transport,
        BitRate capacity,
        Frequency transportPixelRate,
        double expectedBitsPerPixel,
        double sourceBitsPerPixel)
    {
        bool valid =
            evaluation.Support == InterfaceSupport.Compressed &&
            evaluation.DscBitsPerPixel == expectedBitsPerPixel &&
            expectedBitsPerPixel <= sourceBitsPerPixel &&
            evaluation.DscCompressionRatio == sourceBitsPerPixel / expectedBitsPerPixel &&
            Information.FromBits(expectedBitsPerPixel) * transportPixelRate <= capacity &&
            EchoesSuppliedMode(evaluation, transport, capacity);

        return valid
            ? null
            : $"expected Compressed at {Format(expectedBitsPerPixel)} bpp, ratio {Format(sourceBitsPerPixel / expectedBitsPerPixel)}, "
              + $"fitting the supplied mode, but was {Describe(evaluation)}";
    }

    private static string? CheckUnsupported(InterfaceEvaluation evaluation, InterfaceFailureKind expectedFailureKind)
    {
        bool valid =
            evaluation.Support == InterfaceSupport.No &&
            evaluation.FailureKind == expectedFailureKind &&
            evaluation.SelectedMethod is null &&
            evaluation.SelectedLinkMethod is null &&
            evaluation.DscBitsPerPixel is null &&
            evaluation.DscCompressionRatio is null &&
            evaluation.ProfileSummary is not null &&
            !string.IsNullOrWhiteSpace(evaluation.FailureReason);

        return valid ? null : $"expected No/{expectedFailureKind} but was {Describe(evaluation)}";
    }

    private static bool EchoesSuppliedMode(InterfaceEvaluation evaluation, LinkTransport transport, BitRate capacity) =>
        evaluation.FailureKind == InterfaceFailureKind.None &&
        evaluation.ProfileSummary is not null &&
        evaluation.SelectedMethod == ModeName &&
        evaluation.Methods.Contains(ModeName) &&
        evaluation.SelectedLinkMethod is { } selected &&
        selected.Name == ModeName &&
        selected.Transport == transport &&
        selected.LaneCount == SuppliedLaneCount &&
        selected.PayloadBandwidth.BitsPerSecond == capacity.BitsPerSecond;

    private static void AssertSelected(
        InterfaceEvaluation evaluation,
        InterfaceSupport expectedSupport,
        LinkModeCapabilities expectedMode,
        double? expectedDscBitsPerPixel)
    {
        Assert.Equal(expectedSupport, evaluation.Support);
        Assert.Equal(InterfaceFailureKind.None, evaluation.FailureKind);
        Assert.Equal(expectedDscBitsPerPixel, evaluation.DscBitsPerPixel);
        Assert.Equal(expectedMode.Name, evaluation.SelectedMethod);
        Assert.Contains(expectedMode.Name, evaluation.Methods);
        Assert.Equal(
            new InterfaceLinkMethodSummary(expectedMode.Name, expectedMode.Transport, expectedMode.PayloadBandwidth, expectedMode.LaneCount),
            evaluation.SelectedLinkMethod);
    }

    private static void AssertMonotonic(IEnumerable<double> capacitiesBitsPerSecond, IReadOnlyList<InterfaceEvaluation> evaluations)
    {
        (double Capacity, InterfaceEvaluation Evaluation)[] ordered =
        [
            .. capacitiesBitsPerSecond.Zip(evaluations).OrderBy(pair => pair.First),
        ];

        List<string> violations = [];
        for (int index = 1; index < ordered.Length; index++)
        {
            (int lowerRank, double lowerBitsPerPixel) = Rank(ordered[index - 1].Evaluation);
            (int higherRank, double higherBitsPerPixel) = Rank(ordered[index].Evaluation);
            bool notWorse = higherRank > lowerRank || (higherRank == lowerRank && higherBitsPerPixel >= lowerBitsPerPixel);
            if (!notWorse)
            {
                violations.Add(
                    $"capacity {Format(ordered[index - 1].Capacity)} bit/s gave {Describe(ordered[index - 1].Evaluation)}, "
                    + $"but larger capacity {Format(ordered[index].Capacity)} bit/s gave {Describe(ordered[index].Evaluation)}");
            }
        }

        AssertNoViolations(violations);
    }

    private static (int Rank, double BitsPerPixel) Rank(InterfaceEvaluation evaluation) =>
        evaluation.Support switch
        {
            InterfaceSupport.No => (0, 0d),
            InterfaceSupport.Compressed => (1, evaluation.DscBitsPerPixel ?? double.NaN),
            InterfaceSupport.Native => (2, 0d),
            _ => throw new ArgumentOutOfRangeException(nameof(evaluation)),
        };

    private static void AssertNoViolations(List<string> violations) =>
        Assert.True(
            violations.Count == 0,
            $"{violations.Count} violation(s):{Environment.NewLine}{string.Join(Environment.NewLine, violations.Take(25))}");

    private static double OffsetByUlps(double value, int offset)
    {
        for (; offset < 0; offset++)
            value = Math.BitDecrement(value);
        for (; offset > 0; offset--)
            value = Math.BitIncrement(value);
        return value;
    }

    private static InterfaceCapabilities DscProfile(
        InterfaceKind kind,
        LinkTransport transport,
        BitRate capacity,
        CalculationInput input) =>
        new(
            kind,
            "Custom",
            [new LinkModeCapabilities(ModeName, transport, capacity, SuppliedLaneCount)],
            [new PixelFormatCapabilities(input.ColorEncoding, input.ChromaSubsampling, [input.ColorBitDepth])],
            supportsDsc: true,
            dscInputBitDepths: [input.ColorBitDepth]);

    private static InterfaceConfiguration Configure(InterfaceKind kind, IEnumerable<InterfaceCapabilities> profiles) =>
        kind switch
        {
            InterfaceKind.DisplayPort => new InterfaceConfiguration(displayPort: profiles),
            InterfaceKind.Hdmi => new InterfaceConfiguration(hdmi: profiles),
            InterfaceKind.DisplayPortAltModeOnUsbC => new InterfaceConfiguration(displayPortAltModeOnUsbC: profiles),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    private static IReadOnlyList<InterfaceEvaluation> Evaluations(CalculationResult result, InterfaceKind kind) =>
        kind switch
        {
            InterfaceKind.DisplayPort => result.DisplayPort,
            InterfaceKind.Hdmi => result.Hdmi,
            InterfaceKind.DisplayPortAltModeOnUsbC => result.DisplayPortAltModeOnUsbC,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    // INTERFACE.md: DisplayPort and HDMI TMDS carry the full raster; HDMI FRL carries active video.
    private static Frequency TransportPixelRate(LinkTransport transport, DisplayTiming timing) =>
        transport == LinkTransport.HdmiFixedRateLink
            ? timing.FrameFrequency * timing.HorizontalActive * timing.VerticalActive
            : timing.PixelClock;

    private static string Describe(InterfaceEvaluation evaluation) =>
        $"{evaluation.Support}/{evaluation.FailureKind} method={evaluation.SelectedMethod ?? "-"} "
        + $"bpp={Format(evaluation.DscBitsPerPixel)} ratio={Format(evaluation.DscCompressionRatio)}";

    private static string Format(double? value) =>
        value?.ToString("R", CultureInfo.InvariantCulture) ?? "-";

    private static CalculationInput Input(
        ColorEncoding encoding,
        ChromaSubsampling chromaSubsampling,
        int colorBitDepth) =>
        new(
            VerticalPixels: 1080,
            HorizontalPixels: 1920,
            RefreshRate: Frequency.FromHertz(60d),
            ColorBitDepth: colorBitDepth,
            ColorEncoding: encoding,
            ChromaSubsampling: chromaSubsampling,
            Timing: TimingStandard.CvtReducedBlankingV2);

    private static CalculationResult Calculate(CalculationInput input, InterfaceConfiguration configuration) =>
        global::BandwidthCalculator.BandwidthCalculator.Calculate(input, configuration);
}
