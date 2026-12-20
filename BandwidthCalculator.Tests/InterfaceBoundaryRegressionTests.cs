using UnitsNet;

namespace BandwidthCalculator.Tests;

public sealed class InterfaceBoundaryRegressionTests
{
    // INTERFACE.md documents InterfaceConfiguration.HdmiProfile as the concise public factory for
    // HDMI FRL capabilities, with supportsDsc defaulting to false. A DSC-disabled capability bundle
    // advertises no DSC input depths, matching the low-level InterfaceCapabilities constructor.
    [Fact]
    public void Hdmi_profile_default_call_creates_a_profile_without_DSC()
    {
        InterfaceCapabilities profile = InterfaceConfiguration.HdmiProfile("Receiver", HdmiFixedRateLinkRate.Frl6);

        Assert.Equal(InterfaceKind.Hdmi, profile.Kind);
        Assert.False(profile.SupportsDsc);
        Assert.Empty(profile.DscInputBitDepths);
        Assert.False(profile.SupportsDscInput(Input(ColorEncoding.Rgb, ChromaSubsampling.Cs444, colorBitDepth: 10)));
    }

    [Theory]
    [InlineData(HdmiFixedRateLinkRate.Frl1)]
    [InlineData(HdmiFixedRateLinkRate.Frl2)]
    [InlineData(HdmiFixedRateLinkRate.Frl3)]
    [InlineData(HdmiFixedRateLinkRate.Frl4)]
    [InlineData(HdmiFixedRateLinkRate.Frl5)]
    [InlineData(HdmiFixedRateLinkRate.Frl6)]
    [InlineData(HdmiFixedRateLinkRate.Gbps64)]
    [InlineData(HdmiFixedRateLinkRate.Gbps80)]
    [InlineData(HdmiFixedRateLinkRate.Gbps96)]
    public void Hdmi_profile_with_DSC_explicitly_disabled_advertises_no_DSC_input_depths(HdmiFixedRateLinkRate maximumRate)
    {
        InterfaceCapabilities profile = InterfaceConfiguration.HdmiProfile("Receiver", maximumRate, supportsDsc: false);

        Assert.False(profile.SupportsDsc);
        Assert.Empty(profile.DscInputBitDepths);
        Assert.Equal(LinkModeCapabilities.HdmiFixedRateLink(maximumRate).Name, profile.LinkModes[0].Name);
    }

    // Positive control: enabling DSC keeps the factory's advertised HDMI DSC input depths.
    [Theory]
    [InlineData(HdmiFixedRateLinkRate.Frl1)]
    [InlineData(HdmiFixedRateLinkRate.Frl6)]
    [InlineData(HdmiFixedRateLinkRate.Gbps96)]
    public void Hdmi_profile_with_DSC_enabled_retains_advertised_DSC_input_depths(HdmiFixedRateLinkRate maximumRate)
    {
        InterfaceCapabilities profile = InterfaceConfiguration.HdmiProfile("Receiver", maximumRate, supportsDsc: true);
        int[] expectedDepths = [8, 10, 12, 16];

        Assert.True(profile.SupportsDsc);
        Assert.Equal(expectedDepths, profile.DscInputBitDepths);
        Assert.True(profile.SupportsDscInput(Input(ColorEncoding.Rgb, ChromaSubsampling.Cs444, colorBitDepth: 10)));
    }

    // A default (DSC-disabled) factory profile must be usable end to end: when no mode fits natively,
    // the failure is bandwidth with DSC disabled, not a DSC input-depth failure.
    [Fact]
    public void Hdmi_profile_default_call_reports_bandwidth_failure_when_no_mode_fits_natively()
    {
        CalculationInput input = new(
            VerticalPixels: 2160,
            HorizontalPixels: 3840,
            RefreshRate: Frequency.FromHertz(120d),
            ColorBitDepth: 10,
            ColorEncoding: ColorEncoding.Rgb,
            ChromaSubsampling: ChromaSubsampling.Cs444,
            Timing: TimingStandard.CvtReducedBlankingV2);
        InterfaceCapabilities profile = InterfaceConfiguration.HdmiProfile("Receiver", HdmiFixedRateLinkRate.Frl1);

        CalculationResult result = Calculate(input, new InterfaceConfiguration(hdmi: [profile]));
        InterfaceEvaluation evaluation = result.Hdmi.Single();

        Assert.True(result.Bandwidth.Active > profile.LinkModes.Max(mode => mode.PayloadBandwidth));
        Assert.Equal(InterfaceSupport.No, evaluation.Support);
        Assert.Equal(InterfaceFailureKind.Bandwidth, evaluation.FailureKind);
        Assert.Null(evaluation.SelectedLinkMethod);
        Assert.False(evaluation.ProfileSummary?.SupportsDsc);
    }

    // Caller-supplied capabilities are authoritative (INTERFACE.md section 5), and PixelFormatCapabilities
    // accepts any positive depth. A YCbCr 4:2:2 source carries two components per pixel on average, so
    // 14- and 16-bit sources are 28 and 32 bpp. Native transport may pad that source into a 24-bit
    // container but must never carry fewer bits than the source holds. With a 26 bpp link and no DSC,
    // these sources cannot be transported natively on either the TMDS raster or FRL active-pixel path.
    // This asserts conservation of source data, not that any HDMI specification permits these depths.
    [Theory]
    [InlineData(LinkTransport.HdmiTmds, 14)]
    [InlineData(LinkTransport.HdmiTmds, 16)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 14)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 16)]
    public void Custom_hdmi_422_sources_deeper_than_the_24_bit_container_are_not_truncated_to_fit(
        LinkTransport transport,
        int colorBitDepth)
    {
        CalculationInput input = Input(ColorEncoding.YCbCr, ChromaSubsampling.Cs422, colorBitDepth);
        CalculationResult baseline = Calculate(input, new InterfaceConfiguration());
        BitRate capacity = Information.FromBits(26d) * TransportPixelRate(transport, baseline.Timing);
        InterfaceCapabilities profile = CustomHdmiProfile(transport, capacity, input);

        InterfaceEvaluation evaluation = Calculate(
            input,
            new InterfaceConfiguration(hdmi: [profile])).Hdmi.Single();

        // The public uncompressed source rate for the applicable path already exceeds the link.
        BitRate sourceRate = transport == LinkTransport.HdmiFixedRateLink
            ? baseline.Bandwidth.Active
            : baseline.Bandwidth.Maximum;
        Assert.True(sourceRate > capacity);
        Assert.Equal(InterfaceSupport.No, evaluation.Support);
        Assert.Equal(InterfaceFailureKind.Bandwidth, evaluation.FailureKind);
        Assert.Null(evaluation.SelectedMethod);
        Assert.Null(evaluation.SelectedLinkMethod);
        Assert.Null(evaluation.DscBitsPerPixel);
        Assert.Null(evaluation.DscCompressionRatio);
    }

    // Controls: 8-, 10-, and 12-bit 4:2:2 sources (16, 20, 24 bpp) keep the fixed 24-bit HDMI container
    // and fit the same 26 bpp link on both transport paths. The exact 24 bpp fit is checked on TMDS only:
    // there every native rate is 24 bits times the pixel clock, while the FRL 12-bit case compares against
    // the active-image rate whose floating-point operand order the test cannot portably mirror.
    [Theory]
    [InlineData(LinkTransport.HdmiTmds, 8, 24d)]
    [InlineData(LinkTransport.HdmiTmds, 10, 24d)]
    [InlineData(LinkTransport.HdmiTmds, 12, 24d)]
    [InlineData(LinkTransport.HdmiTmds, 8, 26d)]
    [InlineData(LinkTransport.HdmiTmds, 10, 26d)]
    [InlineData(LinkTransport.HdmiTmds, 12, 26d)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 8, 26d)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 10, 26d)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 12, 26d)]
    public void Custom_hdmi_422_sources_within_the_24_bit_container_fit_a_link_sized_for_the_container(
        LinkTransport transport,
        int colorBitDepth,
        double capacityBitsPerPixel)
    {
        CalculationInput input = Input(ColorEncoding.YCbCr, ChromaSubsampling.Cs422, colorBitDepth);
        CalculationResult baseline = Calculate(input, new InterfaceConfiguration());
        BitRate capacity = Information.FromBits(capacityBitsPerPixel) * TransportPixelRate(transport, baseline.Timing);
        InterfaceCapabilities profile = CustomHdmiProfile(transport, capacity, input);

        InterfaceEvaluation evaluation = Calculate(
            input,
            new InterfaceConfiguration(hdmi: [profile])).Hdmi.Single();

        Assert.Equal(InterfaceSupport.Native, evaluation.Support);
        Assert.Equal(InterfaceFailureKind.None, evaluation.FailureKind);
        Assert.Equal("Boundary", evaluation.SelectedMethod);
        Assert.Equal("Boundary", evaluation.SelectedLinkMethod?.Name);
        Assert.Equal(transport, evaluation.SelectedLinkMethod?.Transport);
        Assert.Null(evaluation.DscBitsPerPixel);
        Assert.Null(evaluation.DscCompressionRatio);
    }

    // Controls: one DSC quantum below the 24-bit container rejects every 4:2:2 depth, including 8- and
    // 10-bit sources whose raw 16 or 20 bpp would otherwise fit. This pins the container behavior.
    [Theory]
    [InlineData(LinkTransport.HdmiTmds, 8)]
    [InlineData(LinkTransport.HdmiTmds, 10)]
    [InlineData(LinkTransport.HdmiTmds, 12)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 8)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 10)]
    [InlineData(LinkTransport.HdmiFixedRateLink, 12)]
    public void Custom_hdmi_422_sources_are_rejected_just_below_the_24_bit_container(
        LinkTransport transport,
        int colorBitDepth)
    {
        CalculationInput input = Input(ColorEncoding.YCbCr, ChromaSubsampling.Cs422, colorBitDepth);
        CalculationResult baseline = Calculate(input, new InterfaceConfiguration());
        BitRate capacity = Information.FromBits(24d - (1d / 16d)) * TransportPixelRate(transport, baseline.Timing);
        InterfaceCapabilities profile = CustomHdmiProfile(transport, capacity, input);

        InterfaceEvaluation evaluation = Calculate(
            input,
            new InterfaceConfiguration(hdmi: [profile])).Hdmi.Single();

        Assert.Equal(InterfaceSupport.No, evaluation.Support);
        Assert.Equal(InterfaceFailureKind.Bandwidth, evaluation.FailureKind);
        Assert.Null(evaluation.SelectedLinkMethod);
    }

    // INTERFACE.md: HDMI TMDS carries the full raster, while HDMI FRL carries packetized active video.
    private static Frequency TransportPixelRate(LinkTransport transport, DisplayTiming timing) =>
        transport switch
        {
            LinkTransport.HdmiTmds => timing.PixelClock,
            LinkTransport.HdmiFixedRateLink => timing.FrameFrequency * timing.HorizontalActive * timing.VerticalActive,
            _ => throw new ArgumentOutOfRangeException(nameof(transport)),
        };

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

    private static InterfaceCapabilities CustomHdmiProfile(
        LinkTransport transport,
        BitRate capacity,
        CalculationInput input) =>
        new(
            InterfaceKind.Hdmi,
            "Custom",
            [new LinkModeCapabilities("Boundary", transport, capacity, laneCount: 4)],
            [new PixelFormatCapabilities(input.ColorEncoding, input.ChromaSubsampling, [input.ColorBitDepth])],
            supportsDsc: false);

    private static CalculationResult Calculate(CalculationInput input, InterfaceConfiguration configuration) =>
        global::BandwidthCalculator.BandwidthCalculator.Calculate(input, configuration);
}
