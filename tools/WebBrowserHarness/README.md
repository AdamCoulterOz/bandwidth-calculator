## Measured status, 2026-11-09 UTC

Offline restore was attempted and failed with NU1101: Microsoft.AspNetCore.App.Internal.Assets is not cached. No build or server run occurred. Browser interaction was separately unavailable because the computer was locked. No packages were fetched and no credentials were accessed. Program.cs uses ephemeral data protection to avoid creating a persistent key ring if run later.

# WebBrowserHarness (diagnostic, loopback-only)

**Status: UNRUN.** Written with Read/Glob/Grep/Edit/Write only. It has not been restored, built or run, and
nothing below has been observed.

**This is not the production app.** It is not in `BandwidthCalculator.slnx`, CI does not build it, and it is
not published or deployed. It serves only `http://127.0.0.1:5387`.

## Purpose

The bUnit tests in `../WebInteractionTests` check event order and callbacks. They cannot show what a real
browser keeps in an `<input>` when a re-render leaves `InputNumber`'s bound value unchanged. For example,
after the user clears a field and the form "repairs" it to the same value, does the DOM still show `""`?
They also cannot show where focus goes. This host renders the **real** `CalculatorForm` (and through it
`RecoverableInputNumber`, `PresetResolutionSelect` and `StyledSelect`) in a real browser with genuine
interactive-server Blazor rendering, so real `input`/`change`/blur, focus, the preset menu, the ratio lock
and same-value preset repair can be checked by hand or with browser devtools.

## What it is

| File | Role |
|---|---|
| `WebBrowserHarness.csproj` | `Microsoft.NET.Sdk.Web`, `net10.0`. Has **no** `PackageReference`. Its only reference is `ProjectReference ../WebComponentsUnderTest/WebComponentsUnderTest.csproj`, which already brings the linked Web sources, `../../BandwidthCalculator` and `Microsoft.AspNetCore.Components.WebAssembly` 10.0.9. Workstation, non-concurrent GC with `System.GC.HeapHardLimit` = 512 MiB in `runtimeconfig.json`. |
| `Program.cs` | `AddRazorComponents().AddInteractiveServerComponents()`, `MapStaticAssets()`, `MapRazorComponents<App>().AddInteractiveServerRenderMode()`. Kestrel listens on `IPAddress.Loopback:5387` only. After start, the program exits with code 1 unless the only bound address is `http://127.0.0.1:5387`. Host filtering allows `127.0.0.1` and `localhost` only. Environment is fixed to `Development` so framework static web assets are served from build output. |
| `Components/App.razor` | Static HTML shell with a `Router` and the local `<script src="_framework/blazor.web.js">`. Minimal inline harness CSS. No remote CSS, fonts or scripts. |
| `Components/Pages/Harness.razor` | `@page "/"` with `InteractiveServerRenderMode(prerender: false)`. Renders `<CalculatorForm @key="_model" Model ErrorMessage OnCalculate OnInvalid>` exactly as `Pages/Home.razor` does, including Home's calculate and invalidate logic for `ErrorMessage`, alongside a diagnostics panel and a **Reset** button. |
| `NuGet.Config` | Clears every package source. |
| `Directory.Build.props/.targets`, `global.json` | Isolation. The empty MSBuild files stop the upward search. `global.json` selects an installed 10.0.x SDK (`latestFeature`, no prerelease). It is honoured only when `dotnet` runs from this folder. |

No component markup is copied: `CalculatorForm` and its children come from the RCL, which links the original
`BandwidthCalculator.Web` sources.

### Diagnostics panel

Every value has a stable `id` for devtools or automation:

- `diag-renderer` should read `Server; interactive=true`.
- Run state: `diag-run`, `diag-snapshot-source`.
- Callbacks: `diag-last-callback`, `diag-callback-count`, `diag-calculate-count`, `diag-invalid-count`, and `diag-log` (oldest first, capped at 200).
- Calculation: `diag-calculation`, `diag-error-message`.
- Model values: `diag-width`, `diag-height`, `diag-ratio`, `diag-ratio-locked`, `diag-ratio-invariant`, `diag-preset`, `diag-diagonal`, `diag-density`, `diag-refresh`.

The panel shows **model** state, not DOM state. It re-renders on every `OnCalculate`/`OnInvalid`. Events
that raise no callback (the lock toggle, a bare `change`, menu open/close) do not update it until you click
**Refresh snapshot**. That click moves focus, so finish the step under observation first.

**Reset** creates a new `CalculatorFormModel`. The `@key` then recreates the form and every input, and the
counters and log are cleared, with `diag-run` incremented. Unlike Home, the harness does not calculate on
first render, so a fresh run shows 0 callbacks.

## Supervisor commands (offline)

Run them from this folder so `global.json` and `NuGet.Config` apply. `--configfile` makes the referenced
projects use the empty config too, instead of the repository-root `nuget.config` feeds.

```
cd tools/WebBrowserHarness
dotnet --version                       # expect 10.0.x
dotnet restore WebBrowserHarness.csproj --configfile NuGet.Config
dotnet build   WebBrowserHarness.csproj --no-restore
DOTNET_GCHeapHardLimit=0x20000000 dotnet run --project WebBrowserHarness.csproj --no-build --no-launch-profile
```

Open `http://127.0.0.1:5387/` in a local browser and stop the server with Ctrl+C. The environment variable
duplicates the 512 MiB limit in case `runtimeconfig.json` is not honoured. Its value is hexadecimal.

### Expected blocker to check first (unverified)

As far as I know, in .NET 10 `_framework/blazor.web.js` is delivered as a framework **static web asset** from
`Microsoft.AspNetCore.App.Internal.Assets`, and the Web SDK references that package implicitly. It is no
longer an embedded resource in the shared framework. That package is one of the three that failed the
earlier offline WASM restore (see `../WebComponentsUnderTest/README.md`). If restore reports
NU1101/NU1102 for it, this host is blocked offline. **Do not** work around this by copying `blazor.web.js`,
adding a source, or setting `RequiresAspNetWebAssets=false` (the page would load without interactivity).
Report the error instead. If restore succeeds but `/_framework/blazor.web.js` returns 404, report that too.

Other things that could break the build:

- `Microsoft.AspNetCore.Components.WebAssembly`'s `build/*.props` is imported transitively. This also happens
  in normal Blazor Web App server projects, but here it is unverified.
- Version skew between the shared framework and the 10.0.9 Components packages that flow from the RCL.

## Suggested browser checks (record observations; no outcomes are predicted here)

Before each scenario, click **Reset**. In devtools, record `document.querySelector('#width').value` (or
the relevant id), its `aria-invalid` and `class`, any `.validation-message` text, `document.activeElement.id`,
and the diagnostics values.

1. **Smoke:** `diag-renderer` shows `Server; interactive=true`. Type `1920` in `#width` and press Tab.
2. **Ratio lock:** click the lock button (`aria-pressed` toggles), then Refresh snapshot. Edit `#width`
   and `#height` with the lock on and with it off.
3. **Preset menu:** click `#resolution-preset` and choose an option. Check that the menu closes and that
   focus returns to the trigger. Then try ArrowDown, Escape, and Tab away (focusout closes the menu after
   50 ms).
4. **Same-value preset repair:** clear `#width` (select all, Delete). Choosing a preset moves focus, so
   `change("")` fires first. Then choose **3840 × 2160**, which is the current value. Does `#width` show
   `3840` again? Do the parse error, `aria-invalid` and the last callback clear? Repeat with a different
   preset as a control.
5. **Same-value retype:** clear `#width`, Tab, type `3840`, Tab.
6. **Diagonal repair:** clear `#display-diagonal`, Tab, and choose an Apple preset with a known diagonal.
   Repeat with the default 27 in and **5120 × 2880** (same diagonal).
7. **Density:** type into `#pixel-density`, then Tab. Check the normalised text and the derived width and
   height. Also try clearing it and entering `0`.
8. **Reproducibility:** after any scenario, Reset. Check that inputs show the defaults, that the counters
   are 0 and that `diag-run` has incremented.

## Server versus WebAssembly: limitations

- **Different runtime and renderer.** Components run on CoreCLR on the server under `RemoteRenderer` and
  communicate with the browser over a SignalR circuit. Production runs Mono/WASM in-process under
  `WebAssemblyRenderer`. Here, every DOM event is an asynchronous round trip, so typing can run ahead of
  render batches and event/render interleaving can differ from WASM. Treat timing-sensitive differences as
  inconclusive about production. I expect render-tree diffing and DOM patching, which decide whether an
  unchanged bound value rewrites the `<input>`, to be shared by both modes because `blazor.web.js` uses the
  same browser renderer. That has not been verified here.
- **Different assembly and build.** The components come from `WebComponentsUnderTest`, compiled by the
  Razor SDK against the server shared framework. They are not trimmed, AOT-compiled or fingerprinted, and
  they are not `BandwidthCalculator.Web`.
- **Not the production page.** There is no `Home` results panel, no header or footer, no production CSS,
  no Keel styles, no fonts and no `tooltips.js`. Layout, visibility, tooltip behaviour and focus styling are
  not representative. Native `<details>` and `fieldset disabled` behaviour does still apply.
- **Single local user.** There is no prerendering, no reconnection tuning and no persistence. A server
  restart or circuit loss resets state, so reload the page.
