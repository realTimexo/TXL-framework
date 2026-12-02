using System.Diagnostics;
using System.Text;

namespace Txl;

/// <summary>Options of <c>txl --uninstall</c>.</summary>
internal sealed record UninstallOptions(bool DryRun = false, bool Yes = false, bool RemoveSdk = false);

internal enum UninstallKind { Command, DeletePath, RemoveUserPathEntry }

/// <param name="Deferred">On Windows the running txl.exe locks its own folder, so these steps run from a helper script after txl exits.</param>
internal sealed record UninstallStep(UninstallKind Kind, string Target, string Description, bool Deferred = false, IReadOnlyList<string>? Arguments = null);

/// <summary>Everything the uninstaller needs from the machine; tests replace the parts that touch the real system.</summary>
internal sealed class UninstallContext
{
    public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string Temp { get; init; } = Path.GetTempPath();
    public bool IsWindows { get; init; } = OperatingSystem.IsWindows();
    public int ProcessId { get; init; } = Environment.ProcessId;
    public Func<string?> GetUserPath { get; init; } = () => OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) : null;
    public Action<string> SetUserPath { get; init; } = value => { if (OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("Path", value, EnvironmentVariableTarget.User); };
    public Func<string, bool> CommandExists { get; init; } = UninstallRunner.OnPath;
    public Func<string, IReadOnlyList<string>, int> RunCommand { get; init; } = UninstallRunner.Run;
    /// <summary>Starts the detached cleanup script (Windows only).</summary>
    public Action<string> LaunchScript { get; init; } = UninstallRunner.LaunchPowerShell;
    public TextWriter Out { get; init; } = Console.Out;
}

internal static class Uninstaller
{
    public const string ExtensionId = "timexo.txl-language";
    public const string SdkMarkerFile = "dotnet-installed-by-txl";

    public static string TxlHome(UninstallContext context) => Path.Combine(context.Home, ".txl");
    private static string DotnetHome(UninstallContext context) => Path.Combine(context.Home, ".dotnet");

    public static List<UninstallStep> BuildPlan(UninstallContext context, UninstallOptions options)
    {
        var steps = new List<UninstallStep>();
        var txlHome = TxlHome(context);
        var dotnetHome = DotnetHome(context);
        var installedSdk = HasSdkMarker(context);
        var sdkLeftovers = installedSdk ? ForeignSdkEntries(context) : new List<string>();
        var removeSdk = options.RemoveSdk && installedSdk && sdkLeftovers.Count == 0;

        if (context.CommandExists("code"))
            steps.Add(new(UninstallKind.Command, "code", $"Remove the VS Code extension {ExtensionId}", false, new[] { "--uninstall-extension", ExtensionId }));

        steps.Add(new(UninstallKind.Command, "dotnet", "Remove the global .NET tool Txl.Cli", context.IsWindows, new[] { "tool", "uninstall", "--global", "Txl.Cli" }));

        // Isolated per-version installs created by the installer when the global store was locked.
        if (Directory.Exists(txlHome))
            foreach (var toolFolder in SafeDirectories(Path.Combine(txlHome, "tools")))
                steps.Add(new(UninstallKind.DeletePath, toolFolder, "Delete isolated TXL install", context.IsWindows));
        steps.Add(new(UninstallKind.DeletePath, txlHome, "Delete the per-user TXL folder", context.IsWindows));

        // Shim and tool store leftovers, in case `dotnet tool uninstall` could not remove them.
        var toolsDirectory = Path.Combine(dotnetHome, "tools");
        steps.Add(new(UninstallKind.DeletePath, Path.Combine(toolsDirectory, context.IsWindows ? "txl.exe" : "txl"), "Delete the txl command shim", context.IsWindows));
        steps.Add(new(UninstallKind.DeletePath, Path.Combine(toolsDirectory, ".store", "txl.cli"), "Delete the tool store of Txl.Cli", context.IsWindows));
        steps.Add(new(UninstallKind.DeletePath, Path.Combine(context.Home, ".nuget", "packages", "txl.cli"), "Delete the cached Txl.Cli NuGet package"));

        foreach (var leftover in TempLeftovers(context))
            steps.Add(new(UninstallKind.DeletePath, leftover, "Delete a temporary TXL installer/updater file"));

        foreach (var entry in PathEntriesToRemove(context, txlHome, removeSdk ? dotnetHome : null))
            steps.Add(new(UninstallKind.RemoveUserPathEntry, entry, "Remove from the user PATH"));

        if (removeSdk)
        {
            // Only the parts a fresh `dotnet-install` creates. Anything else in the folder is yours and stays.
            foreach (var part in SdkParts)
                steps.Add(new(UninstallKind.DeletePath, Path.Combine(dotnetHome, part), "Delete part of the .NET SDK that the TXL installer put in your profile", context.IsWindows));
            steps.Add(new(UninstallKind.DeletePath, Path.Combine(dotnetHome, SdkMarkerFile), "Delete the installer marker"));
        }
        return steps;
    }

    /// <summary>One line telling the user what happens to the .NET SDK, so nothing is a surprise.</summary>
    // What dotnet-install puts into its install folder.
    private static readonly string[] SdkParts = { "sdk", "sdk-manifests", "shared", "host", "packs", "templates", "dotnet.exe", "dotnet", "LICENSE.txt", "ThirdPartyNotices.txt" };

    /// <summary>The marker lives in two places: in the TXL folder and next to the SDK, so it survives a default uninstall.</summary>
    private static bool HasSdkMarker(UninstallContext context) =>
        File.Exists(Path.Combine(TxlHome(context), SdkMarkerFile)) || File.Exists(Path.Combine(DotnetHome(context), SdkMarkerFile));

    /// <summary>Entries in ~/.dotnet that are not part of the SDK and not TXL's own (other global tools, user files).</summary>
    private static List<string> ForeignSdkEntries(UninstallContext context)
    {
        var result = new List<string>();
        var home = DotnetHome(context);
        if (!Directory.Exists(home)) return result;
        try
        {
            foreach (var entry in Directory.GetFileSystemEntries(home))
            {
                var name = Path.GetFileName(entry);
                if (SdkParts.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Equals(SdkMarkerFile, StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Equals("tools", StringComparison.OrdinalIgnoreCase))
                {
                    var others = Directory.GetFileSystemEntries(entry).Select(Path.GetFileName)
                        .Where(n => !string.Equals(n, "txl.exe", StringComparison.OrdinalIgnoreCase) && !string.Equals(n, "txl", StringComparison.OrdinalIgnoreCase) && !string.Equals(n, ".store", StringComparison.OrdinalIgnoreCase));
                    if (others.Any()) result.Add(entry);
                    var store = Path.Combine(entry, ".store");
                    if (Directory.Exists(store) && Directory.GetFileSystemEntries(store).Any(e => !Path.GetFileName(e).Equals("txl.cli", StringComparison.OrdinalIgnoreCase))) result.Add(store);
                    continue;
                }
                result.Add(entry);
            }
        }
        catch { result.Add(home); }
        return result;
    }

    public static string SdkNote(UninstallContext context, UninstallOptions options)
    {
        var marker = HasSdkMarker(context);
        if (options.RemoveSdk && marker && ForeignSdkEntries(context).Count > 0) return "--remove-sdk was skipped: your .dotnet folder also holds other files or global tools that TXL did not install, so the SDK stays.";
        if (options.RemoveSdk && marker) return "The .NET SDK that TXL installed will be removed too (--remove-sdk).";
        if (options.RemoveSdk) return "--remove-sdk was ignored: no marker shows that the TXL installer installed the .NET SDK, so it is yours and stays.";
        return marker
            ? "The .NET SDK in your profile was installed by the TXL installer and is kept. Add --remove-sdk to remove it as well."
            : "Your .NET SDK is not touched.";
    }

    public static int Run(UninstallOptions options, UninstallContext? context = null)
    {
        context ??= new UninstallContext();
        var plan = BuildPlan(context, options);
        var existing = plan.Where(step => step.Kind != UninstallKind.DeletePath || Exists(step.Target)).ToList();
        context.Out.WriteLine("TXL uninstall — this removes TXL from this Windows user account:");
        foreach (var step in existing) context.Out.WriteLine($"  - {step.Description}: {step.Target}{(step.Arguments is null ? "" : " " + string.Join(' ', step.Arguments))}");
        context.Out.WriteLine(SdkNote(context, options));
        context.Out.WriteLine("Your TXL projects (source files, dist and .txl-generated folders) are never touched; delete them yourself if you want them gone.");
        if (options.DryRun) { context.Out.WriteLine("Dry run: nothing was changed."); return 0; }
        if (!options.Yes)
        {
            if (Console.IsInputRedirected) { Console.Error.WriteLine("Refusing to uninstall without confirmation. Run 'txl --uninstall --yes' in scripts."); return 2; }
            Console.Write("Continue? Type 'yes' to uninstall TXL: ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)) { context.Out.WriteLine("Cancelled. Nothing was changed."); return 1; }
        }

        var failures = 0;
        var deferred = new List<UninstallStep>();
        foreach (var step in plan)
        {
            if (step.Deferred) { deferred.Add(step); continue; }
            if (!Execute(step, context)) failures++;
        }

        if (deferred.Count > 0)
        {
            context.LaunchScript(BuildCleanupScript(context, deferred));
            context.Out.WriteLine("TXL removes its own program files right after this window closes (a few seconds). Open a new terminal afterwards: 'txl' will no longer be found.");
        }
        else
            context.Out.WriteLine(failures == 0 ? "TXL was removed. Open a new terminal so the PATH change takes effect." : $"TXL was removed, but {failures} step(s) reported a problem (see above).");
        return failures == 0 ? 0 : 1;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static bool Execute(UninstallStep step, UninstallContext context)
    {
        try
        {
            switch (step.Kind)
            {
                case UninstallKind.Command:
                    var code = context.RunCommand(step.Target, step.Arguments ?? Array.Empty<string>());
                    // dotnet exits non-zero when the tool is simply not installed; that is the desired end state.
                    if (code != 0) context.Out.WriteLine($"  note: '{step.Target} {string.Join(' ', step.Arguments ?? Array.Empty<string>())}' returned {code} (already removed?).");
                    return true;
                case UninstallKind.DeletePath:
                    DeletePath(step.Target);
                    return !Exists(step.Target);
                case UninstallKind.RemoveUserPathEntry:
                    var current = context.GetUserPath();
                    if (current is null) return true;
                    var kept = current.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(entry => !SamePath(entry, step.Target)).ToArray();
                    context.SetUserPath(string.Join(';', kept));
                    return true;
            }
        }
        catch (Exception error)
        {
            context.Out.WriteLine($"  problem: {step.Description} ({step.Target}): {error.Message}");
            return false;
        }
        return true;
    }

    private static void DeletePath(string path)
    {
        if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); return; }
        if (!Directory.Exists(path)) return;
        // A symbolic link or junction is removed, never followed into its target.
        if (new DirectoryInfo(path).LinkTarget is not null) { Directory.Delete(path); return; }
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { /* best effort */ }
        }
        Directory.Delete(path, true);
    }

    private static bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint); } catch { return true; }
    }

    private static IEnumerable<string> SafeDirectories(string path)
    {
        if (!Directory.Exists(path)) return Array.Empty<string>();
        // A linked `.txl` or `tools` folder would make its children point somewhere else; never enumerate through a link.
        var parent = Path.GetDirectoryName(path);
        if (IsLink(path) || (parent is not null && IsLink(parent))) return Array.Empty<string>();
        try { return Directory.GetDirectories(path); } catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> TempLeftovers(UninstallContext context)
    {
        if (!Directory.Exists(context.Temp)) yield break;
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(context.Temp); } catch { yield break; }
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith("txl-update-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("txl-install-", StringComparison.OrdinalIgnoreCase) || name.Equals("dotnet-install-txl.ps1", StringComparison.OrdinalIgnoreCase))
                yield return entry;
        }
    }

    private static IEnumerable<string> PathEntriesToRemove(UninstallContext context, string txlHome, string? dotnetHome)
    {
        var current = context.GetUserPath();
        if (string.IsNullOrEmpty(current)) yield break;
        foreach (var entry in current.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsInside(entry, txlHome) || (dotnetHome is not null && IsInside(entry, dotnetHome))) yield return entry;
        }
    }

    private static string Normalize(string path) => path.Trim().Trim('"').TrimEnd('\\', '/');
    private static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
    private static bool IsInside(string path, string root)
    {
        var p = Normalize(path); var r = Normalize(root);
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>PowerShell script that waits for txl to exit, then removes the files the running process had locked.</summary>
    public static string BuildCleanupScript(UninstallContext context, IReadOnlyList<UninstallStep> deferred)
    {
        var script = new StringBuilder();
        script.AppendLine("$ErrorActionPreference = 'Continue'");
        script.AppendLine($"try {{ Wait-Process -Id {context.ProcessId} -Timeout 120 -ErrorAction SilentlyContinue }} catch {{ }}");
        script.AppendLine("Start-Sleep -Milliseconds 700");
        foreach (var step in deferred.Where(s => s.Kind == UninstallKind.Command))
            script.AppendLine($"try {{ & {Quote(step.Target)} {string.Join(' ', (step.Arguments ?? Array.Empty<string>()).Select(Quote))} 2>&1 | Out-Null }} catch {{ }}");
        script.AppendLine("$left = @()");
        foreach (var step in deferred.Where(s => s.Kind == UninstallKind.DeletePath))
        {
            var path = Quote(step.Target);
            script.AppendLine($"for ($i = 0; $i -lt 10 -and (Test-Path -LiteralPath {path}); $i++) {{ Remove-Item -LiteralPath {path} -Recurse -Force -ErrorAction SilentlyContinue; if (Test-Path -LiteralPath {path}) {{ Start-Sleep -Seconds 1 }} }}");
            script.AppendLine($"if (Test-Path -LiteralPath {path}) {{ $left += {path} }}");
        }
        script.AppendLine("if ($left.Count -gt 0) { $log = Join-Path $env:TEMP 'txl-uninstall.log'; ('Could not remove (delete by hand): ' + ($left -join '; ')) | Out-File -LiteralPath $log -Encoding utf8 }");
        script.AppendLine("Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue");
        return script.ToString();
    }
}

internal static class UninstallRunner
{
    public static bool OnPath(string command)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var extensions = OperatingSystem.IsWindows() ? new[] { ".cmd", ".exe", ".bat", "" } : new[] { "" };
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in extensions)
            {
                try { if (File.Exists(Path.Combine(directory.Trim('"'), command + extension))) return true; } catch { /* unreadable PATH entry */ }
            }
        return false;
    }

    public static int Run(string command, IReadOnlyList<string> arguments)
    {
        // On Windows `code` is a .cmd file, which needs the shell to run it.
        var start = OperatingSystem.IsWindows() && command == "code"
            ? new ProcessStartInfo("cmd.exe") { UseShellExecute = false }
            : new ProcessStartInfo(command) { UseShellExecute = false };
        if (start.FileName == "cmd.exe") { start.ArgumentList.Add("/c"); start.ArgumentList.Add(command); }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        try
        {
            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception) { return 127; }
    }

    public static void LaunchPowerShell(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "txl-uninstall-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, script, new UTF8Encoding(true));
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", path }) start.ArgumentList.Add(argument);
        Process.Start(start);
    }
}
