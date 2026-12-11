#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TxlRuntime;

/// <summary>Optional host service: resolves a data file name to a full path inside the app's data folder.</summary>
public interface ITxlSystemHost { string ResolveDataFile(string name); }

/// <summary>
/// Standard library, engine side: assignments (`x = 5`, `x += 1`), JSON, time/random/uuid/env, files and folders,
/// processes, and shared memory (shared*, queue*, `lock`). Every name here follows the same shape: `action = input..., resultName`.
/// </summary>
public static class TxlStdlib
{
    public static readonly string[] AllNames =
    {
        "assign", "assignAdd", "assignSub", "assignMul", "assignDiv", "assignMany",
        "jsonGet", "jsonSet", "jsonRemove", "jsonCount", "jsonKeys", "jsonPretty", "jsonMinify", "jsonValid",
        "now", "uuid", "random", "env", "sleep",
        "fileList", "fileCopy", "fileMove", "fileSize", "dirCreate", "dirDelete", "dirExists",
        "procRun", "procStart", "procRead", "procWrite", "procWait", "procKill", "procStatus",
        "sharedSet", "sharedGet", "sharedAdd", "sharedRemove", "queuePush", "queuePop", "queueCount", "queueClear"
    };
}

internal sealed class TxlProcess
{
    public Process Process = null!;
    public readonly ConcurrentQueue<string> Output = new();
}

public sealed partial class TxlEngine
{
    private readonly ConcurrentDictionary<string, string> shared = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BlockingCollection<string>> queues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TxlProcess> processes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>User functions made available to expressions in assignments (`total = add(1, 2)`).</summary>
    public TxlFunctionTable Functions { get; set; } = TxlFunctionTable.Empty;

    private string? LookupName(string name)
    {
        if (TxlScope.TryGet(name, out var local)) return local;
        if (shared.TryGetValue(name, out var s) && !host.HasState(name)) return s;
        return host.HasState(name) ? host.ResolveValue(name) : null;
    }

    /// <summary>Evaluates the right-hand side of an assignment: expression, function call or plain text with {name} holes.</summary>
    private string EvalValue(string raw)
    {
        var text = raw.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') return TxlText.Interpolate(text[1..^1], LookupName, Functions);
        if (text.IndexOf("${", StringComparison.Ordinal) >= 0 && !IsWholeHole(text)) return TxlText.Interpolate(text, LookupName, Functions);
        if (IsWholeHole(text)) text = text[2..^1];
        return TxlExpression.Evaluate(text, LookupName, Functions);
    }

    private static bool IsWholeHole(string text) => text.StartsWith("${", StringComparison.Ordinal) && text.EndsWith('}') && text.IndexOf('}') == text.Length - 1;

    private static (string Target, string Value) SplitAssignment(IReadOnlyList<string> args)
    {
        var joined = args.Count > 0 ? args[0] : "";
        var at = joined.IndexOf(TxlArgs.AssignSeparator);
        if (at < 0) throw new InvalidOperationException("An assignment needs a name and a value: `count = 5`.");
        return (joined[..at].Trim(), joined[(at + 1)..]);
    }

    private string CurrentValue(string name) => LookupName(name) ?? "";

    private void StoreValue(string name, string value)
    {
        if (TxlScope.TryAssign(name, value)) return;
        if (!host.HasState(name))
            throw new InvalidOperationException($"'{name}' is not a known state or variable. Declare it first with `state = {name}: 0` (a saved state) or `let = {name}, 0` (a local in a routine).");
        host.SetState(name, value);
    }

    private async Task<bool> TryExecuteStdlibAsync(string op, IReadOnlyList<string> args, CancellationToken ct)
    {
        string R(int i) => i < args.Count ? host.ResolveValue(args[i]) : "";
        switch (op.ToLowerInvariant())
        {
            case "assign": { var (t, v) = SplitAssignment(args); StoreValue(t, EvalValue(v)); return true; }
            case "assignadd": case "assignsub": case "assignmul": case "assigndiv":
            {
                var (t, v) = SplitAssignment(args);
                StoreValue(t, TxlExpression.Combine(op.ToLowerInvariant(), CurrentValue(t), EvalValue(v)));
                return true;
            }
            case "assignmany":
            {
                // `quotient, rest = divide(17, 5)`: the right side returns several values.
                var (t, v) = SplitAssignment(args);
                var names = t.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var text = v.Trim();
                if (!TxlArgs.TryParseCall(text, out var fn, out var fnArgs) || !text.Contains('(') || !Functions.TryGet(fn, out _))
                    throw new InvalidOperationException($"'{text}' is not a function that returns {names.Length} values. Use `{string.Join(", ", names)} = functionName(...)`.");
                var values = Functions.Call(fn, fnArgs.Select(a => EvalValue(a)).ToList());
                if (values.Count != names.Length) throw new InvalidOperationException($"Function '{fn}' returns {values.Count} value(s) but {names.Length} name(s) were given.");
                foreach (var name in names)
                    if (!TxlScope.TryGet(name, out _) && !host.HasState(name))
                        throw new InvalidOperationException($"'{name}' is not a known state or variable. Declare it first with `state = {name}: 0`.");
                for (var i = 0; i < names.Length; i++) StoreValue(names[i], values[i]);
                return true;
            }

            case "jsonget": SetOut(Need(args, 2, "jsonGet = json, path, resultName"), TxlJson.Get(R(0), R(1)) ?? ""); return true;
            case "jsonset": StoreValue(Need(args, 0, "jsonSet = name, path, value"), TxlJson.Set(CurrentValue(args[0]), R(1), R(2))); return true;
            case "jsonremove": StoreValue(Need(args, 0, "jsonRemove = name, path"), TxlJson.Remove(CurrentValue(args[0]), R(1))); return true;
            case "jsoncount": SetOut(Need(args, 2, "jsonCount = json, path, resultName"), TxlJson.Count(R(0), R(1))); return true;
            case "jsonkeys": SetOut(Need(args, 2, "jsonKeys = json, path, resultName"), TxlJson.Keys(R(0), R(1))); return true;
            case "jsonpretty": StoreValue(Need(args, 0, "jsonPretty = name"), TxlJson.Pretty(CurrentValue(args[0]))); return true;
            case "jsonminify": StoreValue(Need(args, 0, "jsonMinify = name"), TxlJson.Minify(CurrentValue(args[0]))); return true;
            case "jsonvalid": SetOut(Need(args, 1, "jsonValid = json, resultName"), TxlJson.IsValid(R(0)) ? "true" : "false"); return true;

            case "now": SetOut(Need(args, 0, "now = resultName[, format]"), DateTime.Now.ToString(args.Count > 1 ? R(1) : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)); return true;
            case "uuid": SetOut(Need(args, 0, "uuid = resultName"), Guid.NewGuid().ToString()); return true;
            case "random":
            {
                var min = args.Count > 1 ? (int)TxlExpression.ToNumber(R(1)) : 0; var max = args.Count > 2 ? (int)TxlExpression.ToNumber(R(2)) : 100;
                if (max < min) throw new InvalidOperationException("random = result, min, max: max must not be smaller than min.");
                SetOut(Need(args, 0, "random = resultName, min, max"), Random.Shared.NextInt64(min, (long)max + 1).ToString(CultureInfo.InvariantCulture));
                return true;
            }
            case "env": SetOut(Need(args, 1, "env = variableName, resultName"), Environment.GetEnvironmentVariable(R(0)) ?? ""); return true;
            case "sleep": await Task.Delay(IntArg(args, 0, "sleep milliseconds", 0, 86_400_000), ct).ConfigureAwait(true); return true;

            case "filelist":
            {
                var dir = DataPath(R(0));
                var items = Directory.Exists(dir) ? Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray() : Array.Empty<string?>();
                SetOut(Need(args, 1, "fileList = folder, resultName"), "[" + string.Join(",", items.Select(i => TxlJson.Quote(i ?? ""))) + "]");
                return true;
            }
            case "filecopy": { var from = DataPath(R(0)); var to = DataPath(R(1)); EnsureParent(to); File.Copy(from, to, true); return true; }
            case "filemove": { var from = DataPath(R(0)); var to = DataPath(R(1)); EnsureParent(to); File.Move(from, to, true); return true; }
            case "filesize": { var p = DataPath(R(0)); SetOut(Need(args, 1, "fileSize = file, resultName"), File.Exists(p) ? new FileInfo(p).Length.ToString(CultureInfo.InvariantCulture) : "-1"); return true; }
            case "dircreate": Directory.CreateDirectory(DataPath(R(0))); return true;
            case "dirdelete": { var p = DataPath(R(0)); if (Directory.Exists(p)) Directory.Delete(p, true); return true; }
            case "direxists": SetOut(Need(args, 1, "dirExists = folder, resultName"), Directory.Exists(DataPath(R(0))) ? "true" : "false"); return true;

            case "procrun": await ProcRunAsync(args, ct).ConfigureAwait(true); return true;
            case "procstart": ProcStart(args); return true;
            case "procread": ProcRead(args); return true;
            case "procwrite": { var p = Proc(R(0)); p.Process.StandardInput.WriteLine(R(1)); p.Process.StandardInput.Flush(); return true; }
            case "procwait":
            {
                var p = Proc(R(0));
                var ms = args.Count > 1 && args[1].Length > 0 ? IntArg(args, 1, "procWait timeout", 1, 86_400_000) : Timeout.Infinite;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); if (ms > 0) cts.CancelAfter(ms);
                try { await p.Process.WaitForExitAsync(cts.Token).ConfigureAwait(true); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"Process '{R(0)}' did not finish within {ms} ms."); }
                if (args.Count > 2) SetOut(args[2], p.Process.ExitCode.ToString(CultureInfo.InvariantCulture));
                return true;
            }
            case "prockill": { var p = Proc(R(0)); try { if (!p.Process.HasExited) p.Process.Kill(true); } catch (InvalidOperationException) { } return true; }
            case "procstatus": { var p = Proc(R(0)); SetOut(Need(args, 1, "procStatus = name, resultName"), p.Process.HasExited ? "exited" : "running"); return true; }

            case "sharedset": shared[R(0)] = R(1); return true;
            case "sharedget": SetOut(Need(args, 1, "sharedGet = name, resultName"), shared.TryGetValue(R(0), out var sv) ? sv : args.Count > 2 ? R(2) : ""); return true;
            case "sharedremove": shared.TryRemove(R(0), out _); return true;
            case "sharedadd":
            {
                var delta = TxlExpression.ToNumber(args.Count > 1 ? R(1) : "1");
                var key = R(0);
                var result = shared.AddOrUpdate(key, TxlExpression.Format(delta), (_, old) => TxlExpression.Format((TxlExpression.IsNumber(old) ? TxlExpression.ToNumber(old) : 0) + delta));
                if (args.Count > 2) SetOut(args[2], result);
                return true;
            }
            case "queuepush":
            {
                var queueName = R(0); var queue = GetQueue(queueName);
                if (!queue.TryAdd(R(1), 0, ct)) throw new InvalidOperationException($"Queue '{queueName}' is full.");
                return true;
            }
            case "queuepop":
            {
                var q = GetQueue(R(0));
                var output = Need(args, 1, "queuePop = queue, resultName[, timeoutMs]"); // check before taking an item
                var ms = args.Count > 2 && args[2].Length > 0 ? IntArg(args, 2, "queuePop timeout", 0, 86_400_000) : Timeout.Infinite;
                string? item = null; var got = false;
                try { got = await Task.Run(() => q.TryTake(out item, ms, ct), ct).ConfigureAwait(true); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                if (!got && ms != Timeout.Infinite) throw new TimeoutException($"Queue '{R(0)}' stayed empty for {ms} ms.");
                SetOut(output, item ?? "");
                return true;
            }
            case "queuecount": SetOut(Need(args, 1, "queueCount = queue, resultName"), GetQueue(R(0)).Count.ToString(CultureInfo.InvariantCulture)); return true;
            case "queueclear": { var q = GetQueue(R(0)); while (q.TryTake(out _)) { } return true; }
        }
        return false;
    }

    private static string Need(IReadOnlyList<string> args, int index, string usage)
        => index < args.Count && args[index].Length > 0 ? args[index] : throw new InvalidOperationException($"Missing argument. Usage: {usage}");

    private BlockingCollection<string> GetQueue(string name)
    {
        if (name.Length == 0) throw new InvalidOperationException("A queue needs a name: `queuePush = jobs, hello`.");
        return queues.GetOrAdd(name, _ => new BlockingCollection<string>(10_000));
    }

    private string DataPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("A file or folder name is required.");
        return host is ITxlSystemHost system ? system.ResolveDataFile(name) : Path.GetFullPath(name);
    }

    private static void EnsureParent(string path) { var dir = Path.GetDirectoryName(path); if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir); }

    // ----- `lock = name (` --------------------------------------------------------------------------------------

    private static readonly AsyncLocal<HashSet<string>?> HeldLocks = new();

    private async Task ExecLock(TxlStep step, Flow flow, CancellationToken ct)
    {
        var name = host.ResolveValue(step.Args);
        var held = HeldLocks.Value;
        if (held is not null && held.Contains(name))
            throw new InvalidOperationException($"lock '{name}' is already held here; taking it again would wait forever.");
        var gate = locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(true);
        // A new set per level: sibling tasks must not see each other's locks.
        HeldLocks.Value = new HashSet<string>(held ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase) { name };
        try { await ExecBlock(step.Body, flow, ct).ConfigureAwait(true); }
        finally { HeldLocks.Value = held; gate.Release(); }
    }

    // ----- processes --------------------------------------------------------------------------------------------

    private static ProcessStartInfo StartInfo(string file, string arguments, bool redirectInput)
    {
        if (string.IsNullOrWhiteSpace(file)) throw new InvalidOperationException("A program name is required: `procRun = dotnet, --version, output`.");
        return new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = redirectInput,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
    }

    private TxlProcess Proc(string name) => processes.TryGetValue(name, out var p) ? p : throw new InvalidOperationException($"Unknown process '{name}'. Start it with `procStart = {name}, program, arguments`.");

    /// <summary>procRun = program, arguments, outputName[, exitCodeName[, timeoutMs]] runs a program to completion and captures its output.</summary>
    private async Task ProcRunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var timeout = args.Count > 4 && args[4].Length > 0 ? IntArg(args, 4, "procRun timeout", 1, 3_600_000) : 60_000;
        using var process = new Process { StartInfo = StartInfo(host.ResolveValue(Need(args, 0, "procRun = program, arguments, output")), args.Count > 1 ? host.ResolveValue(args[1]) : "", false) };
        try { process.Start(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        { throw new InvalidOperationException($"Could not start '{args[0]}': {e.Message}"); }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout);
        var stdout = process.StandardOutput.ReadToEndAsync(cts.Token); var stderr = process.StandardError.ReadToEndAsync(cts.Token);
        // A grandchild can keep the pipes open after the program exits, so reading shares the same deadline.
        try { await process.WaitForExitAsync(cts.Token).ConfigureAwait(true); await Task.WhenAll(stdout, stderr).WaitAsync(cts.Token).ConfigureAwait(true); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"'{args[0]}' did not finish within {timeout} ms and was stopped.");
        }
        var text = (await stdout.ConfigureAwait(true)).TrimEnd('\r', '\n');
        var error = (await stderr.ConfigureAwait(true)).TrimEnd('\r', '\n');
        if (args.Count > 2) SetOut(args[2], text.Length > 0 || process.ExitCode == 0 ? text : error);
        if (args.Count > 3 && args[3].Length > 0) SetOut(args[3], process.ExitCode.ToString(CultureInfo.InvariantCulture));
    }

    private readonly object processGate = new();

    private void ProcStart(IReadOnlyList<string> args)
    {
        var name = host.ResolveValue(Need(args, 0, "procStart = name, program, arguments"));
        var entry = new TxlProcess { Process = new Process { StartInfo = StartInfo(host.ResolveValue(Need(args, 1, "procStart = name, program, arguments")), args.Count > 2 ? host.ResolveValue(args[2]) : "", true), EnableRaisingEvents = true } };
        entry.Process.OutputDataReceived += (_, e) => { if (e.Data is not null) entry.Output.Enqueue(e.Data); };
        entry.Process.ErrorDataReceived += (_, e) => { if (e.Data is not null) entry.Output.Enqueue(e.Data); };
        lock (processGate) // name and capacity are checked and taken in one step
        {
            if (processes.TryGetValue(name, out var old) && !Exited(old)) throw new InvalidOperationException($"A process named '{name}' is already running.");
            if (old is null && processes.Count >= 32)
            {
                var done = processes.FirstOrDefault(p => Exited(p.Value) && p.Value.Output.IsEmpty);
                if (done.Key is null) throw new InvalidOperationException("At most 32 processes can be tracked at once.");
                processes.TryRemove(done.Key, out _); done.Value.Process.Dispose();
            }
            try { entry.Process.Start(); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            { entry.Process.Dispose(); throw new InvalidOperationException($"Could not start '{args[1]}': {e.Message}"); }
            entry.Process.BeginOutputReadLine(); entry.Process.BeginErrorReadLine();
            processes[name] = entry;
            old?.Process.Dispose();
        }
    }

    private static bool Exited(TxlProcess p) { try { return p.Process.HasExited; } catch (InvalidOperationException) { return true; } }

    /// <summary>procRead = name, resultName takes the lines the process printed since the last read.</summary>
    private void ProcRead(IReadOnlyList<string> args)
    {
        var p = Proc(host.ResolveValue(Need(args, 0, "procRead = name, resultName")));
        var sb = new StringBuilder();
        while (p.Output.TryDequeue(out var line)) { if (sb.Length > 0) sb.Append('\n'); sb.Append(line); }
        SetOut(Need(args, 1, "procRead = name, resultName"), sb.ToString());
    }

    private void DisposeProcesses()
    {
        foreach (var p in processes.Values) { try { if (!p.Process.HasExited) p.Process.Kill(true); } catch (Exception) { } try { p.Process.Dispose(); } catch (Exception) { } }
        processes.Clear();
    }
}
