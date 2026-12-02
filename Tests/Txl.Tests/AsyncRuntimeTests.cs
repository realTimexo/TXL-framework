using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Txl;
using TxlRuntime;

/// <summary>A minimal in-memory host so the real TXL engine can be executed on any OS.</summary>
sealed class FakeHost : ITxlHost
{
    private readonly object gate = new();
    public readonly Dictionary<string, string> State = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Shown = new();
    public readonly List<string> Log = new();

    public string Get(string key) { lock (gate) return State.GetValueOrDefault(key, ""); }
    public bool HasState(string key) { lock (gate) return State.ContainsKey(key); }
    public void SetState(string key, string value) { if (TxlScope.TryAssign(key, value)) return; lock (gate) State[key] = value; }

    public string ResolveValue(string token)
    {
        if (TxlScope.TryGet(token, out var local)) return local;
        lock (gate) { if (State.TryGetValue(token, out var state)) return state; }
        return Regex.Replace(token, @"\$\{([^{}]+)\}", m => { var n = m.Groups[1].Value.Trim(); return TxlScope.TryGet(n, out var l) ? l : Get(n); });
    }

    public Task<bool> TryExecuteBuiltinAsync(string op, IReadOnlyList<string> a, CancellationToken ct)
    {
        string R(int i) => i < a.Count ? ResolveValue(a[i]) : "";
        switch (op.ToLowerInvariant())
        {
            case "set": SetState(a[0], R(1)); return Task.FromResult(true);
            case "append": SetState(a[0], (TxlScope.TryGet(a[0], out var cur) ? cur : Get(a[0])) + R(1)); return Task.FromResult(true);
            case "log": lock (gate) Log.Add(R(0)); return Task.FromResult(true);
            case "fail": throw new InvalidOperationException(R(0));
            case "math":
                var l = double.Parse(R(1), CultureInfo.InvariantCulture); var r = double.Parse(R(2), CultureInfo.InvariantCulture);
                SetState(a[3], (R(0) == "add" ? l + r : l - r).ToString(CultureInfo.InvariantCulture)); return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public void ShowError(string source, Exception error) { lock (gate) Shown.Add(source + ": " + error.Message); }
}

static class AsyncRuntimeTests
{
    static (TxlEngine Engine, FakeHost Host) Build(string source, string? errorHandlerOverride = null)
    {
        var parsed = Parser.Parse(source, "test.txl");
        if (parsed.Program is null || parsed.Diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception("parse failed: " + string.Join(" | ", parsed.Diagnostics));
        var diagnostics = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["test.txl"] = parsed.Program });
        if (diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception("validation failed: " + string.Join(" | ", diagnostics));
        var host = new FakeHost();
        foreach (var key in new[] { "got", "collected", "caught", "errmsg", "errsrc", "ticks", "count", "out" }) host.State[key] = "";
        // The routines are round-tripped through JSON exactly like a generated app does.
        var routines = TxlRoutineJson.Deserialize(TxlRoutineJson.Serialize(RoutineCatalog.Definitions.Values));
        return (new TxlEngine(host, routines, errorHandlerOverride ?? RoutineCatalog.ErrorHandler), host);
    }

    static async Task<string?> RunMain(string source, FakeHost? hostOut = null)
    {
        var (engine, host) = Build(source);
        using (engine) return await engine.CallRoutineAsync("main", new List<string>());
    }

    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    static void Equal(string? expected, string? actual, string what) { if (expected != actual) throw new Exception($"{what}: expected '{expected}' but got '{actual}'"); }

    public static IEnumerable<(string Name, Func<Task> Body)> All()
    {
        yield return ("html helper: iframe-only pages fill the view, data-* attributes do not hide the real defaults", () =>
        {
            var page = TxlHtml.PrepareDocument("<iframe src=\"https://www.youtube.com/embed/1nlY7QReMXk\" data-referrerpolicy=\"x\" data-allow=\"y\"></iframe>");
            Check(page.Contains("background:transparent") && page.Contains("height:100%") && page.Contains("overflow:hidden"), "iframe-only fill style missing");
            Check(page.Contains(" referrerpolicy=\"strict-origin-when-cross-origin\"") && page.Contains(" allow=\"accelerometer"), "data-* attributes suppressed the real defaults");
            var own = TxlHtml.PrepareDocument("<iframe width=\"300\" height=\"200\" referrerpolicy=\"no-referrer\" allow=\"fullscreen\" allowfullscreen src=\"https://a.b\"></iframe>");
            Check(!own.Contains("strict-origin-when-cross-origin\"></iframe>") && own.Split("referrerpolicy=").Length == 2, "author attributes must be kept");
            return Task.CompletedTask;
        });

        yield return ("Examples/SelfTest: the async, worker, TCP and UDP checks all pass on a fake host", async () =>
        {
            var dir = AppContext.BaseDirectory;
            string? file = null;
            for (var d = new DirectoryInfo(dir); d is not null && file is null; d = d.Parent)
            {
                var candidate = Path.Combine(d.FullName, "Examples", "SelfTest", "main.txl");
                if (File.Exists(candidate)) file = candidate;
            }
            Check(file is not null, "Examples/SelfTest/main.txl not found");
            var (engine, host) = Build(File.ReadAllText(file!));
            using (engine)
            {
                foreach (var state in RuntimeStateCatalog.Initial) host.State[state.Key] = state.Value;
                foreach (var routine in new[] { "testAsync", "testWorker", "testTcp", "testUdp" })
                    await engine.CallRoutineAsync(routine, new List<string>());
            }
            var report = host.Get("report");
            Check(!report.Contains("[FAIL]"), "self test reported a failure: " + report);
            var passes = Regex.Matches(report, @"\[PASS\]").Count;
            Check(passes >= 10, $"expected at least 10 passing checks, got {passes}: {report}");
            Check(host.Shown.Count == 0, "unexpected errors: " + string.Join(" | ", host.Shown));
        });

        yield return ("async routine: parameters, locals, return value and await into", async () =>
        {
            var result = await RunMain("""
async = greet(name, times) (
  let = out,
  repeat = ${times} (
    let = out,${out}${name};
  )
  return = ${out}
)
async = main() (
  await = greet(ab, 3) into answer
  return = ${answer}
)
""");
            Equal("ab;ab;ab;", result, "greeting");
        });

        yield return ("async routine: if/else, while, for, break and continue", async () =>
        {
            var result = await RunMain("""
async = main() (
  let = n,0
  let = acc,
  while = n < 10 (
    math = add,${n},1,n
    if = n == 3 (
      continue
    )
    if = n > 6 (
      break
    ) else (
      let = acc,${acc}${n}
    )
  )
  for = item in [a,b,c] (
    let = acc,${acc}-${item}${index}
  )
  return = ${acc}
)
""");
            Equal("12456-a0-b1-c2", result, "loop result");
        });

        yield return ("async routine: try/catch/finally with throw and nested cleanup", async () =>
        {
            var (engine, host) = Build("""
async = main() (
  try (
    try (
      throw = inner failure
    ) finally (
      append = collected,[cleanup]
    )
  ) catch = problem (
    append = collected,[caught:${problem}]
  ) finally (
    append = collected,[done]
  )
  try (
    throw = boom
  ) catch = second (
    append = collected,[${second}]
  )
)
""");
            using (engine) await engine.CallRoutineAsync("main", new List<string>());
            Equal("[cleanup][caught:inner failure][done][boom]", host.Get("collected"), "try/finally order");
        });

        yield return ("start/await run tasks concurrently and awaitAll joins them", async () =>
        {
            var sw = Stopwatch.StartNew();
            var result = await RunMain("""
async = nap(ms, tag) (
  delay = ${ms}
  return = ${tag}
)
async = main() (
  start = nap(400,a) as first
  start = nap(400,b) as second
  awaitAll = first,second
  await = first into one
  await = second into two
  return = ${one}${two}
)
""");
            Equal("ab", result, "joined results");
            Check(sw.ElapsedMilliseconds < 750, $"tasks did not overlap ({sw.ElapsedMilliseconds} ms)");
        });

        yield return ("awaitAny returns the winner and local variables stay isolated per task", async () =>
        {
            var result = await RunMain("""
async = nap(ms, tag) (
  let = mine,${tag}
  delay = ${ms}
  return = ${mine}
)
async = main() (
  let = winner,
  start = nap(600,slow) as s
  start = nap(20,fast) as f
  awaitAny = s,f,winner
  await = ${winner} into who
  return = ${who}
)
""");
            Equal("fast", result, "fastest task");
        });

        yield return ("cancel stops a task and reports cancelled status", async () =>
        {
            var result = await RunMain("""
async = slow() (
  delay = 60000
)
async = main() (
  let = st,
  start = slow() as job
  delay = 50
  cancel = job
  try (
    await = job
  ) catch = e (
    set = caught,yes
  )
  taskStatus = job,st
  return = ${st}
)
""");
            Equal("cancelled", result, "status");
        });

        yield return ("timeout block raises a catchable timeout error", async () =>
        {
            var (engine, host) = Build("""
async = main() (
  try (
    timeout = 80 (
      delay = 5000
    )
  ) catch = e (
    set = caught,${e}
  )
)
""");
            using (engine) await engine.CallRoutineAsync("main", new List<string>());
            Check(host.Get("caught").Contains("timed out after 80 ms"), "timeout message was '" + host.Get("caught") + "'");
        });

        yield return ("parallel block runs steps together and a failure cancels the siblings", async () =>
        {
            var sw = Stopwatch.StartNew();
            var (engine, host) = Build("""
async = main() (
  parallel (
    delay = 300
    delay = 300
    append = collected,x
  )
  try (
    parallel (
      delay = 30000
      throw = parallel failure
    )
  ) catch = e (
    set = caught,${e}
  )
)
""");
            using (engine) await engine.CallRoutineAsync("main", new List<string>());
            Equal("x", host.Get("collected"), "parallel statement ran");
            Equal("parallel failure", host.Get("caught"), "real failure (not the cancellation) is reported");
            Check(sw.ElapsedMilliseconds < 2500, "sibling was not cancelled");
        });

        yield return ("global onerror handles failures of fire-and-forget tasks and falls back to the host", async () =>
        {
            var (engine, host) = Build("""
onerror = report
async = report(message, source) (
  set = errmsg,${message}
  set = errsrc,${source}
)
async = bad() (
  throw = boom
)
async = main() (
  start = bad()
  delay = 200
)
""");
            using (engine) await engine.CallRoutineAsync("main", new List<string>());
            Equal("boom", host.Get("errmsg"), "message passed to onerror");
            Equal("task bad", host.Get("errsrc"), "source passed to onerror");
            var (engine2, host2) = Build("async = main() (\n start = bad()\n delay = 150\n)\nasync = bad() (\n throw = visible\n)");
            using (engine2) await engine2.CallRoutineAsync("main", new List<string>());
            Check(host2.Shown.Count == 1 && host2.Shown[0] == "task bad: visible", "host fallback was not used: " + string.Join(",", host2.Shown));
        });

        yield return ("unknown actions, wrong arity and runaway recursion are reported", async () =>
        {
            var (engine, _) = Build("async = loop() (\n loop()\n)");
            using (engine)
            {
                try { await engine.CallRoutineAsync("loop", new List<string>()); throw new Exception("recursion was not stopped"); }
                catch (InvalidOperationException e) { Check(e.Message.Contains("maximum depth"), e.Message); }
                try { await engine.ExecuteAsync("doesNotExist", new List<string>()); throw new Exception("unknown action accepted"); }
                catch (InvalidOperationException e) { Check(e.Message.Contains("Unknown TXL action"), e.Message); }
                try { await engine.CallRoutineAsync("loop", new List<string> { "extra" }); throw new Exception("arity not checked"); }
                catch (InvalidOperationException e) { Check(e.Message.Contains("expects 0"), e.Message); }
            }
        });

        yield return ("background worker receives posted messages, can be joined and stopped", async () =>
        {
            var (engine, host) = Build("""
async = consumer() (
  let = msg,
  let = ok,
  while = true (
    workerReceive = msg,3000,ok
    if = ok != true (
      return = timeout
    )
    append = collected,${msg}
    if = msg == stop (
      return = done
    )
  )
)
async = forever() (
  while = true (
    delay = 10
  )
)
async = main() (
  let = result,
  let = st,
  workerStart = w,consumer()
  workerPost = w,a
  workerPost = w,b
  workerPost = w,stop
  workerJoin = w,result
  workerStart = f,forever()
  workerStop = f
  workerStatus = w,st
  return = ${result}/${st}
)
""");
            using (engine) Equal("done/completed", await engine.CallRoutineAsync("main", new List<string>()), "worker result");
            Equal("abstop", host.Get("collected"), "messages in order");
        });

        yield return ("workerEvery runs a routine repeatedly on a background thread until stopped", async () =>
        {
            var (engine, host) = Build("""
async = tick() (
  append = ticks,x
)
async = main() (
  workerEvery = t,20,tick()
  repeat = 100 (
    if = ${ticks} contains xxxx (
      break
    )
    delay = 50
  )
  workerStop = t
  delay = 60
  return = ${ticks}
)
""");
            string? ticks;
            using (engine) ticks = await engine.CallRoutineAsync("main", new List<string>());
            Check(ticks is { Length: >= 4 }, "periodic worker ticked only " + (ticks?.Length ?? 0) + " times");
            var after = host.Get("ticks").Length;
            await Task.Delay(120);
            Equal(after.ToString(), host.Get("ticks").Length.ToString(), "worker kept running after workerStop");
        });

        yield return ("TCP server handler and client exchange lines over loopback", async () =>
        {
            var result = await RunMain("""
async = echo(conn, remote) (
  try (
    while = true (
      tcpReadLine = conn,line
      tcpSendLine = conn,echo: ${line}
    )
  ) catch = err (
    set = got,closed
  ) finally (
    tcpClose = conn
  )
)
async = client(port) (
  let = reply,
  let = second,
  tcpConnect = c,127.0.0.1,${port}
  tcpSendLine = c,hello
  tcpReadLine = c,reply,3000
  tcpSend = c,wor
  tcpSendLine = c,ld
  tcpReadLine = c,second,3000
  tcpClose = c
  return = ${reply}|${second}
)
async = main() (
  let = port,
  tcpListen = srv,0,echo
  tcpPort = srv,port
  await = client(${port}) into answer
  tcpStop = srv
  return = ${answer}
)
""");
            Equal("echo: hello|echo: world", result, "TCP echo");
        });

        yield return ("TCP tcpAccept without handler, tcpReceive and closed-connection errors", async () =>
        {
            var result = await RunMain("""
async = peer(port) (
  tcpConnect = p,127.0.0.1,${port}
  tcpSend = p,ping
  delay = 50
  tcpClose = p
)
async = main() (
  let = port,
  let = conn,
  let = data,
  let = state,
  tcpListen = srv,0
  tcpPort = srv,port
  start = peer(${port}) as t
  tcpAccept = srv,conn,3000
  tcpReceive = ${conn},data,3000
  try (
    tcpReceive = ${conn},data,3000
  ) catch = e (
    let = state,${e}
  )
  tcpStatus = ${conn},st
  return = ${data}/${state}
)
""");
            Check(result is not null && result.StartsWith("ping/") && result.Contains("closed"), "unexpected result " + result);
        });

        yield return ("TCP receive timeout is reported and connect failure is catchable", async () =>
        {
            var result = await RunMain("""
async = main() (
  let = port,
  let = line,
  let = refused,no
  tcpListen = srv,0
  tcpPort = srv,port
  tcpConnect = c,127.0.0.1,${port}
  try (
    tcpReadLine = c,line,120
  ) catch = e (
    let = line,${e}
  )
  tcpStop = srv
  try (
    tcpConnect = d,127.0.0.1,${port},500
  ) catch = e2 (
    let = refused,yes
  )
  return = ${line}/${refused}
)
""");
            Equal("tcpReadLine timed out after 120 ms./yes", result, "timeouts");
        });

        yield return ("UDP bind with handler routine and unbound sender", async () =>
        {
            var result = await RunMain("""
async = onDatagram(id, text, from) (
  set = got,${id}:${text}
)
async = main() (
  let = port,
  udpBind = rx,0,onDatagram
  tcpPort = rx,port
  udpSend = tx,127.0.0.1,${port},ping
  repeat = 100 (
    if = got != "" (
      break
    )
    delay = 20
  )
  return = ${got}
)
""");
            Equal("rx:ping", result, "udp handler");
        });

        yield return ("UDP udpReceive queue returns text and sender", async () =>
        {
            var result = await RunMain("""
async = main() (
  let = port,
  let = text,
  let = from,
  udpBind = rx,0
  tcpPort = rx,port
  udpSend = tx,127.0.0.1,${port},hello udp
  udpReceive = rx,text,from,2000
  udpClose = rx
  return = ${text}
)
""");
            Equal("hello udp", result, "udp receive");
        });

        yield return ("socket limits: duplicate names and invalid ports are rejected", async () =>
        {
            var (engine, _) = Build("async = main() (\n delay = 1\n)");
            using (engine)
            {
                await engine.ExecuteAsync("tcpListen", new List<string> { "dup", "0" });
                try { await engine.ExecuteAsync("tcpListen", new List<string> { "dup", "0" }); throw new Exception("duplicate accepted"); }
                catch (InvalidOperationException e) { Check(e.Message.Contains("already exists"), e.Message); }
                try { await engine.ExecuteAsync("tcpConnect", new List<string> { "x", "127.0.0.1", "70000" }); throw new Exception("bad port accepted"); }
                catch (InvalidOperationException e) { Check(e.Message.Contains("port"), e.Message); }
            }
        });

        yield return ("runtime conditions: comparisons, numbers, negation, and/or, contains", () =>
        {
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["a"] = "5", ["b"] = "10", ["name"] = "Ada Lovelace", ["flag"] = "false", ["empty"] = "" };
            string R(string t) => vars.GetValueOrDefault(t, t);
            bool E(string s) => TxlCondition.Evaluate(s, R);
            Check(E("a < b") && !E("a > b") && E("a <= 5") && E("b >= 10") && E("a != b") && E("a == 5.0"), "numeric comparison failed");
            Check(E("name contains Love") && E("name startsWith ada") && E("name endsWith lace") && !E("name contains xyz"), "string operators failed");
            Check(!E("flag") && E("!flag") && !E("empty") && E("a") && !E("0"), "truthiness failed");
            Check(E("a < b && name contains Ada") && E("flag || a == 5") && !E("flag || empty") && E("a == 1 || b == 10 && a == 5"), "boolean operators failed");
            Check(E("\"x || y\" == \"x || y\""), "operators inside quotes must be ignored");
            return Task.CompletedTask;
        });

        yield return ("html helper converts YouTube links and adds referrer policy (error 153 fix)", () =>
        {
            foreach (var url in new[] { "https://www.youtube.com/watch?v=BSKHG42t89Q&t=30s", "https://youtu.be/BSKHG42t89Q", "https://www.youtube.com/shorts/BSKHG42t89Q", "https://www.youtube.com/embed/BSKHG42t89Q", "https://m.youtube.com/watch?v=BSKHG42t89Q" })
            {
                Check(TxlHtml.TryYouTubeEmbed(new Uri(url), out var embed), url + " was not recognised");
                Check(embed.AbsolutePath == "/embed/BSKHG42t89Q" && embed.Host == "www.youtube.com" && embed.Query.Contains("origin=https%3A%2F%2Ftxl.app"), "bad embed URL " + embed);
            }
            Check(TxlHtml.TryYouTubeEmbed(new Uri("https://www.youtube.com/watch?v=BSKHG42t89Q&t=30s"), out var timed) && timed.Query.Contains("start=30"), "start time lost");
            Check(!TxlHtml.TryYouTubeEmbed(new Uri("https://example.com/watch?v=BSKHG42t89Q"), out _) && !TxlHtml.TryYouTubeEmbed(new Uri("https://www.youtube.com/watch?v=<script>"), out _), "non-YouTube or unsafe id accepted");
            var doc = TxlHtml.PrepareDocument("<h1>Video</h1><iframe src='https://www.youtube.com/embed/BSKHG42t89Q'></iframe>");
            Check(doc.Contains("referrerpolicy=\"strict-origin-when-cross-origin\"") && doc.Contains("allowfullscreen") && doc.Contains("<meta name=\"referrer\"") && doc.StartsWith("<!doctype html>", StringComparison.OrdinalIgnoreCase), "iframe was not prepared: " + doc);
            var kept = TxlHtml.PrepareDocument("<html><head></head><body><iframe src='x' referrerpolicy='no-referrer' allow='fullscreen'></iframe></body></html>");
            Check(kept.Contains("referrerpolicy='no-referrer'") && !kept.Contains("strict-origin-when-cross-origin\" allow"), "explicit attributes must be preserved");
            Check(TxlHtml.YouTubeWrapper(new Uri("https://www.youtube.com/embed/BSKHG42t89Q?rel=0&origin=x"), 640, 360).Contains("&amp;origin=x"), "wrapper must escape the URL");
            return Task.CompletedTask;
        });

        yield return ("parser diagnostics for async routines", () =>
        {
            string[] Errors(string source)
            {
                var parsed = Parser.Parse(source, "t.txl");
                var program = parsed.Program ?? new ProgramAst(new List<Node>());
                return parsed.Diagnostics.Concat(ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["t.txl"] = program })).Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToArray();
            }
            Check(Errors("async = a() (\n set = x,1\n").Any(m => m.Contains("Missing closing")), "missing close not reported");
            Check(Errors("async = a() (\n break\n)").Any(m => m.Contains("only be used inside")), "break outside loop accepted");
            Check(Errors("async = a() (\n nope = 1\n)").Any(m => m.Contains("Unknown action 'nope'")), "unknown action accepted");
            Check(Errors("async = a(x) (\n set = y,1\n)\nasync = b() (\n a(1,2)\n)").Any(m => m.Contains("expects 1 argument")), "arity not checked");
            Check(Errors("async = a() (\n start = ghost() as t\n)").Any(m => m.Contains("not an async routine")), "start of unknown routine accepted");
            Check(Errors("onerror = ghost").Any(m => m.Contains("not defined")), "missing onerror routine accepted");
            Check(Errors("async = set() (\n delay = 1\n)").Any(m => m.Contains("built-in action name")), "builtin name shadowing accepted");
            Check(Errors("async = a() (\n try (\n delay = 1\n )\n)").Any(m => m.Contains("needs a `catch")), "try without catch accepted");
            Check(Errors("async = a() (\n workerStart = w,ghost()\n)").Any(m => m.Contains("workerStart needs a call")), "worker with unknown routine accepted");
            Check(Errors("async = h(a,b,c) (\n delay = 1\n)\nasync = a() (\n tcpListen = s,0,h\n)").Any(m => m.Contains("too many parameters")), "handler arity accepted");
            Check(Errors("async = a() (\n delay = 1\n)\nasync = a() (\n delay = 2\n)").Any(m => m.Contains("already defined")), "duplicate routine accepted");
            Check(Errors("async = ok(x) (\n if = x == 1 (\n  delay = 1\n ) else (\n  delay = 2\n )\n)\nasync = go() (\n try (\n  ok(1)\n ) catch = e (\n  delay = 1\n ) finally (\n  delay = 1\n )\n)").Length == 0, "valid routines were rejected");
            return Task.CompletedTask;
        });
    }
}
