using Txl;

internal static class UninstallTests
{
    private sealed class Fake
    {
        public string Root = Path.Combine(Path.GetTempPath(), "txl-uninstall-test-" + Guid.NewGuid().ToString("N"));
        public string Home => Path.Combine(Root, "home");
        public string Temp => Path.Combine(Root, "temp");
        public string? UserPath;
        public List<string> Commands = new();
        public List<string> Scripts = new();
        public StringWriter Output = new();

        public Fake(bool sdkMarker)
        {
            Directory.CreateDirectory(Path.Combine(Home, ".txl", "tools", "0.9.0"));
            File.WriteAllText(Path.Combine(Home, ".txl", "tools", "0.9.0", "txl.dll"), "x");
            if (sdkMarker) File.WriteAllText(Path.Combine(Home, ".txl", Uninstaller.SdkMarkerFile), Path.Combine(Home, ".dotnet"));
            Directory.CreateDirectory(Path.Combine(Home, ".dotnet", "tools", ".store", "txl.cli", "0.9.0"));
            File.WriteAllText(Path.Combine(Home, ".dotnet", "tools", "txl"), "shim");
            File.WriteAllText(Path.Combine(Home, ".dotnet", "tools", "other-tool"), "keep");
            File.WriteAllText(Path.Combine(Home, ".dotnet", "dotnet"), "sdk");
            Directory.CreateDirectory(Path.Combine(Home, ".nuget", "packages", "txl.cli"));
            Directory.CreateDirectory(Path.Combine(Home, ".nuget", "packages", "newtonsoft.json"));
            Directory.CreateDirectory(Path.Combine(Temp, "txl-update-abc"));
            File.WriteAllText(Path.Combine(Temp, "dotnet-install-txl.ps1"), "x");
            File.WriteAllText(Path.Combine(Temp, "unrelated.txt"), "keep");
            UserPath = string.Join(';', "C:/Windows", Path.Combine(Home, ".txl", "tools", "0.9.0"), Path.Combine(Home, ".dotnet", "tools"), "C:/Tools");
        }

        public UninstallContext Context(bool windows) => new()
        {
            Home = Home, Temp = Temp, IsWindows = windows, ProcessId = 4242,
            GetUserPath = () => UserPath, SetUserPath = value => UserPath = value,
            CommandExists = name => name == "code",
            RunCommand = (name, args) => { Commands.Add(name + " " + string.Join(' ', args)); return 0; },
            LaunchScript = script => Scripts.Add(script), Out = Output
        };
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static IEnumerable<(string Name, Action Body)> All()
    {
        yield return ("uninstall --dry-run lists the plan and changes nothing", () =>
        {
            var fake = new Fake(true);
            var original = fake.UserPath;
            var code = Uninstaller.Run(new UninstallOptions(DryRun: true), fake.Context(false));
            Check(code == 0, "dry run must succeed");
            Check(Directory.Exists(Path.Combine(fake.Home, ".txl")) && Directory.Exists(Path.Combine(fake.Temp, "txl-update-abc")), "dry run deleted files");
            Check(fake.UserPath == original && fake.Commands.Count == 0, "dry run changed PATH or ran commands");
            Check(fake.Output.ToString().Contains(".txl") && fake.Output.ToString().Contains("Dry run"), "plan was not printed");
        });

        yield return ("uninstall removes TXL files, PATH entries and tool but keeps the SDK and unrelated files", () =>
        {
            var fake = new Fake(true);
            var code = Uninstaller.Run(new UninstallOptions(Yes: true), fake.Context(false));
            Check(code == 0, "uninstall failed: " + fake.Output);
            Check(!Directory.Exists(Path.Combine(fake.Home, ".txl")), ".txl folder remains");
            Check(!File.Exists(Path.Combine(fake.Home, ".dotnet", "tools", "txl")) && !Directory.Exists(Path.Combine(fake.Home, ".dotnet", "tools", ".store", "txl.cli")), "shim or tool store remains");
            Check(!Directory.Exists(Path.Combine(fake.Home, ".nuget", "packages", "txl.cli")), "nuget cache of Txl.Cli remains");
            Check(Directory.Exists(Path.Combine(fake.Home, ".nuget", "packages", "newtonsoft.json")), "unrelated nuget package was deleted");
            Check(!Directory.Exists(Path.Combine(fake.Temp, "txl-update-abc")) && !File.Exists(Path.Combine(fake.Temp, "dotnet-install-txl.ps1")), "temp leftovers remain");
            Check(File.Exists(Path.Combine(fake.Temp, "unrelated.txt")), "unrelated temp file was deleted");
            Check(File.Exists(Path.Combine(fake.Home, ".dotnet", "dotnet")) && File.Exists(Path.Combine(fake.Home, ".dotnet", "tools", "other-tool")), "the .NET SDK or another tool was deleted without --remove-sdk");
            Check(fake.UserPath == string.Join(';', "C:/Windows", Path.Combine(fake.Home, ".dotnet", "tools"), "C:/Tools"), "PATH was not cleaned correctly: " + fake.UserPath);
            Check(fake.Commands.Contains("dotnet tool uninstall --global Txl.Cli") && fake.Commands.Contains("code --uninstall-extension timexo.txl-language"), "tool or extension uninstall was not run");
        });

        yield return ("--remove-sdk removes the SDK only when the TXL installer put it there", () =>
        {
            var withMarker = new Fake(true);
            File.Delete(Path.Combine(withMarker.Home, ".dotnet", "tools", "other-tool")); // nothing of the user's left in the SDK folder
            Uninstaller.Run(new UninstallOptions(Yes: true, RemoveSdk: true), withMarker.Context(false));
            Check(!File.Exists(Path.Combine(withMarker.Home, ".dotnet", "dotnet")), "marked SDK was not removed");
            Check(!withMarker.UserPath!.Contains(".dotnet"), "SDK PATH entries remain");
            var shared = new Fake(true); // other-tool is a user's global tool living in ~/.dotnet
            Uninstaller.Run(new UninstallOptions(Yes: true, RemoveSdk: true), shared.Context(false));
            Check(File.Exists(Path.Combine(shared.Home, ".dotnet", "dotnet")) && File.Exists(Path.Combine(shared.Home, ".dotnet", "tools", "other-tool")), "the SDK folder was deleted although it holds other tools");
            Check(shared.Output.ToString().Contains("--remove-sdk was skipped"), "the user was not told why the SDK stayed");
            var survivor = new Fake(false); // marker only next to the SDK (the .txl copy is gone after an earlier default uninstall)
            File.WriteAllText(Path.Combine(survivor.Home, ".dotnet", Uninstaller.SdkMarkerFile), "x");
            File.Delete(Path.Combine(survivor.Home, ".dotnet", "tools", "other-tool"));
            Uninstaller.Run(new UninstallOptions(Yes: true, RemoveSdk: true), survivor.Context(false));
            Check(!File.Exists(Path.Combine(survivor.Home, ".dotnet", "dotnet")), "the marker next to the SDK was not honoured");
            var withoutMarker = new Fake(false);
            Uninstaller.Run(new UninstallOptions(Yes: true, RemoveSdk: true), withoutMarker.Context(false));
            Check(File.Exists(Path.Combine(withoutMarker.Home, ".dotnet", "dotnet")), "a user-installed SDK was deleted");
            Check(withoutMarker.Output.ToString().Contains("--remove-sdk was ignored"), "the user was not told why the SDK stayed");
        });

        yield return ("on Windows locked files are removed by a helper script after txl exits", () =>
        {
            var fake = new Fake(true);
            fake.Home.ToString();
            var context = fake.Context(true);
            Uninstaller.Run(new UninstallOptions(Yes: true), context);
            Check(Directory.Exists(Path.Combine(fake.Home, ".txl")), ".txl must not be deleted while txl.exe may still run from it");
            Check(fake.Scripts.Count == 1, "cleanup script was not started");
            var script = fake.Scripts[0];
            Check(script.Contains("Wait-Process -Id 4242") && script.Contains("'dotnet' 'tool' 'uninstall' '--global' 'Txl.Cli'") && script.Contains(".txl'"), "cleanup script misses the wait, tool uninstall or folder removal");
            Check(!Directory.Exists(Path.Combine(fake.Temp, "txl-update-abc")), "unlocked temp files should go immediately");
        });

        yield return ("cleanup script quotes paths with apostrophes", () =>
        {
            var context = new UninstallContext { ProcessId = 1 };
            var script = Uninstaller.BuildCleanupScript(context, new[] { new UninstallStep(UninstallKind.DeletePath, @"C:\Users\O'Brien\.txl", "x", true) });
            Check(script.Contains("'C:\\Users\\O''Brien\\.txl'"), "apostrophe was not escaped");
        });
    }
}
