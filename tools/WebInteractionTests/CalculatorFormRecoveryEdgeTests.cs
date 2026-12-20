using BandwidthCalculator;
using BandwidthCalculator.Web.Components;
using BandwidthCalculator.Web.Models;
using Bunit;

namespace WebInteractionTests;

/// <summary>
/// Edge transitions of the real <see cref="CalculatorForm"/> that <see cref="CalculatorFormInputRecoveryTests"/>
/// does not reach: advanced timing inputs hidden and re-shown after invalid edits, display-unit and density
/// transitions, same-value preset repairs, partial repairs, and replacement of the model while fields hold
/// rejected text. Same harness rules: real components, DOM events only (input then change, as a browser
/// fires them when a field is typed in and then left), clicks for menus, no reflection or private state.
///
/// Contract asserted (CONTEXT.md, the form model and visible markup):
/// <list type="bullet">
/// <item>"The UI recalculates after every valid input edit"; "Invalid or incomplete edits clear stale results
/// until the current form is valid again". The last OnCalculate/OnInvalid callback stands in for Home's
/// results / "Configuration needs attention".</item>
/// <item>The DMT ID / CTA VIC is optional ("Leave empty only when the requested standard mode is
/// unambiguous") and is used only by DMT and CTA-861 (<c>ToCalculationInput</c> drops it otherwise). RBv3
/// blanking inputs are used only by CVT-RBv3. No form-level range rule exists for the RBv3 inputs, so none
/// is asserted.</item>
/// <item>Display size is presentation state in inches or centimetres; identified hardware presets set their
/// published diagonal "in the currently selected unit"; generic presets "preserve the existing diagonal".</item>
/// <item>Density is derived from the raster and physical diagonal; a PPI edit preserves diagonal and ratio
/// and rounds both dimensions to whole pixels.</item>
/// <item>A form-written value (preset, derivation) supersedes rejected text only in the fields it wrote;
/// any other invalid field keeps blocking.</item>
/// </list>
/// bUnit asserts the rendered <c>value</c> attribute, not the live DOM <c>value</c> property, focus, or caret.
/// </summary>
public sealed class CalculatorFormRecoveryEdgeTests : TestContext
{
    private const string Calculated = "calculate";
    private const string Invalidated = "invalid";

    private readonly List<string> _outcomes = [];
    private readonly CalculatorFormModel _model = new();
    private readonly IRenderedComponent<CalculatorForm> _cut;

    public CalculatorFormRecoveryEdgeTests()
    {
        JSInterop.Mode = JSRuntimeMode.Strict;
        _cut = RenderComponent<CalculatorForm>(parameters => parameters
            .Add(form => form.Model, _model)
            .Add(form => form.OnCalculate, () => { _outcomes.Add(Calculated); })
            .Add(form => form.OnInvalid, () => { _outcomes.Add(Invalidated); }));
    }

    // ---------------------------------------------------------------- advanced timing inputs

    [Fact]
    public void Rbv3BlankRejected_HidingItUnblocksOnlyIt_UnrelatedRefreshStillBlocks_ReshownFieldShowsModelValue()
    {
        SelectStyledOption("timing-standard", "CVT Reduced Blanking v3");
        AssertLastOutcome(Calculated, "selecting RBv3");
        Assert.NotNull(_cut.Find("#rbv3-vertical-blank"));

        ClearField("#rbv3-vertical-blank");
        AssertLastOutcome(Invalidated, "clearing RBv3 vertical blank");
        AssertFieldMarkedInvalid("rbv3-vertical-blank", "blurring cleared RBv3 vertical blank");

        ClearField("#refresh-rate");
        AssertLastOutcome(Invalidated, "clearing refresh rate");

        // Hiding the RBv3 inputs removes their error, but must not remove the refresh-rate error.
        SelectStyledOption("timing-standard", "CVT Reduced Blanking v2");
        Assert.Equal(TimingStandard.CvtReducedBlankingV2, _model.Timing);
        Assert.Empty(_cut.FindAll("#rbv3-vertical-blank"));
        AssertLastOutcome(Invalidated, "switching to RBv2 with refresh rate still cleared");
        AssertFieldMarkedInvalid("refresh-rate", "switching to RBv2 with refresh rate still cleared");

        Type("#refresh-rate", "60");
        Assert.Equal(60d, _model.RefreshRateHertz, 9);
        AssertNoVisibleValidationErrors("valid refresh rate after hiding the rejected RBv3 input");
        AssertLastOutcome(Calculated, "valid refresh rate after hiding the rejected RBv3 input");

        // Re-shown, the field shows the value the calculation uses, and nothing resurrects the old error.
        SelectStyledOption("timing-standard", "CVT Reduced Blanking v3");
        Assert.Equal(460, _model.RbV3MinimumVerticalBlankMicroseconds);
        Assert.Equal("460", _cut.Find("#rbv3-vertical-blank").GetAttribute("value"));
        Assert.Equal("80", _cut.Find("#rbv3-horizontal-blank").GetAttribute("value"));
        AssertNoVisibleValidationErrors("re-showing RBv3 inputs");
        AssertLastOutcome(Calculated, "re-showing RBv3 inputs");
    }

    [Fact]
    public void TimingIdRejected_BlocksAcrossDmtAndCta_HiddenByOtherStandardUnblocks_OptionalEmptyIdCalculates()
    {
        SelectStyledOption("timing-standard", "VESA DMT");
        AssertLastOutcome(Calculated, "selecting DMT with no ID (optional)");
        Assert.Contains("DMT ID", _cut.Find("label[for=standard-timing-id]").TextContent);

        Type("#standard-timing-id", "1.5"); // a browser number input accepts this text; the form needs an integer
        Assert.Null(_model.StandardTimingId);
        AssertLastOutcome(Invalidated, "non-integer DMT ID");
        AssertFieldMarkedInvalid("standard-timing-id", "non-integer DMT ID");

        // The same input serves CTA; its rejected text is still visible and still relevant.
        SelectStyledOption("timing-standard", "CTA-861 VIC");
        Assert.Contains("CTA VIC", _cut.Find("label[for=standard-timing-id]").TextContent);
        AssertLastOutcome(Invalidated, "switching DMT to CTA with rejected ID text");
        AssertFieldMarkedInvalid("standard-timing-id", "switching DMT to CTA with rejected ID text");

        // A standard that does not use an ID hides the input; its rejected text must not block.
        SelectStyledOption("timing-standard", "CVT Reduced Blanking v2");
        Assert.Empty(_cut.FindAll("#standard-timing-id"));
        AssertNoVisibleValidationErrors("switching to RBv2 with rejected ID text");
        AssertLastOutcome(Calculated, "switching to RBv2 with rejected ID text");

        SelectStyledOption("timing-standard", "VESA DMT");
        Assert.True(string.IsNullOrEmpty(_cut.Find("#standard-timing-id").GetAttribute("value")),
            "Re-shown DMT ID should show the model's empty ID, not the discarded rejected text.");
        AssertNoVisibleValidationErrors("re-showing DMT ID");
        AssertLastOutcome(Calculated, "re-showing DMT ID");

        Type("#standard-timing-id", "82");
        Assert.Equal(82, _model.StandardTimingId);
        AssertLastOutcome(Calculated, "valid DMT ID");

        // Emptying the optional ID is not a form error (ambiguity is the library's concern, shown by Home).
        ClearField("#standard-timing-id");
        Assert.Null(_model.StandardTimingId);
        AssertNoVisibleValidationErrors("emptying the optional DMT ID");
        AssertLastOutcome(Calculated, "emptying the optional DMT ID");
    }

    /// <summary>
    /// PREDICTED TO FAIL on the final assertion. "0" parses, so it reaches the model and the model's
    /// <c>[Range(1, …)]</c> rejects it with a visible message. Switching to a standard that does not use the
    /// ID hides that message, but <c>EditContext.Validate()</c> still validates the hidden property, so the form
    /// stays invalid with nothing on screen to correct. The parse-error variant above is unblocked by
    /// <c>ClearInactiveInputErrors</c>; this asserts the same treatment for an out-of-range value.
    /// </summary>
    [Fact]
    public void TimingIdOutOfRange_HiddenByOtherStandard_DoesNotLeaveAnInvisibleBlock()
    {
        SelectStyledOption("timing-standard", "VESA DMT");
        Type("#standard-timing-id", "0");
        Assert.Equal(0, _model.StandardTimingId);
        AssertLastOutcome(Invalidated, "DMT ID 0");
        Assert.Contains(
            _cut.FindAll(".validation-message"),
            message => message.TextContent.Trim() == "A standard timing ID must be greater than zero.");

        SelectStyledOption("timing-standard", "CVT Reduced Blanking v2");

        Assert.Empty(_cut.FindAll("#standard-timing-id"));
        AssertNoVisibleValidationErrors("switching to RBv2 with hidden DMT ID 0");
        AssertLastOutcome(Calculated, "switching to RBv2 with hidden DMT ID 0 (no visible error remains to correct)");
    }

    // ---------------------------------------------------------------- display unit and density

    [Fact]
    public void ValidUnitChanges_ConvertDiagonal_HardwarePresetUsesSelectedUnit_GenericPresetPreservesIt()
    {
        SelectStyledOption("display-diagonal-unit", "cm");
        Assert.Equal(DisplayDiagonalUnit.Centimeters, _model.DisplayDiagonalUnit);
        Assert.Equal(27d * 2.54d, _model.DisplayDiagonal, 9);
        Assert.Equal("163", DensityText); // physical size unchanged, so density unchanged
        AssertGeometry(3840, 2160, 16, 9);
        AssertLastOutcome(Calculated, "inches to centimetres");

        SelectPreset(6016, 3384); // Apple Pro Display XDR, published 32 inches
        Assert.Equal(DisplayDiagonalUnit.Centimeters, _model.DisplayDiagonalUnit);
        Assert.Equal(32d * 2.54d, _model.DisplayDiagonal, 9);
        Assert.Equal("216", DensityText);
        AssertLastOutcome(Calculated, "hardware preset while in centimetres");

        SelectPreset(2560, 1440); // generic: diagonal preserved
        Assert.Equal(32d * 2.54d, _model.DisplayDiagonal, 9);
        Assert.Equal("92", DensityText);
        AssertLastOutcome(Calculated, "generic preset while in centimetres");

        SelectStyledOption("display-diagonal-unit", "in");
        Assert.Equal(DisplayDiagonalUnit.Inches, _model.DisplayDiagonalUnit);
        Assert.Equal(32d, _model.DisplayDiagonal, 9);
        Assert.Equal("92", DensityText);
        AssertNoVisibleValidationErrors("centimetres back to inches");
        Assert.Equal(new[] { Calculated, Calculated, Calculated, Calculated }, _outcomes);
    }

    [Fact]
    public void ClearedDiagonal_UnitChangeDoesNotRepairIt_ThenTypedValueInNewUnitCalculates()
    {
        ClearField("#display-diagonal");
        AssertLastOutcome(Invalidated, "clearing display size");

        // The field is still empty and marked invalid, so the unit change must not calculate from a hidden value.
        SelectStyledOption("display-diagonal-unit", "cm");
        Assert.Equal(DisplayDiagonalUnit.Centimeters, _model.DisplayDiagonalUnit);
        AssertFieldMarkedInvalid("display-diagonal", "unit change with cleared display size");
        AssertLastOutcome(Invalidated, "unit change with cleared display size");

        Type("#display-diagonal", "80");
        Assert.Equal(DisplayDiagonalUnit.Centimeters, _model.DisplayDiagonalUnit);
        Assert.Equal(80d, _model.DisplayDiagonal, 9);
        Assert.Equal("140", DensityText); // 4405.8 px over 31.496 in
        AssertGeometry(3840, 2160, 16, 9);
        AssertNoVisibleValidationErrors("typing 80 cm");
        AssertLastOutcome(Calculated, "typing 80 cm");
    }

    [Fact]
    public void MalformedDensity_SurvivesUnitChange_IsRepairedByDiagonalEditThatRederivesIt()
    {
        Type("#pixel-density", "0");
        AssertLastOutcome(Invalidated, "density 0");
        AssertFieldMarkedInvalid("pixel-density", "density 0");

        // Density does not depend on the unit, so the user's rejected density is still what is shown.
        SelectStyledOption("display-diagonal-unit", "cm");
        AssertLastOutcome(Invalidated, "unit change with rejected density");
        AssertFieldMarkedInvalid("pixel-density", "unit change with rejected density");
        Assert.Equal("0", DensityText);

        // A diagonal edit re-derives density from the raster and diagonal, replacing the rejected text.
        Type("#display-diagonal", "80");
        Assert.Equal("140", DensityText);
        AssertGeometry(3840, 2160, 16, 9);
        AssertNoVisibleValidationErrors("diagonal edit after rejected density");
        AssertLastOutcome(Calculated, "diagonal edit after rejected density");
    }

    [Fact]
    public void DensityOutsidePixelRange_BlocksWithoutResizing_ThenValidDensityResizesAndCalculates()
    {
        Type("#pixel-density", "100000000"); // 27 in × 1e8 ppi exceeds int pixel dimensions
        AssertLastOutcome(Invalidated, "out-of-range density");
        AssertFieldMarkedInvalid("pixel-density", "out-of-range density");
        Assert.Contains(
            _cut.FindAll(".validation-message"),
            message => message.TextContent.Trim() == "Density is outside the supported pixel-dimension range.");
        AssertGeometry(3840, 2160, 16, 9);
        Assert.Equal("3840x2160", _model.ResolutionPresetId);

        Type("#pixel-density", "100");

        // 27-inch 16:9 at 100 ppi: 2700 px diagonal → 2353.25 × 1323.70, rounded independently.
        // Rounding means Width:Height need not reduce exactly to the kept 16:9 ratio, so no invariant check.
        Assert.Equal(2353, _model.Width);
        Assert.Equal(1324, _model.Height);
        Assert.Equal(16, _model.AspectRatioWidth);
        Assert.Equal(9, _model.AspectRatioHeight);
        Assert.Equal(27d, _model.DisplayDiagonal, 9);
        Assert.Equal(DisplayResolutionPreset.CustomId, _model.ResolutionPresetId);
        Assert.Equal("100", DensityText);
        Assert.Equal("2353", _cut.Find("#width").GetAttribute("value"));
        Assert.Equal("1324", _cut.Find("#height").GetAttribute("value"));
        AssertNoVisibleValidationErrors("valid density after out-of-range density");
        AssertLastOutcome(Calculated, "valid density after out-of-range density");
    }

    // ---------------------------------------------------------------- presets: same-value and partial repairs

    [Fact]
    public void RepeatingTheCurrentHardwarePreset_RepairsFieldsWhoseModelValuesDidNotChange()
    {
        SelectPreset(6016, 3384);
        AssertLastOutcome(Calculated, "first Pro Display XDR selection");

        ClearField("#width");
        ClearField("#display-diagonal");
        AssertLastOutcome(Invalidated, "clearing width and display size");
        AssertGeometry(6016, 3384, 16, 9); // rejected text never reached the model
        Assert.Equal(32d, _model.DisplayDiagonal, 9);

        // Every value the preset writes equals the current model value; the repair cannot rely on a change.
        SelectPreset(6016, 3384);

        AssertGeometry(6016, 3384, 16, 9);
        Assert.Equal(32d, _model.DisplayDiagonal, 9);
        Assert.Equal("6016x3384", _model.ResolutionPresetId);
        Assert.Equal("6016", _cut.Find("#width").GetAttribute("value"));
        Assert.Equal("32", _cut.Find("#display-diagonal").GetAttribute("value"));
        AssertNoVisibleValidationErrors("repeating the current hardware preset");
        AssertLastOutcome(Calculated, "repeating the current hardware preset");
    }

    [Fact]
    public void GenericPreset_RepairsWidthButNotClearedDiagonal_HardwarePresetThenRepairsIt()
    {
        ClearField("#width");
        ClearField("#display-diagonal");
        AssertLastOutcome(Invalidated, "clearing width and display size");

        SelectPreset(2560, 1440); // writes width/height/ratio, deliberately not the diagonal
        AssertGeometry(2560, 1440, 16, 9);
        Assert.Equal("2560", _cut.Find("#width").GetAttribute("value"));
        AssertFieldNotMarkedInvalid("width", "generic preset after cleared width");
        AssertFieldMarkedInvalid("display-diagonal", "generic preset after cleared display size");
        AssertLastOutcome(Invalidated, "generic preset with display size still cleared");

        SelectPreset(6016, 3384);
        Assert.Equal(32d, _model.DisplayDiagonal, 9);
        AssertNoVisibleValidationErrors("hardware preset after cleared display size");
        AssertLastOutcome(Calculated, "hardware preset after cleared display size");
    }

    // ---------------------------------------------------------------- model replacement mid-edit

    [Fact]
    public void ReplacingModelWhileFieldsHoldRejectedText_StartsCleanAndEditsOnlyTheNewModel()
    {
        ClearField("#width");
        Input("#pixel-density", "0");
        SelectStyledOption("timing-standard", "VESA DMT");
        Type("#standard-timing-id", "1.5");
        AssertLastOutcome(Invalidated, "rejected width, density and DMT ID");
        int outcomesBeforeReplacement = _outcomes.Count;

        // Home replaces the model on Reset (it also re-keys the form). The form's own contract is that a new
        // model gets a fresh validation state. The replacement keeps DMT so the ID input stays in place.
        CalculatorFormModel replacement = new()
        {
            ResolutionPresetId = "1920x1080",
            Width = 1920,
            Height = 1080,
            RefreshRateHertz = 60d,
            Timing = TimingStandard.Dmt,
            StandardTimingId = 82,
        };
        _cut.SetParametersAndRender(parameters => parameters.Add(form => form.Model, replacement));

        Assert.DoesNotContain(Invalidated, _outcomes.Skip(outcomesBeforeReplacement));
        Assert.Equal("1920", _cut.Find("#width").GetAttribute("value"));
        Assert.Equal("82", _cut.Find("#standard-timing-id").GetAttribute("value"));
        Assert.Equal("82", DensityText); // 2202.9 px over 27 in
        AssertNoVisibleValidationErrors("model replacement");

        Type("#width", "2560");

        Assert.Equal(2560, replacement.Width);
        Assert.Equal(1440, replacement.Height);
        Assert.Equal("2560x1440", replacement.ResolutionPresetId);
        Assert.Equal(3840, _model.Width);  // the replaced model is no longer edited
        Assert.Equal(2160, _model.Height);
        AssertNoVisibleValidationErrors("first edit after model replacement");
        AssertLastOutcome(Calculated, "first edit after model replacement");
    }

    // ---------------------------------------------------------------- DOM helpers (re-find every time)

    private string? DensityText => _cut.Find("#pixel-density").GetAttribute("value");

    private void Input(string selector, string value) => _cut.Find(selector).Input(value);

    private void Change(string selector, string value) => _cut.Find(selector).Change(value);

    /// <summary>Browser order for typing then leaving a field: input, then change on blur.</summary>
    private void Type(string selector, string value)
    {
        Input(selector, value);
        Change(selector, value);
    }

    /// <summary>Emptying a field and leaving it, as happens before any click on another control.</summary>
    private void ClearField(string selector) => Type(selector, "");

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

    private void AssertFieldNotMarkedInvalid(string id, string after)
    {
        string? ariaInvalid = _cut.Find($"#{id}").GetAttribute("aria-invalid");
        Assert.True(
            ariaInvalid is null || string.Equals(ariaInvalid, "false", StringComparison.OrdinalIgnoreCase),
            $"After {after}: expected #{id} without aria-invalid, found '{ariaInvalid}'.");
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
