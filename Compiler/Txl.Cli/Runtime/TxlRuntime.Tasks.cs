#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;

namespace TxlRuntime;

public sealed class TxlWorker
{
    public string Name { get; init; } = "";
    public Channel<string> Inbox { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.Wait, SingleReader = false });
    public CancellationTokenSource Cts { get; init; } = new();
    private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Completes only when the worker really ends, so a join issued while it is still starting waits for it.</summary>
    public Task<string?> Task => completion.Task;
    public void Attach(Task<string?> inner) => inner.ContinueWith(t =>
    {
        if (t.IsFaulted) completion.TrySetException(t.Exception!.InnerExceptions);
        else if (t.IsCanceled) completion.TrySetCanceled();
        else completion.TrySetResult(t.Result);
    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    public bool Stopped;
    public TxlTaskStatus Status => Task.IsCompletedSuccessfully ? TxlTaskStatus.Completed : Task.IsCanceled ? TxlTaskStatus.Cancelled : Task.IsFaulted ? TxlTaskStatus.Failed : TxlTaskStatus.Running;
}

public sealed partial class TxlEngine
{
    private const int MaxTrackedTasks = 1000;
    private const int MaxWorkers = 64;
    private readonly ConcurrentDictionary<string, TxlTaskInfo> tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TxlWorker> workers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AsyncLocal<TxlWorker?> CurrentWorker = new();
    private long taskCounter;

    // ----- tasks (start / await / cancel) ------------------------------------------------------------------------

    /// <summary>Starts a routine concurrently on the thread pool and returns its task id.</summary>
    public string StartTask(string routine, IReadOnlyList<string> resolvedArgs, bool hasHandle)
    {
        if (!routines.ContainsKey(routine)) throw new InvalidOperationException($"Unknown async routine '{routine}'.");
        var id = "task-" + Interlocked.Increment(ref taskCounter).ToString(CultureInfo.InvariantCulture);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(appCts.Token);
        var info = new TxlTaskInfo { Id = id, Routine = routine, Cts = cts };
        var args = resolvedArgs.ToList();
        info.Task = Task.Run(() => CallRoutineAsync(routine, args, cts.Token));
        PruneTasks();
        tasks[id] = info;
        if (!hasHandle)
            info.Task.ContinueWith(t => ReportError("task " + routine, t.Exception!), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return id;
    }

    private void PruneTasks()
    {
        if (tasks.Count < MaxTrackedTasks) return;
        foreach (var finished in tasks.Values.Where(t => t.Task.IsCompleted).Take(MaxTrackedTasks / 2).ToList()) tasks.TryRemove(finished.Id, out _);
    }

    private bool HasTask(string id) => tasks.ContainsKey(id);

    private TxlTaskInfo FindTask(string id) => tasks.TryGetValue(id.Trim(), out var info) ? info : throw new InvalidOperationException($"Unknown task '{id}'. Start one with: start = routine(args) as handle.");

    public async Task<string?> AwaitTaskAsync(string id, CancellationToken ct)
    {
        var info = FindTask(id);
        info.Observed = true;
        return await info.Task.WaitAsync(ct).ConfigureAwait(true);
    }

    private void CancelTask(string id) { var info = FindTask(id); info.Cts.Cancel(); }

    private string TaskStatusText(string id) => tasks.TryGetValue(id.Trim(), out var info) ? info.Status.ToString().ToLowerInvariant() : "unknown";

    private IEnumerable<TxlTaskInfo> HandleArgs(IReadOnlyList<string> args, int count)
    {
        for (var i = 0; i < count; i++) yield return FindTask(host.ResolveValue(args[i]));
    }

    private async Task AwaitAllAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0) return;
        var infos = HandleArgs(args, args.Count).ToList();
        foreach (var info in infos) info.Observed = true;
        try { await Task.WhenAll(infos.Select(i => i.Task)).WaitAsync(ct).ConfigureAwait(true); }
        catch when (!ct.IsCancellationRequested)
        {
            var first = infos.Where(i => i.Task.IsFaulted).Select(i => Unwrap(i.Task.Exception!)).FirstOrDefault();
            if (first is not null) throw first;
            throw;
        }
    }

    /// <summary>awaitAny = h1,h2,...[,winnerState] — the last argument is treated as an output state only when it is not a task id.</summary>
    private async Task AwaitAnyAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var handleCount = args.Count;
        string? output = null;
        if (args.Count > 1 && !HasTask(host.ResolveValue(args[^1]))) { output = args[^1]; handleCount--; }
        if (handleCount == 0) throw new InvalidOperationException("awaitAny needs at least one task handle.");
        var infos = HandleArgs(args, handleCount).ToList();
        var done = await Task.WhenAny(infos.Select(i => i.Task)).WaitAsync(ct).ConfigureAwait(true);
        var winner = infos.First(i => ReferenceEquals(i.Task, done));
        winner.Observed = true;
        if (output is not null) SetOut(output, winner.Id);
        await done.ConfigureAwait(true); // surface its exception
    }

    // ----- background workers --------------------------------------------------------------------------------------

    private TxlWorker NewWorker(string name)
    {
        if (name.Length == 0) throw new InvalidOperationException("A worker needs a name.");
        if (workers.TryGetValue(name, out var existing) && existing.Status == TxlTaskStatus.Running && !existing.Stopped)
            throw new InvalidOperationException($"Worker '{name}' is already running. Stop it with workerStop first.");
        if (workers.Count >= MaxWorkers && !workers.ContainsKey(name))
        {
            foreach (var done in workers.Values.Where(w => w.Task.IsCompleted).ToList()) workers.TryRemove(new KeyValuePair<string, TxlWorker>(done.Name, done));
            if (workers.Count >= MaxWorkers) throw new InvalidOperationException($"At most {MaxWorkers} workers can exist at once.");
        }
        var worker = new TxlWorker { Name = name, Cts = CancellationTokenSource.CreateLinkedTokenSource(appCts.Token) };
        workers[name] = worker;
        return worker;
    }

    private void FinishWorker(TxlWorker worker)
    {
        worker.Task.ContinueWith(t =>
        {
            worker.Inbox.Writer.TryComplete();
            if (t.IsFaulted) ReportError("worker " + worker.Name, t.Exception!);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>workerStart = name,routine(args)</summary>
    private void StartWorker(IReadOnlyList<string> args)
    {
        var name = host.ResolveValue(Arg(args, 0)).Trim();
        if (!TxlArgs.TryParseCall(Arg(args, 1), out var routine, out var callArgs)) throw new InvalidOperationException("workerStart needs: workerStart = name,routine(args).");
        if (!routines.ContainsKey(routine)) throw new InvalidOperationException($"Unknown async routine '{routine}'.");
        var resolved = callArgs.Select(host.ResolveValue).ToList();
        var worker = NewWorker(name);
        worker.Attach(Task.Run(() => { CurrentWorker.Value = worker; return CallRoutineAsync(routine, resolved, worker.Cts.Token); }));
        FinishWorker(worker);
    }

    /// <summary>workerEvery = name,intervalMs,routine(args) — runs the routine repeatedly on a background thread; overlapping runs are skipped.</summary>
    private void StartWorkerEvery(IReadOnlyList<string> args)
    {
        var name = host.ResolveValue(Arg(args, 0)).Trim();
        var interval = IntArg(args, 1, "workerEvery interval", 10, 86_400_000);
        if (!TxlArgs.TryParseCall(Arg(args, 2), out var routine, out var callArgs)) throw new InvalidOperationException("workerEvery needs: workerEvery = name,intervalMs,routine(args).");
        if (!routines.ContainsKey(routine)) throw new InvalidOperationException($"Unknown async routine '{routine}'.");
        var resolved = callArgs.Select(host.ResolveValue).ToList();
        var worker = NewWorker(name);
        worker.Attach(Task.Run<string?>(async () =>
        {
            CurrentWorker.Value = worker;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(interval));
            try
            {
                while (await timer.WaitForNextTickAsync(worker.Cts.Token).ConfigureAwait(false))
                {
                    try { await CallRoutineAsync(routine, resolved, worker.Cts.Token).ConfigureAwait(false); }
                    catch (Exception e) when (e is not OperationCanceledException) { ReportError("worker " + name, e); }
                }
            }
            catch (OperationCanceledException) { }
            return null;
        }));
        FinishWorker(worker);
    }

    private TxlWorker FindWorker(string name) => workers.TryGetValue(name.Trim(), out var w) ? w : throw new InvalidOperationException($"Unknown worker '{name}'.");

    private void WorkerPost(IReadOnlyList<string> args)
    {
        var worker = FindWorker(host.ResolveValue(Arg(args, 0)));
        if (worker.Stopped || worker.Task.IsCompleted) throw new InvalidOperationException($"Worker '{worker.Name}' is not running.");
        if (!worker.Inbox.Writer.TryWrite(host.ResolveValue(Arg(args, 1)))) throw new InvalidOperationException($"Worker '{worker.Name}' inbox is full (1000 messages).");
    }

    /// <summary>workerReceive = messageState[,timeoutMs[,okState]] — only valid inside a worker routine.</summary>
    private async Task WorkerReceiveAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var worker = CurrentWorker.Value ?? throw new InvalidOperationException("workerReceive can only be used inside a routine started with workerStart.");
        var timeout = OptionalIntArg(args, 1, "workerReceive timeout", -1, 1, 86_400_000);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, worker.Cts.Token);
        if (timeout > 0) limit.CancelAfter(timeout);
        string message = ""; var ok = false;
        try { message = await worker.Inbox.Reader.ReadAsync(limit.Token).ConfigureAwait(true); ok = true; }
        catch (OperationCanceledException) when (timeout > 0 && limit.IsCancellationRequested && !ct.IsCancellationRequested && !worker.Cts.IsCancellationRequested) { }
        catch (ChannelClosedException) { throw new OperationCanceledException("Worker was stopped."); }
        SetOut(Arg(args, 0), message);
        if (args.Count > 2) SetOut(args[2], ok ? "true" : "false");
    }

    private void WorkerStop(IReadOnlyList<string> args)
    {
        var worker = FindWorker(host.ResolveValue(Arg(args, 0)));
        worker.Stopped = true;
        worker.Cts.Cancel();
        worker.Inbox.Writer.TryComplete();
    }

    private string WorkerStatusText(string name)
        => workers.TryGetValue(name.Trim(), out var w) ? (w.Stopped && w.Task.IsCompleted ? "cancelled" : w.Status.ToString().ToLowerInvariant()) : "unknown";

    private async Task<string?> WorkerJoinAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var worker = FindWorker(host.ResolveValue(Arg(args, 0)));
        string? result = null;
        try { result = await worker.Task.WaitAsync(ct).ConfigureAwait(true); }
        catch (OperationCanceledException) when (worker.Stopped && !ct.IsCancellationRequested) { }
        if (args.Count > 1) SetOut(args[1], result ?? "");
        return result;
    }
}
