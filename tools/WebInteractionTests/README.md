# CalculatorForm input-recovery reproduction (bUnit)

**Status: MEASURED locally (offline cached-package restore), 2026-11-09 UTC.**

| Suite | Before fix | After fix |
|---|---|---|
| Original 29 (`CalculatorFormInputRecoveryTests`) | 14 failed, 15 passed | 29 passed, 0 skipped |
| Extended 39 (original 29 + 10 `CalculatorFormRecoveryEdgeTests`) | 38 passed / 1 failed (measured before the hidden-ID fix) | 39 passed (after the hidden timing-ID fix) |

This is real-source server-targeted Razor/bUnit evidence, not a production WebAssembly build or
real-browser validation. The design predictions below are retained as historical rationale.

**CI gate (configured, not yet observed on a hosted runner).** `.github/workflows/deploy-pages.yml`
restores and tests this project after the solution tests and before `Publish WebAssembly app`. A failing
case stops the job before publish/deploy. The project is still not in `BandwidthCalculator.slnx`, and CI
does not publish it or `../WebComponentsUnderTest`. No hosted run of this gate has been dispatched or
observed. The results above are local only.

## Purpose and scope

This harness reproduces two suspected input-validity bugs in
`BandwidthCalculator.Web/Components/CalculatorForm.razor`. It renders the real component and changes it
only through DOM events:

1. **Stale `_invalidInputFields`.** A field marked invalid by its `@oninput` handler stays in the set when
   something else makes its value valid again (a preset, a locked-ratio derivation, unlocked ratio
   derivation, or a preset's known diagonal). `RecalculateAsync` then keeps calling `OnInvalid`.
2. **InputNumber lifecycle ordering.** `@oninput` parses and recalculates first. `EditContext.Validate()`
   still sees InputNumber's earlier parse error, which only the later `@bind-Value` `onchange` clears.
   That `onchange` runs no recalculation (there is no `@bind-Value:after`), so the form never returns to
   `OnCalculate`.

In scope: `CalculatorForm` with its real `CalculatorFormModel`, `EditForm`, `DataAnnotationsValidator`,
`InputNumber`, `InputCheckbox`, `ValidationMessage`, `PresetResolutionSelect`, `StyledSelect` and the
presentation children. The tests use no reflection, no private access, no copied logic and no stubs for
InputNumber. The test project is not in `BandwidthCalculator.slnx`. CI runs it as a separate gate step
(see Running).

The last `OnCalculate`/`OnInvalid` callback stands in for the result state `Home.razor` would show:
results, or "Configuration needs attention".

## Expected-behaviour source (CONTEXT.md)

- "The UI recalculates after every valid input edit … Invalid or incomplete edits clear stale results
  until the current form is valid again."
- Locked ratio: editing a dimension derives the other. Unlocked: the other dimension is kept and the
  reduced ratio is derived. Editing a ratio part keeps the opposite dimension.
- A preset sets both dimensions and an exact ratio. Identified hardware presets also set their published
  diagonal.

Every case asserts the invariant `Width × RatioHeight == Height × RatioWidth`.

## Event model

`Type(x)` means `input(x)` then `change(x)`, which is the browser order for typing and then leaving the
field. Each `blur` theory row fires the following:

- `false`: only `input("")`. This isolates bug 1.
- `true`: `input("")` then `change("")`. In a real browser, moving focus to the next control does this.

## Predicted results

| Test | Rows | Prediction | First failing assertion (predicted) |
|---|---|---|---|
| `Control_*` (5 facts) | 5 | pass | — |
| `Control_ClearingFieldBlocksAndBlurShowsFrameworkParseError` | 6 | pass | — |
| `ClearedWidth_ThenPreset1920x1080_RepairsAndCalculates` | false / true | **fail / fail** | last callback `invalid` / Width parse message + `aria-invalid` persist |
| `ClearedHeight_ThenLockedWidthEditDerivesHeight_Calculates` | false / true | **fail / fail** | same pattern (Height) |
| `UnlockedRatio_ClearedRatioPart_RepairedByDimensionEdits_Calculates` | false / true | **fail / fail** | same pattern (AspectRatioWidth) |
| `ClearedDiagonal_ThenPresetWithKnownDiagonal_RepairsAndCalculates` | false / true | **fail / fail** | same pattern (DisplayDiagonal) |
| `ClearWidthAndBlur_ThenTypeValidWidthAndBlur_…` | 1 | **fail** | no visible errors after the final change, but last callback is `invalid` |
| `ClearFieldAndBlur_ThenTypeValidValueAndBlur_…` (height, ratio W/H, diagonal, refresh) | 5 | **fail** | as above |
| `ClearedRefresh_UnrelatedPresetDoesNotClearIt_StillBlocks` | 2 | pass | — |
| `MalformedDensity_UnrelatedOptionsDoNotEraseIt_StillBlocks` (`""`, `"0"`) | 2 | pass | — |

That gives 29 cases in total: 15 predicted to pass and 14 predicted to fail.

The `blur=true` failures assume `InputBase` keeps its parse-error store when its `Value` parameter is
changed from outside (by a preset or a derivation). Only a successful `change` on that same input clears
the store. If .NET 10 clears it on parameter change, those rows should fail on the callback assertion
instead.

## Component assembly under test

This project references the diagnostic Razor class library `../WebComponentsUnderTest`, not
`BandwidthCalculator.Web.csproj`. That library compiles the **original** `BandwidthCalculator.Web`
`_Imports.razor`, `Components/*.razor`, `Layout/*.razor` and `Models/*.cs` by file link under
`RootNamespace=BandwidthCalculator.Web`. It excludes `Program.cs`, `App.razor`, `Pages/*` and `wwwroot`.

Why: the first offline restore with the direct Web reference failed only on the browser-wasm runtime packs
(`Microsoft.NET.Sdk.WebAssembly.Pack`, `Microsoft.AspNetCore.App.Internal.Assets`,
`Microsoft.NETCore.App.Runtime.Mono.browser-wasm`). Those packs were not fetched, and the Web project was
not changed. The test sources, all 29 cases, assertions and event sequences are unchanged. Only the
project reference changed, and the now-irrelevant `ValidateExecutableReferencesMatchSelfContained` was
removed. Results therefore validate the component logic under a server-targeted Razor compile and bUnit.
They are **not** a production app build and **not** browser validation. See
`../WebComponentsUnderTest/README.md` for the limitations.

## Running

Both modes compile the actual `BandwidthCalculator.Web` component and model sources by file link, through
`../WebComponentsUnderTest`, and render them with bUnit. Neither mode is a browser-wasm build or browser
validation.

### Local, offline (supervisor)

Use the installed .NET 10 SDK, offline, with no extra packages. The sibling `NuGet.Config` clears all
sources. Restore also visits the referenced diagnostic RCL and library projects, which would otherwise pick
up the repository-root `nuget.config` feeds. Pass the empty config explicitly so every package must come
from the local global-packages cache:

```
dotnet restore tools/WebInteractionTests/WebInteractionTests.csproj --configfile tools/WebInteractionTests/NuGet.Config
dotnet test tools/WebInteractionTests/WebInteractionTests.csproj --no-restore
```

### CI, fresh package cache (`deploy-pages.yml`)

A fresh runner has an empty package cache, so the empty sibling config would fail restore. CI passes the
repository-root `nuget.config` explicitly instead. It has the same feeds the solution restore uses, and the
earlier `Authenticate to GitHub Packages` step has already added credentials. CI uses the workflow's
.NET 10 SDK from `actions/setup-dotnet`:

```
dotnet restore tools/WebInteractionTests/WebInteractionTests.csproj --configfile nuget.config
dotnet test tools/WebInteractionTests/WebInteractionTests.csproj -c Release --no-restore
```

The CI steps only restore and test. They do not publish this project or the diagnostic RCL.

## Assumptions and risks

- **bUnit API (unverified offline):** `TestContext.RenderComponent<T>`, the
  `ComponentParameterCollectionBuilder.Add(EventCallback selector, Action)` overload, `IElement.Input/Change/Click`,
  `JSInterop.Mode`, and bUnit's built-in `ElementReference.FocusAsync` handler.
  `PresetResolutionSelect`/`StyledSelect` call `FocusAsync` after a selection. If strict mode rejects
  that call, the preset and option tests will error rather than fail, and switching `JSInterop.Mode` to
  `Loose` is the documented fallback. No Keel services or components are used by the form.
- **Transitive restore:** bunit 1.40.0 depends on its own transitive packages (AngleSharp, AngleSharp.Css,
  AngleSharp.Diffing, Microsoft.Extensions.*, Components.Web, and so on). These must already be in the
  local cache. If an older Components/Extensions version node is needed only during graph resolution and
  is not cached, restore fails (NU1101/NU1102) without contacting a network.
- **Diagnostic RCL compile:** component namespaces depend on Razor deriving them from each linked
  item's `Link`/`TargetPath`. If that assumption is wrong, the build fails with CS0246 on
  `BandwidthCalculator.Web.Components`/`.Models` (in the RCL or in this test file) before any test runs.
- **Parse message text:** no test asserts exact framework parse-error wording. Tests check for any
  `.validation-message` and for a non-`false` `aria-invalid`.

## bUnit is not a browser

- bUnit fires exactly the events a test names. A browser fires `input` for each keystroke, `change` on
  commit or blur, and focus events that are omitted here. The `blur` rows model the one ordering that
  matters here.
- A browser `<input type="number">` reports malformed text as `""`, so `"abc"` cannot occur. The density
  cases therefore use `""` and `"0"`.
- There is no layout, CSS, tooltip JavaScript, real focus movement, `<details>` open/closed gating or
  `fieldset disabled` behaviour. Elements are reachable whatever their visibility.
- Rendering is synchronous through bUnit's renderer, not the WebAssembly renderer. Async interleavings
  between events in a real browser (for example, a re-render arriving between `input` and `change`) are
  not modelled.
- The results panel is not rendered. The callback log stands in for it, so `Home.Calculate` exceptions
  (such as unsupported timings) are outside scope.
