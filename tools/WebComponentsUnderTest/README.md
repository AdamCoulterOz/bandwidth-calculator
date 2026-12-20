# WebComponentsUnderTest (diagnostic Razor class library)

**Status: MEASURED, 2026-11-09 UTC.** Offline linked-source restore/build and all 39 component tests pass. Hosted CI and real-browser/WebAssembly validation remain unverified. Original design notes follow. Written with Read/Edit/Write only. It has not been restored, built or tested. Nothing
here has been observed yet.

**This is not a production build and not browser validation.** It is not in `BandwidthCalculator.slnx`, and
nothing ships it. CI builds it only as a project reference of the `tools/WebInteractionTests` restore/test
gate in `deploy-pages.yml`. CI never publishes it. It exists only so `tools/WebInteractionTests` (bUnit)
can compile the real Web components without the browser-wasm runtime packs.

## Why it exists: the initial restore blocker

`tools/WebInteractionTests` first referenced `BandwidthCalculator.Web/BandwidthCalculator.Web.csproj`
directly. That project uses `Microsoft.NET.Sdk.BlazorWebAssembly` and is a browser-wasm executable. An
offline restore with the empty `NuGet.Config` failed **only** on the browser runtime packs that the
WebAssembly SDK adds:

- `Microsoft.NET.Sdk.WebAssembly.Pack`
- `Microsoft.AspNetCore.App.Internal.Assets`
- `Microsoft.NETCore.App.Runtime.Mono.browser-wasm`

The test and library packages restored. Those packs were not installed or fetched, and the Web project
was not modified.

## What it compiles

A `Microsoft.NET.Sdk.Razor` class library (`net10.0`, `FrameworkReference Microsoft.AspNetCore.App`,
`RootNamespace=BandwidthCalculator.Web`). It **links** the original files. Nothing is copied or stubbed,
there is no reflection, and no production file has conditional edits:

| Original (`BandwidthCalculator.Web/…`) | Link / TargetPath | Resulting namespace |
|---|---|---|
| `_Imports.razor` | `_Imports.razor` | applies to all linked `.razor` |
| `Components/*.razor` (10 files) | `Components/<name>.razor` | `BandwidthCalculator.Web.Components` (Razor-derived) |
| `Layout/*.razor` (`MainLayout`) | `Layout/<name>.razor` | `BandwidthCalculator.Web.Layout` (Razor-derived) |
| `Models/*.cs` (5 files) | `Models/<name>.cs` | `BandwidthCalculator.Web.Models` (declared in source) |

`Layout` is linked because the original `_Imports.razor` has `@using global::BandwidthCalculator.Web.Layout`.
Without a type in that namespace, every component would fail with CS0246.

**Excluded** (startup, routing, browser host): `Program.cs`, `App.razor`, `Pages/Home.razor`,
`Pages/NotFound.razor`, `wwwroot/**` (including `index.html`, `css/app.css` and `js/tooltips.js`),
and `Properties/launchSettings.json`. No component or layout references any of these.

**References:**

- `../../BandwidthCalculator/BandwidthCalculator.csproj`, the real library, which brings `UnitsNet`.
- `Microsoft.AspNetCore.Components.WebAssembly` 10.0.9, the same version as the Web project. It is
  needed only because the original `_Imports.razor` has
  `@using Microsoft.AspNetCore.Components.WebAssembly.Http`, which would otherwise fail with CS0246.
  The repo-local `BandwidthCalculator.Web/obj/project.assets.json` shows its full dependency graph
  (Components.Web, JSInterop.WebAssembly, Extensions.Configuration.*/Logging 10.0.9) resolved, so it is
  expected to be cached. This was not checked against the package cache, which is out of scope here.
- **Keel is not referenced.** Only `Program.cs` uses it (`using Keel;`, `AddKeel()`), and that file is excluded.

## Namespace mechanism (assumption to verify at build)

Razor generates a component's namespace from `RootNamespace` plus the folder of the item's `TargetPath`.
`AssignTargetPath` takes `TargetPath` from `Link` when `Link` is set. `_Imports.razor` scoping also uses
`TargetPath`, so linking it at the root makes it apply to `Components/` and `Layout/`. If the build
reports `CalculatorForm` in an unexpected namespace (for example
`BandwidthCalculator.Web.BandwidthCalculator.Web.Components`), or reports `_Imports` usings missing
inside components, this assumption is wrong. Report it rather than working around it.

## Limitations compared with the real app

- Compiled by the server-targeted Razor SDK against the `Microsoft.AspNetCore.App` shared framework, not
  by the BlazorWebAssembly SDK against browser-wasm. Assembly name is `WebComponentsUnderTest`, not
  `BandwidthCalculator.Web`. Implicit global usings come from the Razor SDK, not the BlazorWebAssembly SDK.
  The linked sources use neither SDK's extra usings, but a difference would only appear as a compile error.
- No IL trimming, AOT, Mono interpreter, static web assets, CSS or JS. `tooltips.js` is not loaded.
- `Microsoft.AspNetCore.Components.WebAssembly`'s `build/net10.0/*.props` is still imported by this
  non-WASM project. Its effect here is unverified.
- Rendering in tests uses bUnit's renderer, not `WebAssemblyRenderer`. Results say nothing about browser
  event timing, layout or focus. See `../WebInteractionTests/README.md` ("bUnit is not a browser").

## Restore / build (supervisor, offline)

The sibling `NuGet.Config` clears every source. Via the test project (preferred):

```
dotnet restore tools/WebInteractionTests/WebInteractionTests.csproj --configfile tools/WebInteractionTests/NuGet.Config
dotnet build   tools/WebInteractionTests/WebInteractionTests.csproj --no-restore
dotnet test    tools/WebInteractionTests/WebInteractionTests.csproj --no-restore --no-build
```

Standalone (isolates RCL compile errors):

```
dotnet restore tools/WebComponentsUnderTest/WebComponentsUnderTest.csproj --configfile tools/WebComponentsUnderTest/NuGet.Config
dotnet build   tools/WebComponentsUnderTest/WebComponentsUnderTest.csproj --no-restore
```
