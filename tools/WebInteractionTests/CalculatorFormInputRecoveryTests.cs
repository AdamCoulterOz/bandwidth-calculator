using AngleSharp.Dom;
using BandwidthCalculator.Web.Components;
using BandwidthCalculator.Web.Models;
using Bunit;

namespace WebInteractionTests;

/// <summary>
/// Renders the real <see cref="CalculatorForm"/> (real <see cref="CalculatorFormModel"/>, real
/// InputNumber/EditForm/DataAnnotationsValidator, real PresetResolutionSelect/StyledSelect children)
/// and drives it only through DOM events: <c>input</c> (typing) and <c>change</c> (commit/blur), plus
/// clicks. Expected outcomes come from CONTEXT.md:
/// <list type="bullet">
/// <item>"The UI recalculates after every valid input edit" and "Invalid or incomplete edits clear stale
/// results until the current form is valid again" (OnCalculate vs OnInvalid).</item>
/// <item>Locked ratio: editing a pixel dimension derives the other. Unlocked: preserves the other and
/// derives the reduced ratio. Editing a ratio part preserves the opposite dimension.</item>
/// <item>Presets set both dimensions and an exact ratio; identified hardware presets set the diagonal.</item>
/// </list>
/// The last OnCalculate/OnInvalid callback stands in for Home's visible result state (OnCalculate shows
/// results, OnInvalid shows "Configuration needs attention").
/// </summary>
public sealed class CalculatorFormInputRecoveryTests : TestContext
{
    private const string Calculated = "calculate";
    private const string Invalidated = "invalid";

    private readonly List<string> _outcomes = [];
    private readonly CalculatorFormModel _model = new();
    private readonly IRenderedComponent<CalculatorForm> _cut;

    public CalculatorFormInputRecoveryTests()
    {
        // Strict: any JS call other than bUnit's built-in ElementReference.FocusAsync handler fails the test.
        JSInterop.Mode = JSRuntimeMode.Strict;
        _cut = RenderComponent<CalculatorForm>(parameters => parameters
            .Add(form => form.Model, _model)
            .Add(form => form.OnCalculate, () => { _outcomes.Add(Calculated); })
            .Add(form => form.OnInvalid, () => { _outcomes.Add(Invalidated); }));
    }

    // ---------------------------------------------------------------- positive controls

    [Fact]
    public void Control_FreshRenderHasNoOutcomeAndNoValidationErrors()
    {
        Assert.Empty(_outcomes);
        AssertNoVisibleValidationErrors("initial render");
        AssertGeometry(3840, 2160, 16, 9);
    }

    [Fact]
    public void Control_FreshValidWidthTypedAndCommitted_Calculates()
    {
        Type("#width", "1920");

        Assert.Equal(new[] { Calculated }, _outcomes);
        AssertGeometry(1920, 1080, 16, 9);
        Assert.Equal("1920x1080", _model.ResolutionPresetId);
        AssertNoVisibleValidationErrors("valid width input+change");
    }

    [Fact]
    public void Control_FreshPresetSelection_Calculates()
    {
        SelectPreset(2560, 1440);

        Assert.Equal(new[] { Calculated }, _outcomes);
        AssertGeometry(2560, 1440, 16, 9);
        Assert.Equal("2560x1440", _model.ResolutionPresetId);
        AssertNoVisibleValidationErrors("fresh preset selection");
    }

    [Fact]
    public void Control_FreshUnrelatedOptions_Calculate()
    {
        SelectStyledOption("color-depth", "8");
        _cut.Find("#use-exact-capabilities").Change(true);

        Assert.Equal(8, _model.ColorBitDepth);
        Assert.True(_model.UseExactCapabilities);
        Assert.Equal(new[] { Calculated, Calculated }, _outcomes);
    }

    [Fact]
    public void Control_UnlockedWidthEdit_PreservesHeightDerivesRatioAndCalculates()
    {
        ToggleAspectRatioLock();
        Assert.Equal("false", _cut.Find("button.aspect-lock-button").GetAttribute("aria-pressed"));

        Type("#width", "1920");

        AssertGeometry(1920, 2160, 8, 9);
        Assert.Equal(new[] { Calculated }, _outcomes);
    }

    [Theory]
    [InlineData("width")]
    [InlineData("height")]
    [InlineData("aspect-ratio-width")]
    [InlineData("aspect-ratio-height")]
    [InlineData("display-diagonal")]
    [InlineData("refresh-rate")]
    public void Control_ClearingFieldBlocksAndBlurShowsFrameworkParseError(string id)
    {
        Input($"#{id}", "");
        Assert.Equal(new[] { Invalidated }, _outcomes);

        Change($"#{id}", "");
        AssertFieldMarkedInvalid(id, $"blurring cleared #{id}");
        Assert.Equal(new[] { Invalidated }, _outcomes); // change alone does not recalculate
        AssertGeometry(3840, 2160, 16, 9);             // model keeps last valid values
    }

    // ---------------------------------------------------------------- suspected bug 1: stale _invalidInputFields

    /// <param name="blur">false = input event only (isolates _invalidInputFields);
    /// true = also fire change(""), as a browser does when focus leaves for the preset button.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearedWidth_ThenPreset1920x1080_RepairsAndCalculates(bool blur)
    {
        ClearField("#width", blur);
        AssertLastOutcome(Invalidated, "clearing width");

        SelectPreset(1920, 1080);

        AssertGeometry(1920, 1080, 16, 9);
        Assert.Equal("1920x1080", _model.ResolutionPresetId);
        AssertNoVisibleValidationErrors("preset 1920x1080 after cleared width");
        AssertLastOutcome(Calculated, "preset 1920x1080 after cleared width");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearedHeight_ThenLockedWidthEditDerivesHeight_Calculates(bool blur)
    {
        Assert.True(_model.LockAspectRatio);
        ClearField("#height", blur);
        AssertLastOutcome(Invalidated, "clearing height");

        Type("#width", "1920");

        AssertGeometry(1920, 1080, 16, 9); // height derived by the locked ratio
        AssertNoVisibleValidationErrors("locked width edit that derived height");
        AssertLastOutcome(Calculated, "locked width edit that derived height");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnlockedRatio_ClearedRatioPart_RepairedByDimensionEdits_Calculates(bool blur)
    {
        ToggleAspectRatioLock();
        Assert.False(_model.LockAspectRatio);

        ClearField("#aspect-ratio-width", blur);
        AssertLastOutcome(Invalidated, "clearing horizontal ratio part");

        Type("#width", "1920");
        AssertGeometry(1920, 2160, 8, 9); // unlocked: height preserved, ratio derived

        Type("#height", "1080");
        AssertGeometry(1920, 1080, 16, 9);
        Assert.Equal("1920x1080", _model.ResolutionPresetId);
        AssertNoVisibleValidationErrors("unlocked dimension edits that re-derived the ratio");
        AssertLastOutcome(Calculated, "unlocked dimension edits that re-derived the ratio");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearedDiagonal_ThenPresetWithKnownDiagonal_RepairsAndCalculates(bool blur)
    {
        ClearField("#display-diagonal", blur);
        AssertLastOutcome(Invalidated, "clearing display size");

        SelectPreset(6016, 3384); // Apple Pro Display XDR, published 32-inch diagonal

        AssertGeometry(6016, 3384, 16, 9);
        Assert.Equal(DisplayDiagonalUnit.Inches, _model.DisplayDiagonalUnit);
        Assert.Equal(32d, _model.DisplayDiagonal, 9);
        AssertNoVisibleValidationErrors("preset with known diagonal after cleared display size");
        AssertLastOutcome(Calculated, "preset with known diagonal after cleared display size");
    }

    // ---------------------------------------------------------------- suspected bug 2: input parses before InputNumber onchange

    [Fact]
    public void ClearWidthAndBlur_ThenTypeValidWidthAndBlur_CalculatesWithoutValidationErrors()
    {
        Input("#width", "");
        AssertLastOutcome(Invalidated, "clearing width (input)");
        Change("#width", "");
        AssertFieldMarkedInvalid("width", "blurring cleared width (change)");

        Input("#width", "1920");
        Change("#width", "1920");

        AssertGeometry(1920, 1080, 16, 9);
        Assert.Equal("1920x1080", _model.ResolutionPresetId);
        AssertNoVisibleValidationErrors("final width change");
        AssertLastOutcome(Calculated, "final width change");
    }

    [Theory]
    [InlineData("height", "1080", 1920, 1080, 16, 9, 27d, 120d)]              // locked: width derived
    [InlineData("aspect-ratio-width", "21", 5040, 2160, 21, 9, 27d, 120d)]   // height preserved, width derived
    [InlineData("aspect-ratio-height", "10", 3840, 2400, 16, 10, 27d, 120d)] // width preserved, height derived
    [InlineData("display-diagonal", "32", 3840, 2160, 16, 9, 32d, 120d)]
    [InlineData("refresh-rate", "60", 3840, 2160, 16, 9, 27d, 60d)]
    public void ClearFieldAndBlur_ThenTypeValidValueAndBlur_CalculatesWithoutValidationErrors(
        string id,
        string replacement,
        int expectedWidth,
        int expectedHeight,
        int expectedRatioWidth,
        int expectedRatioHeight,
        double expectedDiagonal,
        double expectedRefresh)
    {
        Input($"#{id}", "");
        AssertLastOutcome(Invalidated, $"clearing #{id} (input)");
        Change($"#{id}", "");
        AssertFieldMarkedInvalid(id, $"blurring cleared #{id} (change)");

        Input($"#{id}", replacement);
        Change($"#{id}", replacement);

        AssertGeometry(expectedWidth, expectedHeight, expectedRatioWidth, expectedRatioHeight);
        Assert.Equal(expectedDiagonal, _model.DisplayDiagonal, 9);
        Assert.Equal(expectedRefresh, _model.RefreshRateHertz, 9);
        AssertNoVisibleValidationErrors($"final #{id} change");
        AssertLastOutcome(Calculated, $"final #{id} change");
    }

    // ---------------------------------------------------------------- unrepaired errors must keep blocking

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearedRefresh_UnrelatedPresetDoesNotClearIt_StillBlocks(bool blur)
    {
        ClearField("#refresh-rate", blur);
        AssertLastOutcome(Invalidated, "clearing refresh rate");

        SelectPreset(1920, 1080);

        AssertGeometry(1920, 1080, 16, 9);           // control: the preset itself was applied
        Assert.Equal(120d, _model.RefreshRateHertz); // model keeps last valid value; only the error flag blocks
        Assert.Equal(new[] { Invalidated, Invalidated }, _outcomes);
        if (blur)
        {
            AssertFieldMarkedInvalid("refresh-rate", "preset after blurred cleared refresh rate");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    public void MalformedDensity_UnrelatedOptionsDoNotEraseIt_StillBlocks(string density)
    {
        Input("#pixel-density", density);
        AssertLastOutcome(Invalidated, "malformed density input");
        AssertFieldMarkedInvalid("pixel-density", "malformed density input");
        Assert.Contains(
            _cut.FindAll(".validation-message"),
            message => message.TextContent.Trim() == "Density must be greater than zero.");

        Change("#pixel-density", density);
        AssertFieldMarkedInvalid("pixel-density", "blurring malformed density");

        int before = _outcomes.Count;
        SelectStyledOption("color-depth", "8");
        Assert.Equal(8, _model.ColorBitDepth);
        Assert.Equal(before + 1, _outcomes.Count); // control: the option's bind-after recalculation ran
        AssertLastOutcome(Invalidated, "unrelated color-depth change");
        AssertFieldMarkedInvalid("pixel-density", "unrelated color-depth change");

        _cut.Find("#use-exact-capabilities").Change(true);
        Assert.True(_model.UseExactCapabilities);
        Assert.Equal(before + 2, _outcomes.Count);
        AssertLastOutcome(Invalidated, "unrelated exact-capabilities toggle");
        AssertFieldMarkedInvalid("pixel-density", "unrelated exact-capabilities toggle");

        AssertGeometry(3840, 2160, 16, 9); // malformed density never resized the raster
    }

    // ---------------------------------------------------------------- DOM helpers (re-find every time; handler ids change on render)

    private void Input(string selector, string value) => _cut.Find(selector).Input(value);

    private void Change(string selector, string value) => _cut.Find(selector).Change(value);

    /// <summary>Browser order for typing then leaving a field: input event(s), then change on blur.</summary>
    private void Type(string selector, string value)
    {
        Input(selector, value);
        Change(selector, value);
    }

    private void ClearField(string selector, bool blur)
    {
        Input(selector, "");
        if (blur)
        {
            Change(selector, "");
        }
    }

    private void ToggleAspectRatioLock() => _cut.Find("button.aspect-lock-button").Click();

    private void SelectPreset(int width, int height)
    {
        _cut.Find("#resolution-preset").Click();
        string prefix = $"{width} × {height} — ";
        _cut.FindAll("#resolution-preset-menu [role=option]")
            .Single(option => (option.GetAttribute("aria-label") ?? string.Empty).StartsWith(prefix, StringComparison.Ordinal))
            .Click();
    }

    private void SelectStyledOption(string id, string label)
    {
        _cut.Find($"#{id}").Click();
        _cut.FindAll($"#{id}-menu [role=option]")
            .Single(option => option.QuerySelector(".select-option-label")?.TextContent.Trim() == label)
            .Click();
    }

    // ---------------------------------------------------------------- assertions

    private string OutcomeLog => $"[{string.Join(", ", _outcomes)}]";

    private void AssertLastOutcome(string expected, string after) =>
        Assert.True(
            _outcomes.Count > 0 && _outcomes[^1] == expected,
            $"After {after}: expected last callback '{expected}' but callback log was {OutcomeLog}.");

    private void AssertNoVisibleValidationErrors(string after)
    {
        string[] messages = _cut.FindAll(".validation-message").Select(m => m.TextContent.Trim()).ToArray();
        string[] invalidControls = _cut.FindAll("[aria-invalid]")
            .Where(e => !string.Equals(e.GetAttribute("aria-invalid"), "false", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Id ?? e.TagName)
            .ToArray();
        Assert.True(
            messages.Length == 0 && invalidControls.Length == 0,
            $"After {after}: visible messages [{string.Join(" | ", messages)}], aria-invalid controls [{string.Join(", ", invalidControls)}], callback log {OutcomeLog}.");
    }

    private void AssertFieldMarkedInvalid(string id, string after)
    {
        string? ariaInvalid = _cut.Find($"#{id}").GetAttribute("aria-invalid");
        Assert.True(
            ariaInvalid is not null && !string.Equals(ariaInvalid, "false", StringComparison.OrdinalIgnoreCase),
            $"After {after}: expected #{id} to carry aria-invalid, found '{ariaInvalid ?? "<absent>"}'.");
    }

    private void AssertGeometry(int width, int height, int ratioWidth, int ratioHeight)
    {
        Assert.Equal(width, _model.Width);
        Assert.Equal(height, _model.Height);
        Assert.Equal(ratioWidth, _model.AspectRatioWidth);
        Assert.Equal(ratioHeight, _model.AspectRatioHeight);
        Assert.True(
            (long)_model.Width * _model.AspectRatioHeight == (long)_model.Height * _model.AspectRatioWidth,
            $"Ratio invariant broken: {_model.Width}x{_model.Height} at {_model.AspectRatioWidth}:{_model.AspectRatioHeight}.");
    }
}
