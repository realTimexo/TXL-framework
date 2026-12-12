# Changelog

Notable changes to TXL are recorded here. Versions follow semantic versioning where practical. The release page contains distributable packages and release-specific installation links.

## [0.12.0]

### Fixed / improved in 0.12.0 (prerelease)
- Games: keys now work as soon as the window is active (no click-to-focus needed), menus and dialogue can be used with the mouse (hover + click), left click = talk/open, right click = attack, `Z` also confirms.
- Checkboxes: new own template, so the tick shows on click and stays visible without hovering, in every theme.
- `Examples/SelfTest`: fixed two wrong tests (`toggle` used the runner's own `running` state; `append` needs a quoted value to keep a leading space: `append = t_a," world"`).
- Releases: the Windows batch installer is attached to every release (also prereleases) as `TXLInstaller.bat`; `TXLInstaller.bat prerelease` / `install.ps1 -Prerelease` install the newest prerelease.
- Tags like `v0.12.0-beta.1` are prereleases; the package version follows the tag.
- Install with `npm install -g txl-cli` (installs the .NET tool) or `dotnet tool install -g Txl.Cli`. The release workflow can publish to NuGet, npm and the VS Code Marketplace when the secrets `NUGET_API_KEY`, `NPM_TOKEN`, `VSCE_PAT` exist.
- VS Code extension **TXL Syntax Support**: new description, keywords, categories, README and changelog; Marketplace: https://marketplace.visualstudio.com/items?itemName=Timexo.txl-language

### Added in 0.12.0
- 2D games: `game`, `map`, `tile`, `player`/`npc`/`enemy`, `item`, `quest`, `dialogue`, `chest`, `trigger`, `menu`, `ability`, `effect`, `sound` blocks and the `canvas` element. See `Documentation/GAME.md` and `Examples/Adventure`.
- Tiled (.tmj) map import, save slots, controller support, lighting, day/night, weather and particles.
- Actions `gameSave`, `gameLoad`, `gamePause`, `gameResume`, `gameRun`, `gameGet`.

### Fixed in 0.12.0
- Vision projects now compile (missing imports and camera property lookup).
- `change` actions are now connected to their controls.
- Quoted text on the right of an assignment stays text.
- `onerror` receives every failure, one after another; `break`/`continue` in `finally` work.
- Safer processes, locks, sockets (TLS handshake limit, loopback UDP), camera and ShiftTracker handling.

## [0.11.0]

### Added in 0.11.0

- **Image processing**: pixel access, HSV conversion and masks, automatic marker colour, flood fill, integral images, moments, blobs and contours (`cv*`).
- **Cameras**: verified resolution and FPS, `camAuto` reconnect, frame buffer with timestamps, camera properties, status events, UI-friendly processing.
- **Timing**: `clock`, `delayPrecise`, `workerThread`.
- **ShiftTracker**: `shift*` actions (training, weighted classification, smoothing, V1/V2/Hold, keyboard and vJoy output) plus `Libraries/ShiftTracker` and `Examples/ShiftTracker`.
- Donate link (https://timexo.wuaze.com/coffee) on the website, README, CLI and VS Code status bar.

### Fixed in 0.11.0

- Windows vision backend missing `using System.IO`.
- Review fixes: full queues report an error, `finally` propagates break/continue, serialized `onerror`, process table reservation and cleanup, lock re-entry error, atomic destructuring, short-circuit `&&`/`||`, JSON path suffix check, function depth through interpolation, `change` events wired up, computed-cycle detection, quoted assignment text, literal file paths with braces, socket and camera capacity reservation, UDP loopback binding, TLS stream disposal, ordered state saves.
- Known limit: `procRun` timeout kills the process tree but does not track grandchildren that already detached.


### Added

- **Simple assignments**: `count = 5`, `count += 1`, `log += item`, `name = hello {who}` in actions and `async` routines; `q, r = divide(17, 5)` receives several return values. Unknown names get a "Did you mean …?" error.
- **`{name}` text holes** everywhere (`text = Hello {name}`); `${…}` still works. Text, buttons, `if` and `for` over runtime `state` are reactive. `computed = total: price * qty` keeps a state up to date.
- **Functions** return several values (`return = a, b`) and share one expression engine at compile time and runtime.
- **Standard library**: `json*`, `now`, `uuid`, `random`, `env`, `fileList/Copy/Move/Size`, `dir*`, `proc*` (run, start, read, write, wait, kill) and `shared*`/`queue*` plus `lock = name (` for shared-memory threading.
- **TLS sockets**: `tlsConnect` and `tlsListen` (.pfx certificate); all `tcp*` actions work on them.
- **Themes** (`theme = dark (`, `@accent`, `setTheme`, `toggleTheme`, `{theme}`), **gradients** (`linear(90, #f00, #00f)`, `radial(...)`), **modal forms** (`modal = name (`, `showModal`, `closeModal`) and **responsive layouts** (`layout = wrap`, `layout = responsive(600)`).
- **Hot reload**: `txl --watch` restarts the preview when a file changes and keeps the running app if the change has errors.
- **Modules**: `import = helpers` finds `helpers.txl`, `modules/helpers.txl` or `lib/helpers.txl`; modules can ship functions, components, styles, themes and modals.
- Devices: webcam (`cam*`), OpenCV (`cv*`), native keyboard (`kb*`), vJoy (`vjoy*`) and a `frame` element.
- Example `Examples/NewSyntax`.

### Changed

- The language is now called Terse eXtensible Language.

### Fixed

- The `start` file from `info.json` now always controls window title, size, mode and `main` styles; other `.txl` files in the project (for example `test.txl`) can no longer override them.
- HTML/embed fragments that contain only an `<iframe>` now fill the whole view: no page margin, no scrollbar and no background around the frame.

### Changed

- Website footer now reads "TXL ● Timexo Studios".



### Added

- **Simple assignments**: `count = 5`, `count += 1`, `log += item`, `name = hello {who}` in actions and `async` routines; `q, r = divide(17, 5)` receives several return values. Unknown names get a "Did you mean …?" error.
- **`{name}` text holes** everywhere (`text = Hello {name}`); `${…}` still works. Text, buttons, `if` and `for` over runtime `state` are reactive. `computed = total: price * qty` keeps a state up to date.
- **Functions** return several values (`return = a, b`) and share one expression engine at compile time and runtime.
- **Standard library**: `json*`, `now`, `uuid`, `random`, `env`, `fileList/Copy/Move/Size`, `dir*`, `proc*` (run, start, read, write, wait, kill) and `shared*`/`queue*` plus `lock = name (` for shared-memory threading.
- **TLS sockets**: `tlsConnect` and `tlsListen` (.pfx certificate); all `tcp*` actions work on them.
- **Themes** (`theme = dark (`, `@accent`, `setTheme`, `toggleTheme`, `{theme}`), **gradients** (`linear(90, #f00, #00f)`, `radial(...)`), **modal forms** (`modal = name (`, `showModal`, `closeModal`) and **responsive layouts** (`layout = wrap`, `layout = responsive(600)`).
- **Hot reload**: `txl --watch` restarts the preview when a file changes and keeps the running app if the change has errors.
- **Modules**: `import = helpers` finds `helpers.txl`, `modules/helpers.txl` or `lib/helpers.txl`; modules can ship functions, components, styles, themes and modals.
- Devices: webcam (`cam*`), OpenCV (`cv*`), native keyboard (`kb*`), vJoy (`vjoy*`) and a `frame` element.
- Example `Examples/NewSyntax`.

### Changed

- The language is now called Terse eXtensible Language.

### Fixed

- The `start` file from `info.json` now always controls window title, size, mode and `main` styles; other `.txl` files in the project (for example `test.txl`) can no longer override them.
- HTML/embed fragments that contain only an `<iframe>` now fill the whole view: no page margin, no scrollbar and no background around the frame.

### Changed

- Website footer now reads "TXL ● Timexo Studios".

## [0.10.1] — 2026-12-02

### Added

- A self-test example covering core language, runtime, networking, and database features.
- Branded website error pages, improved routing/security settings, updated documentation, and release resources.

### Changed

- Async routine parsing, task handling, timeouts, error reporting, and network connections are more reliable.
- State updates and embedded HTML defaults are handled more consistently.
- The CLI help lists `run`, `update`, and `uninstall` aliases with the project argument.
- The website footer now reads "TXL ● Timexo Studios" and the documentation examples use routine-local socket connections.

### Fixed

- The `start` file from `info.json` now always controls window title, size, mode, and `main` styles; other `.txl` files cannot override them.
- HTML/embed fragments containing only an `<iframe>` now fill the whole view without page margin, scrollbars, or a background around the frame.
- The SDK uninstall preserves unrelated tools and files.
- Generated applications no longer retain stale files from previous builds.

### Validation

- GitHub CI passed the solution build, regression suite, and AllFeatures syntax check.
- Windows/.NET runtime behavior and WPF visuals still require validation on a Windows user session.

## [0.10.0] — 2026-11-28

### Added

- User-written `async` routines with `await`, `start`/`awaitAll`/`awaitAny`/`cancel`, `timeout`, `parallel`, `try/catch/finally`, `throw`, loops and `onerror`.
- Background workers (`worker`, `workerEvery`, `workerPost/Receive/Stop/Join`) and TCP/UDP sockets (loopback by default, handle and size limits).
- `txl --uninstall` (`--dry-run`, `--yes`, `--remove-sdk`) for a complete, clean removal.
- Compile-time validation of action names and argument counts; `Examples/AsyncNetwork`.

### Fixed

- HTTP, SQLite and file actions no longer block the UI thread; actions in a click now run strictly in sequence.
- Thread-safe state with debounced, atomic saves; cleaner shutdown.
- YouTube/iframe "player configuration error 153": HTML is served from a virtual https host with a referrer policy.
- Stale files no longer linger in the generated content folder.
- Website pages expanded; `.reveal` content can no longer stay invisible.

## [0.9.0] — 2026-11-27

### Added

- Promoted the 0.9 runtime and editor work to stable: imported modules, custom functions, JSON arrays/objects, confined app-data files, HTTP GET/JSON POST, timers, SQLite parameters/transactions, scoped error handling, WebView2 HTML embedding, VS Code HTML highlighting, and compiled page navigation.
- Corrected the stable release artifacts so the CLI NuGet package, VS Code extension, and `v0.9.0` tag all carry version `0.9.0`. The release workflow now rejects mismatched CLI and extension versions before packaging.

### Validation

- The solution builds and all 50 regression tests pass. The CLI package installs from an isolated local NuGet source and reports `TXL 0.9.0`; the VSIX manifest and lockfile both report `0.9.0`. The GitHub Windows workflow performs the release build and app packaging.
- Visual WPF behavior, YouTube playback, and Windows user-machine updater execution still require direct Windows checks.

## [0.9.0-preview.2] — 2026-11-25

### Fixed

- Replaced the legacy WPF WebBrowser with Microsoft Edge WebView2 so trusted inline HTML, local/remote pages, and YouTube iframe embeds render using Chromium. A clear install link appears if the WebView2 Runtime is missing.
- Added embedded HTML TextMate scopes for quoted `html = "..."` and `embed = "..."` values in VS Code, and registered both names as element syntax.
- Added a dedicated two-page example and regression coverage proving that `info.json`'s start file is the only startup page and a button action navigates to another compiled `.txl` file.

### Validation

- GitHub's Windows release workflow passed: tag/version validation, the 50-test harness, CLI package, VSIX, self-contained AllFeatures and PageNavigation apps, and source archives all succeeded. WPF rendering and actual YouTube playback still need visual testing on Windows with the WebView2 Runtime installed.

## [0.9.0-preview.1] — 2026-11-25

### Added

- Recursive project-relative library imports with traversal, symlink, missing-file, and cycle checks; custom functions with parameters, one return expression, bounded recursion, and compile-time/runtime invocation.
- JSON-backed runtime arrays and objects, plus app-data file read/write/append/delete operations confined to the per-user application data directory.
- HTTP GET and JSON POST actions using asynchronous I/O, repeating WPF timers, and SQLite query/execute/scalar APIs with bound named parameters and begin/commit/rollback transactions.
- Runtime action error boundaries that can await a nested operation, catch its exception, and store the message in state; page-construction try/catch/throw remains available.
- Version-specific isolated updater recovery for the reported Windows `.store\txl.cli` access-denied failure, avoiding deletion or modification of the locked global tool cache.

### Validation and limits

- The solution builds in the Linux sandbox; 50 console regression tests pass; the AllFeatures example passes `txl --check` and cross-publishes as a Windows x64 self-contained application. Its generated WPF runtime includes database parameters/transactions and runtime action error handling.
- This preview does not expose user-written general-purpose `async`/`await`, arbitrary socket networking, database connection pooling, or background worker threads. TXL functions currently have a single return expression and collection loops/components expand at compile time.
- GitHub's Windows release workflow passed: tag/version validation, the 50-test regression harness, CLI package, VSIX, and self-contained Windows AllFeatures app all succeeded; the prerelease was published with CLI, VSIX, app, and source ZIP assets. Visual WPF behavior and the exact access-denied condition on the user's Windows machine still require manual Windows verification.

## [0.8.0] — 2026-11-23

### Added

- `if`/`else` compile-time branch selection with a diagnostic for orphaned `else` blocks; apostrophes in ordinary text no longer trigger quote errors.
- `text.headline1` through `text.headline5`, with `text.headline` retained as an alias.
- Rendered alignment, style-derived group layout, rounded buttons, basic border/stroke and drop-shadow styles, plus deterministic button-background templates.
- `html =` and `embed =` for trusted inline markup, project HTML files, or HTTP(S) pages in a WPF WebBrowser control.
- Safe `mailto:` launch support and project-relative multi-page TXL navigation with Back history.
- Build-time HTTPS TTF/OTF font packaging with size, signature, redirect, and public-host validation.
- GitHub bug-report and feature-request issue forms, plus regression coverage for the new features.

### Validation note

- `dotnet build TXL.slnx` succeeds; all 39 regression tests pass; all five example projects pass `txl --check`; AllFeatures cross-publishes to Windows x64 on Linux; the specified 1001fonts TTF was downloaded, packaged, and cross-published in a temporary test project. WPF visual/runtime behavior still requires a Windows user-session test.
- GitHub Actions v0.8.0 release workflow built and tested on Windows, packaged the CLI, VSIX, Windows AllFeatures app, and clean source ZIP. A versioned PowerShell installer is also attached to the release; future releases will include it automatically.

## [0.7.0] — 2026-11-22

### Added

- `window (` is the canonical spelling for application window settings. Existing `windows (` source remains accepted as a compatibility alias.
- `txl --update` and `txl update` check the latest stable GitHub Release, download its `Txl.Cli` package, verify the published size and SHA-256 digest, and update the installed per-user global tool.

### Changed

- The starter scaffold, AllFeatures sample, VS Code completions/snippets, grammar reference, and website examples now use singular `window (`.
- The installer pins the exact version from the latest stable release when installing or updating the CLI and documents `txl --update` for later updates.

### Upgrade note

- CLI versions before v0.7.0 do not include the updater command. Users on v0.6.0 or earlier should rerun the installer once to bootstrap v0.7.0; subsequent updates can use `txl --update`.

### Validation

- The compiler solution builds on .NET SDK 9.0.200; all 30 regression tests pass, including singular syntax and legacy plural compatibility. AllFeatures passes `txl --check`. The published v0.7.0 tool recognizes `txl --update` and reports the release as current; the pre-release no-downgrade check also passed.
- Generated WPF applications require Windows for visual, keyboard, icon, and codec verification.

## [0.6.0] — 2026-11-21

### Added

- Dotted `text.headline` syntax while preserving `text(hl)` for existing source.
- `windows (` settings for title, project-relative icon, width-by-height size, and normal/maximized/fullscreen/borderless mode, with `info.json` defaults when omitted.
- Uniform image sizing through `size`, separate dimensions, and HTTP(S) image URLs with project-root traversal protection for local assets.
- WPF video playback with Play/Pause buttons, optional autoplay/loop, local media paths, and HTTP(S) sources.
- Class `keydown` actions with optional key-name filtering, including Enter-key handling on focused inputs.
- `position = x18 y3` syntax for absolute Canvas controls and styled groups, with targeted validation.
- Clearer CLI diagnostics with severity, source excerpt, caret, and repair hints where appropriate.
- `txl --build`, `txl --check`, `txl --preview`, `txl --version`, and `txl --help` aliases with current-folder defaults.
- Global .NET tool packaging and a per-user Windows installer that can bootstrap the .NET 9 SDK.
- Updated VS Code completions/snippets, media path highlighting, AllFeatures showcase, docs, and static website/blog source.

### Changed

- The `!` starter scaffold now includes a windows block and actions block.
- Persistent state uses project identity even when a window title is overridden; the common `Enter` key name maps to WPF's `Return` key.
- README and documentation distinguish supported behavior from known limitations.

### Validation

- Compiler solution builds on .NET SDK 9.0.200; 29 regression tests pass in the sandbox.
- Generated WPF applications can be cross-published from Linux, but this release's window appearance, keyboard routing, icon display, and Windows codec playback require Windows validation.

## Earlier history

See the [GitHub release list](https://github.com/realTimexo/TXL-framework/releases) for earlier tagged versions.
