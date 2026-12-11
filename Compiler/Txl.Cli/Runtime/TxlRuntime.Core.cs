#nullable enable
// TXL runtime engine: async routines, tasks, workers and sockets.
// This single source of truth is compiled into the `txl` CLI (so it can be unit-tested on any OS)
// and embedded into every generated application. It has no WPF dependency.
using System.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TxlRuntime;

/// <summary>One statement of an async routine body. Compiled by the TXL parser and interpreted at run time.</summary>
public sealed class TxlStep
{
    public string Kind { get; set; } = "op";
    public string Name { get; set; } = "";
    public string Args { get; set; } = "";
    public string? Var { get; set; }
    public int Line { get; set; }
    public List<TxlStep>? Body { get; set; }
    public List<TxlStep>? Else { get; set; }
    public List<TxlStep>? Catch { get; set; }
    public List<TxlStep>? Finally { get; set; }
}

public sealed class TxlRoutine
{
    public string Name { get; set; } = "";
    public List<string> Parameters { get; set; } = new();
    public List<TxlStep> Body { get; set; } = new();
    public int Line { get; set; }
    public string File { get; set; } = "";
}

public static class TxlRoutineJson
{
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 128 };
    public static string Serialize(IEnumerable<TxlRoutine> routines) => JsonSerializer.Serialize(routines.ToList(), Options);
    public static List<TxlRoutine> Deserialize(string json) => JsonSerializer.Deserialize<List<TxlRoutine>>(json, Options) ?? new List<TxlRoutine>();
}

public sealed class TxlConnectionClosedException : IOException
{
    public TxlConnectionClosedException(string message) : base(message) { }
}

/// <summary>Everything the engine needs from the application that hosts it (the generated WPF window, or a test fake).</summary>
public interface ITxlHost
{
    /// <summary>Resolve a token: local variable, then app state, otherwise the literal text. Also expands ${name}.</summary>
    string ResolveValue(string token);
    bool HasState(string key);
    void SetState(string key, string value);
    /// <summary>Run one built-in action. Return false when the action name is unknown to the host.</summary>
    Task<bool> TryExecuteBuiltinAsync(string op, IReadOnlyList<string> rawArgs, CancellationToken ct);
    /// <summary>Last-resort error display when no `onerror` routine is configured.</summary>
    void ShowError(string source, Exception error);
}

public static class TxlArgs
{
    /// <summary>Separates the target from the value in assignment operations (`count = 5` is stored as `count\u001f5`), so commas in the value survive.</summary>
    public const char AssignSeparator = '\u001f';

    /// <summary>Splits action arguments at top-level commas, respecting quotes and (), [], {} nesting, and trims surrounding quotes.</summary>
    public static List<string> Split(string body)
    {
        if (body.IndexOf(AssignSeparator) >= 0) return new List<string> { body };
        var result = new List<string>();
        var start = 0; var depth = 0; var quote = '\0';
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (quote != '\0') { if (c == quote && (i == 0 || body[i - 1] != '\\')) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            else if (c == ',' && depth == 0) { result.Add(body[start..i].Trim().Trim('"', '\'')); start = i + 1; }
        }
        if (start < body.Length || body.Length > 0) result.Add(body[start..].Trim().Trim('"', '\''));
        return result;
    }

    private static readonly Regex CallPattern = new(@"^([A-Za-z_][\w-]*)\s*(?:\((.*)\))?$", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>Parses `name` or `name(a,b)`.</summary>
    public static bool TryParseCall(string text, out string name, out List<string> args)
    {
        var m = CallPattern.Match(text.Trim());
        name = m.Success ? m.Groups[1].Value : "";
        args = m.Success && m.Groups[2].Success ? Split(m.Groups[2].Value) : new List<string>();
        if (m.Success && m.Groups[2].Success && m.Groups[2].Value.Trim().Length == 0) args = new List<string>();
        return m.Success;
    }
}

/// <summary>Per-routine-invocation local variables. Flows through awaits via AsyncLocal.</summary>
public sealed class TxlScope
{
    private static readonly AsyncLocal<TxlScope?> CurrentScope = new();
    private readonly Dictionary<string, string> vars = new(StringComparer.OrdinalIgnoreCase);
    public static TxlScope? Current { get => CurrentScope.Value; set => CurrentScope.Value = value; }
    public static bool TryGet(string name, out string value)
    {
        var scope = Current;
        if (scope is null) { value = ""; return false; }
        lock (scope.vars) return scope.vars.TryGetValue(name, out value!);
    }
    public static bool TryAssign(string name, string value)
    {
        var scope = Current;
        if (scope is null) return false;
        lock (scope.vars)
        {
            if (!scope.vars.ContainsKey(name)) return false;
            scope.vars[name] = value; return true;
        }
    }
    public void Declare(string name, string value) { lock (vars) vars[name] = value; }
    public bool Contains(string name) { lock (vars) return vars.ContainsKey(name); }
}

/// <summary>Runtime `if`/`while` conditions: comparisons, `!`, `&amp;&amp;`, `||`, contains/startsWith/endsWith.</summary>
public static class TxlCondition
{
    public static bool Evaluate(string expression, Func<string, string> resolve)
    {
        foreach (var orPart in SplitTopLevel(expression, "||"))
        {
            var all = true;
            foreach (var andPart in SplitTopLevel(orPart, "&&"))
                if (!Atom(andPart.Trim(), resolve)) { all = false; break; }
            if (all) return true;
        }
        return false;
    }

    private static bool Atom(string atom, Func<string, string> resolve)
    {
        if (atom.Length == 0) return false;
        var negate = false;
        while (atom.StartsWith('!') && !atom.StartsWith("!=")) { negate = !negate; atom = atom[1..].TrimStart(); }
        return Compare(atom, resolve) ^ negate;
    }

    private static bool Compare(string atom, Func<string, string> resolve)
    {
        foreach (var word in new[] { " contains ", " startsWith ", " endsWith " })
        {
            var at = IndexOutsideQuotes(atom, word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var left = Value(atom[..at], resolve); var right = Value(atom[(at + word.Length)..], resolve);
            return word.Trim().ToLowerInvariant() switch
            {
                "contains" => left.Contains(right, StringComparison.OrdinalIgnoreCase),
                "startswith" => left.StartsWith(right, StringComparison.OrdinalIgnoreCase),
                _ => left.EndsWith(right, StringComparison.OrdinalIgnoreCase)
            };
        }
        foreach (var written in new[] { "==", "!=", "<=", ">=", "<", ">", "=" })
        {
            var at = IndexOutsideQuotes(atom, written, StringComparison.Ordinal);
            var op = written == "=" ? "==" : written;
            if (at < 0) continue;
            var left = Value(atom[..at], resolve); var right = Value(atom[(at + written.Length)..], resolve);
            if (double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && double.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
                return op switch { "==" => a == b, "!=" => a != b, "<=" => a <= b, ">=" => a >= b, "<" => a < b, _ => a > b };
            var cmp = string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
            return op switch { "==" => cmp == 0, "!=" => cmp != 0, "<=" => cmp <= 0, ">=" => cmp >= 0, "<" => cmp < 0, _ => cmp > 0 };
        }
        var value = Value(atom, resolve);
        return value.Length > 0 && value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    private static string Value(string text, Func<string, string> resolve)
    {
        text = text.Trim();
        if (text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\''))) return text[1..^1];
        return resolve(text);
    }

    private static int IndexOutsideQuotes(string text, string needle, StringComparison comparison)
    {
        var quote = '\0';
        for (var i = 0; i <= text.Length - needle.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (string.Compare(text, i, needle, 0, needle.Length, comparison) == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitTopLevel(string text, string separator)
    {
        var parts = new List<string>(); var start = 0; var quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (string.CompareOrdinal(text, i, separator, 0, separator.Length) == 0) { parts.Add(text[start..i]); i += separator.Length - 1; start = i + 1; }
        }
        parts.Add(text[start..]);
        return parts;
    }
}

public enum TxlTaskStatus { Running, Completed, Failed, Cancelled }

public sealed class TxlTaskInfo
{
    public string Id { get; init; } = "";
    public string Routine { get; init; } = "";
    public Task<string?> Task { get; set; } = System.Threading.Tasks.Task.FromResult<string?>(null);
    public CancellationTokenSource Cts { get; init; } = new();
    public volatile bool Observed;
    public TxlTaskStatus Status => Task.IsCompletedSuccessfully ? TxlTaskStatus.Completed : Task.IsCanceled ? TxlTaskStatus.Cancelled : Task.IsFaulted ? TxlTaskStatus.Failed : TxlTaskStatus.Running;
}

public sealed partial class TxlEngine : IDisposable
{
    private enum Signal { None, Break, Continue, Return }
    private sealed class Flow { public Signal Signal; public string? Value; }

    public const int MaxRoutineDepth = 200;
    private static readonly AsyncLocal<int> Depth = new();
    private static readonly List<TxlStep> NoSteps = new();

    private readonly ITxlHost host;
    private readonly Dictionary<string, TxlRoutine> routines = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? errorHandler;
    private readonly CancellationTokenSource appCts = new();
    private readonly Queue<(string Source, Exception Error)> pendingErrors = new();
    private bool reportingError;
    private static readonly AsyncLocal<bool> InErrorHandler = new();

    public TxlEngine(ITxlHost host, IEnumerable<TxlRoutine> routines, string? errorHandler = null)
    {
        this.host = host;
        foreach (var routine in routines) this.routines[routine.Name] = routine;
        this.errorHandler = string.IsNullOrWhiteSpace(errorHandler) ? null : errorHandler;
    }

    public CancellationToken AppToken => appCts.Token;
    public bool HasRoutine(string name) => routines.ContainsKey(name);
    public string Resolve(string token) => host.ResolveValue(token);

    /// <summary>Every operation name the engine implements itself (all others are delegated to the host).</summary>
    public static readonly IReadOnlySet<string> EngineOps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "run", "let", "delay", "cancel", "taskStatus", "awaitAll", "awaitAny",
        "workerStart", "workerEvery", "workerPost", "workerReceive", "workerStop", "workerStatus", "workerJoin",
        "tcpConnect", "tcpSend", "tcpSendLine", "tcpReceive", "tcpReadLine", "tcpClose", "tcpListen", "tlsListen", "tlsConnect", "tcpAccept", "tcpStop", "tcpPort", "tcpStatus",
        "udpBind", "udpSend", "udpReceive", "udpClose"
    }.Concat(TxlDeviceOps.AllNames).Concat(TxlStdlib.AllNames).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ----- execution entry points -------------------------------------------------------------------------------

    /// <summary>Runs an action: a routine call, an engine operation, or a host built-in. Returns a routine's `return` value.</summary>
    public async Task<string?> ExecuteAsync(string op, IReadOnlyList<string> args, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (routines.ContainsKey(op)) return await CallRoutineAsync(op, args.Select(host.ResolveValue).ToList(), ct).ConfigureAwait(true);
        switch (op.ToLowerInvariant())
        {
            case "run":
                if (args.Count == 0) throw new InvalidOperationException("run needs a routine name.");
                return await CallRoutineAsync(args[0], args.Skip(1).Select(host.ResolveValue).ToList(), ct).ConfigureAwait(true);
            case "let":
            {
                if (args.Count < 1 || TxlScope.Current is null) throw new InvalidOperationException("let can only be used inside an async routine: let = name,value.");
                TxlScope.Current.Declare(args[0], args.Count > 1 ? host.ResolveValue(args[1]) : "");
                return null;
            }
            case "delay": await Task.Delay(IntArg(args, 0, "delay milliseconds", 0, 86_400_000), ct).ConfigureAwait(true); return null;
            case "cancel": CancelTask(host.ResolveValue(Arg(args, 0))); return null;
            case "taskstatus": SetOut(Arg(args, 1), TaskStatusText(host.ResolveValue(Arg(args, 0)))); return null;
            case "awaitall": await AwaitAllAsync(args, ct).ConfigureAwait(true); return null;
            case "awaitany": await AwaitAnyAsync(args, ct).ConfigureAwait(true); return null;
            case "workerstart": StartWorker(args); return null;
            case "workerevery": StartWorkerEvery(args); return null;
            case "workerpost": WorkerPost(args); return null;
            case "workerreceive": await WorkerReceiveAsync(args, ct).ConfigureAwait(true); return null;
            case "workerstop": WorkerStop(args); return null;
            case "workerstatus": SetOut(Arg(args, 1), WorkerStatusText(host.ResolveValue(Arg(args, 0)))); return null;
            case "workerjoin": return await WorkerJoinAsync(args, ct).ConfigureAwait(true);
            case "tcpconnect": await TcpConnectAsync(args, ct).ConfigureAwait(true); return null;
            case "tcpsend": await TcpSendAsync(args, false, ct).ConfigureAwait(true); return null;
            case "tcpsendline": await TcpSendAsync(args, true, ct).ConfigureAwait(true); return null;
            case "tcpreceive": await TcpReceiveAsync(args, false, ct).ConfigureAwait(true); return null;
            case "tcpreadline": await TcpReceiveAsync(args, true, ct).ConfigureAwait(true); return null;
            case "tcpclose": TcpClose(args); return null;
            case "tcplisten": TcpListen(args); return null;
            case "tlslisten": TlsListen(args); return null;
            case "tlsconnect": await TlsConnectAsync(args, ct).ConfigureAwait(true); return null;
            case "tcpaccept": await TcpAcceptAsync(args, ct).ConfigureAwait(true); return null;
            case "tcpstop": TcpStop(args); return null;
            case "tcpport": SetOut(Arg(args, 1), TcpPort(args).ToString(CultureInfo.InvariantCulture)); return null;
            case "tcpstatus": SetOut(Arg(args, 1), TcpStatus(host.ResolveValue(Arg(args, 0)))); return null;
            case "udpbind": UdpBind(args); return null;
            case "udpsend": await UdpSendAsync(args, ct).ConfigureAwait(true); return null;
            case "udpreceive": await UdpReceiveAsync(args, ct).ConfigureAwait(true); return null;
            case "udpclose": UdpClose(args); return null;
        }
        if (await TryExecuteDeviceAsync(op, args, ct).ConfigureAwait(true)) return null;
        if (await TryExecuteStdlibAsync(op, args, ct).ConfigureAwait(true)) return null;
        if (await host.TryExecuteBuiltinAsync(op, args, ct).ConfigureAwait(true)) return null;
        throw new InvalidOperationException($"Unknown TXL action '{op}'.");
    }

    public async Task<string?> CallRoutineAsync(string name, IReadOnlyList<string> resolvedArgs, CancellationToken ct = default)
    {
        if (!routines.TryGetValue(name, out var routine)) throw new InvalidOperationException($"Unknown async routine '{name}'.");
        if (resolvedArgs.Count != routine.Parameters.Count)
            throw new InvalidOperationException($"Routine '{routine.Name}' expects {routine.Parameters.Count} argument(s) but received {resolvedArgs.Count}.");
        if (Depth.Value >= MaxRoutineDepth) throw new InvalidOperationException($"Async routine calls exceeded the maximum depth of {MaxRoutineDepth}.");
        var previousScope = TxlScope.Current; var previousDepth = Depth.Value;
        var scope = new TxlScope();
        for (var i = 0; i < routine.Parameters.Count; i++) scope.Declare(routine.Parameters[i], resolvedArgs[i]);
        TxlScope.Current = scope; Depth.Value = previousDepth + 1;
        try
        {
            var flow = new Flow();
            await ExecBlock(routine.Body, flow, ct).ConfigureAwait(true);
            return flow.Value;
        }
        finally { TxlScope.Current = previousScope; Depth.Value = previousDepth; }
    }

    /// <summary>Surface an error that no routine caught: runs the `onerror` routine, or asks the host to display it.</summary>
    public void ReportError(string source, Exception error)
    {
        error = Unwrap(error);
        if (error is OperationCanceledException or TxlConnectionClosedException && source.StartsWith("handler", StringComparison.Ordinal)) return;
        // Failures raised by the handler itself are shown directly, so a broken handler cannot call itself forever.
        if (errorHandler is not null && !InErrorHandler.Value && routines.ContainsKey(errorHandler))
        {
            lock (pendingErrors)
            {
                if (pendingErrors.Count >= 100) { host.ShowError(source, error); return; }
                pendingErrors.Enqueue((source, error));
                if (reportingError) return;
                reportingError = true;
            }
            _ = Task.Run(DeliverErrorsAsync);
            return;
        }
        host.ShowError(source, error);
    }

    private async Task DeliverErrorsAsync()
    {
        InErrorHandler.Value = true;
        while (true)
        {
            (string Source, Exception Error) next;
            lock (pendingErrors)
            {
                if (pendingErrors.Count == 0) { reportingError = false; return; }
                next = pendingErrors.Dequeue();
            }
            try
            {
                var args = new List<string> { next.Error.Message, next.Source }.Take(routines[errorHandler!].Parameters.Count).ToList();
                await CallRoutineAsync(errorHandler!, args, appCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception inner) { host.ShowError("onerror", inner); }
        }
    }

    public static Exception Unwrap(Exception e) => e is AggregateException { InnerExceptions.Count: > 0 } a ? Unwrap(a.InnerExceptions[0]) : e;

    // ----- interpreter ------------------------------------------------------------------------------------------

    private async Task ExecBlock(List<TxlStep>? steps, Flow flow, CancellationToken ct)
    {
        if (steps is null) return;
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            await ExecStep(step, flow, ct).ConfigureAwait(true);
            if (flow.Signal != Signal.None) return;
        }
    }

    private bool Condition(string expression) => TxlCondition.Evaluate(expression, host.ResolveValue);

    private async Task ExecStep(TxlStep step, Flow flow, CancellationToken ct)
    {
        switch (step.Kind)
        {
            case "op": await ExecuteAsync(step.Name, TxlArgs.Split(step.Args), ct).ConfigureAwait(true); break;
            case "return": flow.Value = host.ResolveValue(step.Args); flow.Signal = Signal.Return; break;
            case "throw": throw new InvalidOperationException(host.ResolveValue(step.Args));
            case "break": flow.Signal = Signal.Break; break;
            case "continue": flow.Signal = Signal.Continue; break;
            case "if":
                await ExecBlock(Condition(step.Args) ? step.Body : step.Else, flow, ct).ConfigureAwait(true);
                break;
            case "while":
                while (Condition(step.Args))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                    await ExecBlock(step.Body, flow, ct).ConfigureAwait(true);
                    if (LoopSignal(flow)) break;
                }
                break;
            case "repeat":
            {
                var count = int.TryParse(host.ResolveValue(step.Args), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 0, 1_000_000) : 0;
                for (var i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    TxlScope.Current?.Declare("index", i.ToString(CultureInfo.InvariantCulture));
                    await Task.Yield();
                    await ExecBlock(step.Body, flow, ct).ConfigureAwait(true);
                    if (LoopSignal(flow)) break;
                }
                break;
            }
            case "for":
            {
                var items = ParseList(host.ResolveValue(step.Args));
                for (var i = 0; i < items.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    TxlScope.Current?.Declare(step.Var ?? "item", items[i]);
                    TxlScope.Current?.Declare("index", i.ToString(CultureInfo.InvariantCulture));
                    await Task.Yield();
                    await ExecBlock(step.Body, flow, ct).ConfigureAwait(true);
                    if (LoopSignal(flow)) break;
                }
                break;
            }
            case "try": await ExecTry(step, flow, ct).ConfigureAwait(true); break;
            case "parallel": await ExecParallel(step, ct).ConfigureAwait(true); break;
            case "timeout": await ExecTimeout(step, flow, ct).ConfigureAwait(true); break;
            case "lock": await ExecLock(step, flow, ct).ConfigureAwait(true); break;
            case "await": await ExecAwait(step, ct).ConfigureAwait(true); break;
            case "start":
            {
                if (!TxlArgs.TryParseCall(step.Args, out var name, out var callArgs)) throw new InvalidOperationException("start needs a routine call such as start = fetch(1) as job.");
                var id = StartTask(name, callArgs.Select(host.ResolveValue).ToList(), step.Var is not null);
                if (step.Var is not null) Assign(step.Var, id);
                break;
            }
            default: throw new InvalidOperationException($"Unsupported TXL step '{step.Kind}'.");
        }
    }

    /// <summary>Handles break/continue after a loop body. Returns true when the loop must stop.</summary>
    private static bool LoopSignal(Flow flow)
    {
        switch (flow.Signal)
        {
            case Signal.Break: flow.Signal = Signal.None; return true;
            case Signal.Continue: flow.Signal = Signal.None; return false;
            case Signal.Return: return true;
            default: return false;
        }
    }

    private async Task ExecTry(TxlStep step, Flow flow, CancellationToken ct)
    {
        try { await ExecBlock(step.Body, flow, ct).ConfigureAwait(true); }
        catch (Exception e) when (step.Catch is not null && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            if (step.Var is not null) Assign(step.Var, Unwrap(e).Message);
            await ExecBlock(step.Catch, flow, ct).ConfigureAwait(true);
        }
        finally
        {
            if (step.Finally is not null)
            {
                var cleanup = new Flow();
                await ExecBlock(step.Finally, cleanup, CancellationToken.None).ConfigureAwait(true);
                if (cleanup.Signal != Signal.None) { flow.Signal = cleanup.Signal; flow.Value = cleanup.Value; }
            }
        }
    }

    private async Task ExecParallel(TxlStep step, CancellationToken ct)
    {
        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scope = TxlScope.Current;
        async Task Child(TxlStep child)
        {
            TxlScope.Current = scope;
            try { await ExecStep(child, new Flow(), group.Token).ConfigureAwait(true); }
            catch { group.Cancel(); throw; }
        }
        var tasks = (step.Body ?? NoSteps).Select(Child).ToList();
        try { await Task.WhenAll(tasks).ConfigureAwait(true); }
        catch
        {
            // Prefer the real failure over the cancellation it caused in sibling steps.
            var real = tasks.Where(t => t.IsFaulted).Select(t => Unwrap(t.Exception!)).FirstOrDefault(e => e is not OperationCanceledException);
            if (real is not null) throw real;
            throw;
        }
    }

    private async Task ExecTimeout(TxlStep step, Flow flow, CancellationToken ct)
    {
        var ms = int.TryParse(host.ResolveValue(step.Args), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
        if (ms is < 1 or > 86_400_000) throw new InvalidOperationException("timeout must be 1–86400000 milliseconds.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ms);
        try { await ExecBlock(step.Body, flow, limit.Token).ConfigureAwait(true); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Operation timed out after {ms} ms.");
        }
    }

    private async Task ExecAwait(TxlStep step, CancellationToken ct)
    {
        var target = step.Args.Trim();
        string? result = null;
        var isCall = TxlArgs.TryParseCall(target, out var name, out var callArgs);
        string? handle = null;
        if (isCall && !target.Contains('(') && !routines.ContainsKey(name) && !EngineOps.Contains(name))
        {
            // Read the handle once: another task may overwrite the variable while we look at it.
            var value = host.ResolveValue(name);
            if (HasTask(value)) handle = value;
        }
        if (isCall && handle is null) result = await ExecuteAsync(name, callArgs, ct).ConfigureAwait(true);
        else result = await AwaitTaskAsync(handle ?? host.ResolveValue(target), ct).ConfigureAwait(true);
        if (step.Var is not null) Assign(step.Var, result ?? "");
    }

    // ----- variable helpers -------------------------------------------------------------------------------------

    /// <summary>`into`/`catch` target: existing local, else existing app state, else a new local.</summary>
    private void Assign(string name, string value)
    {
        if (TxlScope.TryAssign(name, value)) return;
        if (host.HasState(name) || TxlScope.Current is null) { host.SetState(name, value); return; }
        TxlScope.Current.Declare(name, value);
    }

    /// <summary>Output argument of an operation: existing local, otherwise app state.</summary>
    private void SetOut(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!TxlScope.TryAssign(name, value)) host.SetState(name, value);
    }

    private static string Arg(IReadOnlyList<string> args, int index) => index < args.Count ? args[index] : "";

    private int IntArg(IReadOnlyList<string> args, int index, string label, int min, int max)
    {
        if (!int.TryParse(host.ResolveValue(Arg(args, index)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new InvalidOperationException($"{label} must be a whole number from {min} to {max}.");
        return value;
    }

    private int OptionalIntArg(IReadOnlyList<string> args, int index, string label, int fallback, int min, int max)
        => index < args.Count && args[index].Length > 0 ? IntArg(args, index, label, min, max) : fallback;

    public static List<string> ParseList(string value)
    {
        value = value.Trim();
        if (value.Length == 0) return new List<string>();
        if (value.StartsWith('['))
        {
            try
            {
                if (JsonNode.Parse(value) is JsonArray array)
                    return array.Select(item => item is JsonValue v && v.TryGetValue<string>(out var s) ? s : item?.ToJsonString() ?? "").ToList();
            }
            catch (JsonException) { }
            // Not valid JSON (for example [a,b,c] with unquoted items): treat it as a plain bracketed list.
            if (value.EndsWith(']')) value = value[1..^1];
        }
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(item => item.Trim('"', '\'')).ToList();
    }

    public void Dispose()
    {
        appCts.Cancel();
        DisposeNetwork();
        DisposeDevices();
        DisposeProcesses();
        foreach (var worker in workers.Values) worker.Cts.Cancel();
        foreach (var task in tasks.Values) task.Cts.Cancel();
    }
}
