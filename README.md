<div align="center">
  <img src="VSCodeExtension/icons/txl-language.png" alt="TXL language icon" width="108" height="108">
  <h1>TXL · Terse eXtensible Language</h1>
  <p><strong>A small language for building native Windows desktop apps.</strong><br>Write readable TXL. Compile it into a self-contained WPF application.</p>
  <p>
    <a href="https://github.com/realTimexo/TXL-framework/releases"><img src="https://img.shields.io/github/v/release/realTimexo/TXL-framework?display_name=tag&label=latest%20release" alt="Latest GitHub release"></a>
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-2f855a.svg" alt="MIT license"></a>
    <img src="https://img.shields.io/badge/.NET-9.0-512BD4.svg" alt="Requires .NET 9 SDK to build">
    <a href="https://github.com/realTimexo/TXL-framework/actions/workflows/ci.yml"><img src="https://github.com/realTimexo/TXL-framework/actions/workflows/ci.yml/badge.svg" alt="CI workflow"></a>
  </p>
  <p><a href="https://timexo.wuaze.com/coffee"><img src="https://img.shields.io/badge/%E2%98%95%20Buy%20me%20a%20coffee-timexo.wuaze.com%2Fcoffee-ffdd00?style=for-the-badge&labelColor=3b2a1a" alt="Buy me a coffee"></a></p>
  <p><a href="https://txl.wuaze.com/">Website</a> · <a href="Documentation/GRAMMAR.md">Language guide</a> · <a href="Documentation/BUILD-WINDOWS.md">Install and build</a> · <a href="CHANGELOG.md">Changelog</a> · <a href="CONTRIBUTING.md">Contribute</a></p>
</div>

TXL is a line-oriented language and compiler for native Windows desktop interfaces. The compiler emits WPF applications for .NET 9; it does **not** generate a web app. This repository includes the compiler, runtime template, VS Code extension, examples, documentation, and an installable `txl` CLI.

## 2D games

TXL can also build complete 2D games (tile maps, characters, quests, combat, save slots) with the same simple syntax. See [Documentation/GAME.md](Documentation/GAME.md) and `txl --preview Examples/Adventure`.

## Install and build

Quick install: `npm install -g txl-cli` or `dotnet tool install -g Txl.Cli` (needs the .NET 9 SDK). VS Code: [TXL Syntax Support](https://marketplace.visualstudio.com/items?itemName=Timexo.txl-language) on the Marketplace.

The Windows installer sets up the .NET 9 SDK in your user profile when needed, installs the latest TXL compiler as a per-user .NET global tool, and adds the tool directory to your user PATH. It does not require administrator rights. “Global” means available to your Windows user from any terminal, not installed machine-wide.

```powershell
$installer = Join-Path $env:TEMP 'install-txl.ps1'
Invoke-WebRequest 'https://raw.githubusercontent.com/realTimexo/TXL-framework/main/Installer/install.ps1' -OutFile $installer
powershell -NoProfile -ExecutionPolicy Bypass -File $installer
```

Open a new terminal, change to a TXL project folder, then run:

```powershell
txl --version
txl --update  # update the global compiler to the latest GitHub release
txl --check
txl --build
```

If you already have TXL v0.6.0 or earlier, rerun the installer command above once: older CLI versions do not recognize `txl --update`. After that one-time update to v0.7.0, use `txl --update` for later releases.

Pass a project path when you are elsewhere: `txl --build C:\Projects\MyApp`. The app is written to `dist\<AppName>\<AppName>.exe`. If the app uses images or videos, distribute that entire output folder, including `content`. The compiler needs the .NET 9 SDK to build; the generated app is self-contained and does not need TXL installed on the target PC. Apps that use `html`/`embed` also need the Microsoft Edge WebView2 Runtime; it is included with Windows 11, and the app shows an install link if it is missing.

The installer downloads the latest compiler package from [GitHub Releases](https://github.com/realTimexo/TXL-framework/releases). The CLI and installer require a published release package; see [Releases and versioning](#releases-and-versioning) for the release process.

## A TXL sample

```txl
window (
  title: Reading List
  size: 1100x760
  mode: normal
)

style (
  main:
    font = Segoe UI
    background = #172033
    color = #F4F7FB
  button:
    background = #1677D2
    color = white
    padding = 10
)

actions (
  hello(click):
    alert = Hello from TXL.
)

group = home (
  layout = vertical
  text.headline = What are you reading?
  input = Add a title
  button(hello) = Show a native message
)
```

An input's assigned text is its placeholder; it is not submitted until the user types. See the [TXL grammar guide](Documentation/GRAMMAR.md) for exact syntax, examples, and current runtime limits.

## Examples and editor support

- [`Examples/Hello`](Examples/Hello) — a minimal project.
- [`Examples/Starter`](Examples/Starter) — a small starter layout.
- [`Examples/Calculator`](Examples/Calculator) — add, subtract, multiply, and divide with bound runtime state.
- [`Examples/TodoList`](Examples/TodoList) — add, check, remove, and persist tasks locally.
- [`Examples/PageNavigation`](Examples/PageNavigation) — `main.txl` is the only startup page; a button opens the root-level `test.txl` route.
- [`Examples/AllFeatures`](Examples/AllFeatures) — a documented sample covering imported functions, JSON collections, guarded file access, HTTP, timers, SQLite parameters/transactions, dialogs, UI state, media, and more. Its small local MP4 makes the media example portable.

The VS Code extension provides highlighting (including HTML inside quoted `html`/`embed` values), snippets, context-aware completions, hover help, formatting, a TXL file-icon theme, and **TXL: Preview Active Project**. The preview opens a native WPF window on Windows; it is not an embedded editor view. Install the `.vsix` from the release assets using **Extensions: Install from VSIX...**, then choose **TXL File Icons** in **File → Preferences → File Icon Theme** if you want the custom file icon theme.

## Build from source

Requirements: .NET SDK 9.0.200 or an allowed .NET 9 feature-band SDK. Windows is required to run and visually test WPF apps. Linux can check TXL syntax and cross-publish Windows apps when the SDK downloads the Windows reference packs.

```powershell
dotnet --version
dotnet build .\TXL.slnx
dotnet run --project .\Tests\Txl.Tests\Txl.Tests.csproj
dotnet run --project .\Compiler\Txl.Cli -- --check .\Examples\AllFeatures
dotnet run --project .\Compiler\Txl.Cli -- --build .\Examples\AllFeatures
```

The lightweight regression harness is also run by the GitHub Actions CI workflow.

## Current scope

TXL keeps the language intentionally small. `set`, `if`, `repeat`, `for`, and components expand during compilation. `state` persists text and JSON arrays/objects, and the built-in todo list supports local persistence. Project-relative imports load libraries; custom functions currently have a single return expression. Runtime actions include confined app-data files, HTTP GET/JSON POST (asynchronous I/O), repeating UI timers, and SQLite with named parameters and explicit transactions. Action calls can use `try(operation(...),errorState)` to await and catch a runtime failure. Since 0.10 the runtime also has user-written `async` routines with `await`/`start`/`awaitAll`/`awaitAny`/`cancel`/`timeout`/`parallel`, `try`/`catch`/`finally`, a global `onerror` handler, background workers (`worker`, `workerEvery`), and TCP/UDP sockets (loopback by default). HTTP, SQLite and file actions no longer block the UI thread. See the grammar guide for exact syntax and limitations.

There is no hot reload, embedded VS Code preview, component inspector, inline preview diagnostics, responsive layout system, a TXL-level thread API beyond tasks and workers, TLS sockets, or custom modal form builder. Gradients and theme switching are not implemented. TXL supports `if`/`else`, five headline sizes, style-driven alignment and group layout, rounded buttons, basic strokes and shadows, HTML embedding through Microsoft Edge WebView2, safe `mailto:` actions, compiled multi-page navigation, and HTTPS TTF/OTF font packaging. WPF appearance, WebView2 Runtime availability and YouTube playback, keyboard routing, navigation, fonts, media, and the Windows permission-based updater recovery require real Windows checks. The [language guide](Documentation/GRAMMAR.md) distinguishes implemented features from limitations.

## Releases and versioning

The [GitHub Releases page](https://github.com/realTimexo/TXL-framework/releases) is the source for published compiler packages, VS Code `.vsix` files, and Windows sample builds. Release notes are maintained in [`CHANGELOG.md`](CHANGELOG.md). A tagged `v*` release runs the Windows workflow, builds the CLI NuGet tool, packages the VS Code extension, and compiles the AllFeatures example. Stable releases also attach the PowerShell installer; prereleases omit that stable-only script and use separate tool-path installation instructions. The latest-stable updater and standard installer do not select prereleases. Releases are not created merely by changing the changelog.

## Contributing

TXL is open source under the MIT license. Bug reports, documentation fixes, language proposals, examples, and code contributions are welcome. Start with [`CONTRIBUTING.md`](CONTRIBUTING.md) for the small-project workflow, expectations for syntax changes, and test commands. If you find a problem, open a GitHub issue with a minimal `.txl` example and the exact diagnostic or behavior you saw.

## Privacy and code signing

TXL has no telemetry and does not transfer any information to other networked systems unless you request it. Read the full [privacy policy](PRIVACY.md) ([web version](https://txl.wuaze.com/privacy.html)).

Free code signing for Windows release binaries is provided by [SignPath.io](https://signpath.io/), with a certificate by the [SignPath Foundation](https://signpath.org/). Code signing policy: only artifacts built from this repository by its GitHub Actions workflow are signed; releases are approved by the maintainer, Timexo Neumann.

## Uninstall

`txl --uninstall` removes TXL from your user account: the global tool, its data folders and PATH entries. Add `--dry-run` to preview, `--yes` to skip the prompt, and `--remove-sdk` to also remove a .NET SDK that the TXL installer put there. Your own projects are never touched.

## ☕ Support TXL

TXL is free, MIT-licensed and built in spare time. If it saves you time, please **[buy me a coffee](https://timexo.wuaze.com/coffee)** — it directly pays for new features (image processing, cameras, ShiftTracker…). Starring the repo and telling a friend helps just as much.
