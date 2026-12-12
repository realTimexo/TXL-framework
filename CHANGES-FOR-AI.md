# TXL — change notes for AI assistants

Read this first when you continue work on this repo. Current version: **0.11.0** (2026-12-10). Keep the base system unchanged; make small, tested changes.

## Architecture in 10 lines
- `.txl` (line-oriented DSL) -> `Compiler/Txl.Cli/Language.cs` parser -> AST -> `WpfEmitter.cs` emits one C# WPF app from a raw-string template + `Runtime/*.cs`.
- `Runtime/*.cs` (namespace `TxlRuntime`) is pure .NET: async interpreter (`TxlEngine`), tasks, workers, TCP/UDP sockets, HTML helper. It is compiled into the CLI (unit-tested on Linux) AND embedded as resources and copied next to the generated `Runtime.cs`. Every file needs explicit `using`s (generated project must compile without relying on implicit usings).
- `ITxlHost` is the bridge: the generated `MainWindow` implements it (`TryExecuteBuiltinAsync` holds all builtin actions).
- `KnownActions.Builtins` (Language.cs) must match the `case` labels in that switch; a test enforces it.
- Tests: `Tests/Txl.Tests` (custom harness, not xUnit). CI: ubuntu, .NET 9.0.200. Release: tag `vX.Y.Z` must equal csproj `PackageVersion` and `VSCodeExtension/package.json` version.
- WPF cannot be compiled on Linux; verify WPF output on Windows (`Examples/SelfTest` is the one-click check).

## What changed
### 0.10.1
- Embedded HTML/iframe: transparent background, iframes without size fill width at 16:9 (no more big white box).
- Worker/UI deadlock fixed (state read-modify-write on UI thread); ordered state saves; `finally`/`timeout`/`await` race fixes; worker join/prune fixes; UDP slot leak; TCP line limit.
- Parser: quoted call args, empty parameter lists, `start` diagnostics, `echo()` handler form.
- `--uninstall --remove-sdk` removes only SDK parts; marker survives default uninstall; never follows links.
- `txl --update` detects an older `txl` earlier on PATH and installs the new one first on PATH.
- Build clears old `dist/<app>`; unique temp HTML folder per window.
- Website: `.htaccess`, error pages 400/401/403/404/500/502/503/504, `llms.txt`.
- New `Examples/SelfTest`.
### 0.10.0
- `async` routines (await/start/awaitAll/awaitAny/cancel/timeout/parallel/try/catch/finally/throw/loops/onerror), workers, TCP/UDP sockets (loopback default, 64 handles, 1 MiB reads), non-blocking SQLite/file/HTTP actions, sequential action execution, thread-safe debounced atomic state saves, `txl --uninstall`, compile-time action validation, `Examples/AsyncNetwork`.

## Not done yet (good next tasks)
- ~15 more SEO blog posts and a much larger docs section (`website/docs/`: actions, cli, controls, styles reference pages).
- Bigger VS Code extension upgrade: context-aware IntelliSense, diagnostics, go-to-definition, color decorators.
- `--framework-dependent` build option to shrink the ~62 MB self-contained apps.


## 0.11.0 (image, camera, ShiftTracker)
- New runtime partials `TxlRuntime.Image.cs` (portable image maths on `GetImage`/`PutImage`), `TxlRuntime.Vision.cs` (camera supervisor, timing), `TxlRuntime.Shift.cs` (tracker). Specs in `TxlDeviceOps` (Image, Timing, Shift).
- Windows OpenCV backend changes are not compiled on Linux; verify with `txl --preview Examples/ShiftTracker` on Windows.
- V1/V2/Hold semantics are an interpretation (tap / hold while in gear / keep last gear): confirm with the owner.
- Open: descendant tracking for `procRun` timeouts (job object / process group).

## 0.12.0: game engine
- GameParser.cs strips game blocks before the normal parser (line numbers kept); GameCatalog holds a TxlGameDefinition.
- Runtime/TxlRuntime.Game*.cs: portable engine and software renderer (tested on Linux, Tests/Txl.Tests/GameTests.cs).
- RuntimeWindows/TxlGame.Windows.cs: WPF view, input, XInput, audio. Only copied when the project has a game.
- Open: verify on Windows (`txl --preview Examples/SelfTest` and `Examples/Adventure`): WPF compile, scaling, focus, audio, controller, PNG sheets.

## 0.12.0 follow-up (unverified on Windows, no WPF build on Linux)
- Game: `TxlGameView` hooks `Window.PreviewKeyDown/Up` (keys work without focus), mouse via `TxlGame.Pointer` + `MenuHits` (filled in `DrawScreen`).
- `WpfEmitter.CheckBoxTemplate()` replaces the theme template for all checkboxes (MakeCheckbox, RenderTodo).
- SelfTest: `t_flag` for toggle; quoted `" world"` for append.
- `npm/` = `txl-cli` launcher package (npm `txl` is taken by another project). Release workflow stamps the tag version into nupkg/npm, attaches `.bat`/`.ps1` always.
- Open: verify on Windows (`txl --preview Examples/Adventure`, SelfTest, a page with checkboxes); add NuGet/npm/VSCE secrets.
