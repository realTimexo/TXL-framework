using System.Diagnostics;
using System.Reflection;

namespace Txl;

/// <summary>`txl --watch [project]`: previews the app and restarts it whenever a .txl file, info.json or an asset changes. A change that does not pass `--check` is reported and the running app is kept.</summary>
public static class HotReload
{
    private static readonly string[] IgnoredFolders = { "dist", ".txl-generated", "bin", "obj", ".git", "node_modules" };

    public static bool IsRelevant(string project, string path)
    {
        var relative = Path.GetRelativePath(project, path).Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal)) return false;
        var parts = relative.Split('/');
        if (parts.Any(part => IgnoredFolders.Contains(part, StringComparer.OrdinalIgnoreCase))) return false;
        var name = parts[^1];
        return !name.StartsWith('.') && !name.EndsWith('~') && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private static ProcessStartInfo Self(params string[] arguments)
    {
        var path = Environment.ProcessPath ?? "txl";
        var info = new ProcessStartInfo(path) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    public static async Task<int> RunAsync(string project)
    {
        using var changes = new FileSystemWatcher(project) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        var pending = new SemaphoreSlim(0, int.MaxValue);
        var lastChange = 0L;
        void Changed(object? sender, FileSystemEventArgs e)
        {
            if (!IsRelevant(project, e.FullPath)) return;
            Interlocked.Exchange(ref lastChange, Environment.TickCount64);
            if (pending.CurrentCount == 0) pending.Release();
        }
        changes.Changed += Changed; changes.Created += Changed; changes.Deleted += Changed; changes.Renamed += (s, e) => Changed(s, e);
        changes.EnableRaisingEvents = true;

        Process? app = null;
        void Stop() { try { if (app is { HasExited: false }) { app.Kill(true); app.WaitForExit(3000); } } catch (InvalidOperationException) { } app?.Dispose(); app = null; }
        void Start()
        {
            var info = Self("--preview", project);
            app = Process.Start(info);
            Console.WriteLine($"[watch] app started ({DateTime.Now:HH:mm:ss}). Edit and save a .txl file to reload; press Ctrl+C to stop.");
        }
        Console.CancelKeyPress += (_, _) => Stop();
        Console.WriteLine($"[watch] watching {project}");
        Start();
        while (true)
        {
            await pending.WaitAsync();
            // Editors save in bursts: wait until nothing changed for 400 ms.
            while (Environment.TickCount64 - Interlocked.Read(ref lastChange) < 400) await Task.Delay(100);
            while (pending.CurrentCount > 0) await pending.WaitAsync(0);
            using var check = Process.Start(Self("--check", project))!;
            await check.WaitForExitAsync();
            if (check.ExitCode != 0) { Console.Error.WriteLine("[watch] the change has errors (see above); the running app was kept. Fix the file and save again."); continue; }
            Console.WriteLine("[watch] change detected, reloading...");
            Stop(); Start();
        }
    }
}
