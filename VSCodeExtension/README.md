# TXL Syntax Support

Everything you need to write **TXL (Timexo Language)** in VS Code: a tiny, line-based language that compiles to a native Windows app or a 2D game.

[![Marketplace](https://img.shields.io/visual-studio-marketplace/v/Timexo.txl-language?label=Marketplace)](https://marketplace.visualstudio.com/items?itemName=Timexo.txl-language)
[![Installs](https://img.shields.io/visual-studio-marketplace/i/Timexo.txl-language)](https://marketplace.visualstudio.com/items?itemName=Timexo.txl-language)

```txl
state = count:0
text = Clicked ${count} times
button = Add one -> math = add,${count},1,count
```

## Features
- **Syntax highlighting** for TXL, including HTML inside `html` / `embed` values and the game blocks.
- **IntelliSense**: context-aware completions for styles, controls, actions and game commands. Type `!` in an empty file for a starter app.
- **Hover help** for actions and properties.
- **Snippets** for apps, async routines, workers, sockets, SQLite and games.
- **Formatter** and bracket / indentation rules.
- **TXL: Preview Active Project**: opens your app in a native window (needs the `txl` CLI).
- **TXL File Icons** icon theme (optional, pick it in *File Icon Theme*).

## Install the compiler
Windows, any of these:

```
npm install -g txl-cli
dotnet tool install -g Txl.Cli
```

Or use the installer from the [releases page](https://github.com/realTimexo/TXL-framework/releases) (`TXLInstaller.bat`).

## Quick start
1. Create `main.txl` and an `info.json` (see the [docs](https://txl.wuaze.com)).
2. Press **Ctrl+Shift+P** and run **TXL: Preview Active Project**.
3. Build with `txl --build`.

## Links
[Website](https://txl.wuaze.com) · [GitHub](https://github.com/realTimexo/TXL-framework) · [Report an issue](https://github.com/realTimexo/TXL-framework/issues) · [Marketplace](https://marketplace.visualstudio.com/items?itemName=Timexo.txl-language)

MIT licensed. No telemetry.
