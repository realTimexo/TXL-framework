# txl-cli

Installs the **TXL (Timexo Language)** compiler. TXL turns small `.txl` files into native Windows apps and 2D games.

```
npm install -g txl-cli
txl --help
```

This package only installs and launches the real compiler, the .NET global tool **Txl.Cli**. You can install it directly too:

```
dotnet tool install -g Txl.Cli
```

Needs Windows and the .NET 9 SDK. Docs: https://txl.wuaze.com · Source: https://github.com/realTimexo/TXL-framework
