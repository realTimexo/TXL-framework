using System.Globalization;
using Txl;
using TxlRuntime;

static class StdlibTests
{
    /// <summary>Parses a whole source, validates it and runs `main` with the given states preset.</summary>
    static async Task<FakeHost> Run(string source, params string[] states)
    {
        var parsed = Parser.Parse(source, "t.txl");
        if (parsed.Program is null || parsed.Diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception("parse failed: " + string.Join(" | ", parsed.Diagnostics));
        var diagnostics = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["t.txl"] = parsed.Program });
        if (diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception("validation failed: " + string.Join(" | ", diagnostics));
        var host = new FakeHost();
        foreach (var (key, value) in RuntimeStateCatalog.Initial) host.State[key] = value;
        foreach (var state in states) { var at = state.IndexOf('='); host.State[state[..at]] = state[(at + 1)..]; }
        var routines = TxlRoutineJson.Deserialize(TxlRoutineJson.Serialize(RoutineCatalog.Definitions.Values));
        var table = new TxlFunctionTable(TxlRoutineJson.Deserialize(TxlRoutineJson.Serialize(FunctionCatalog.Definitions.Values)));
        using var engine = new TxlEngine(host, routines, RoutineCatalog.ErrorHandler) { Functions = table };
        await engine.CallRoutineAsync("main", new List<string>());
        return host;
    }

    static void Same(string expected, string actual, string what) { if (expected != actual) throw new Exception($"{what}: expected '{expected}' but got '{actual}'"); }
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    static async Task Fails(string source, string expected, params string[] states)
    {
        try { await Run(source, states); }
        catch (Exception e) { if (!TxlEngine.Unwrap(e).Message.Contains(expected, StringComparison.OrdinalIgnoreCase)) throw new Exception($"expected '{expected}' but got '{TxlEngine.Unwrap(e).Message}'"); return; }
        throw new Exception($"expected an error containing '{expected}'");
    }

    public static IEnumerable<(string Name, Func<Task> Body)> All()
    {
        yield return ("assignments: x = value, +=, -=, *=, text holes and expressions", async () =>
        {
            var host = await Run("state = count: 0\nstate = log: []\nstate = greeting: \nasync = main() (\n let = who, Anna\n count = 5\n count += 2\n count *= 3\n count -= 1\n greeting = hello {who}!\n log += started\n log += done\n let = n, 2\n n = n * 4 + 1\n limit = 9\n)\nstate = limit: 0");
            Same("20", host.Get("count"), "count");
            Same("hello Anna!", host.Get("greeting"), "interpolation");
            Same("[\"started\",\"done\"]", host.Get("log"), "list +=");
            Same("9", host.Get("limit"), "limit");
        });
        yield return ("functions: several return values and destructuring assignment", async () =>
        {
            var host = await Run("state = q: 0\nstate = r: 0\nfunction = divide(a, b) (\n return = floor(a / b), a - floor(a / b) * b\n)\nasync = main() (\n q, r = divide(17, 5)\n)");
            Same("3", host.Get("q"), "quotient"); Same("2", host.Get("r"), "remainder");
        });
        yield return ("assignments to unknown names explain how to declare them", async () =>
        {
            await Fails("async = main() (\n total = 1\n)\n", "Unknown name 'total'");
        });
        yield return ("json actions read, write, count and validate", async () =>
        {
            var host = await Run("state = doc: {\"user\":{\"name\":\"Ada\"},\"tags\":[\"a\",\"b\"]}\nstate = name: \nstate = n: \nstate = ok: \nasync = main() (\n jsonGet = doc, user.name, name\n jsonSet = doc, user.age, 36\n jsonCount = doc, tags, n\n jsonValid = doc, ok\n)");
            Same("Ada", host.Get("name"), "jsonGet"); Same("2", host.Get("n"), "jsonCount"); Same("true", host.Get("ok"), "jsonValid");
            Check(host.Get("doc").Contains("\"age\":36"), "jsonSet did not write the value: " + host.Get("doc"));
        });
        yield return ("shared memory: sharedAdd is atomic across parallel tasks, queues and locks", async () =>
        {
            var host = await Run("state = total: \nstate = item: \nstate = size: \nasync = worker() (\n repeat = 100 (\n  sharedAdd = hits, 1\n )\n)\nasync = main() (\n start = worker() as a\n start = worker() as b\n start = worker() as c\n awaitAll = a, b, c\n sharedGet = hits, total\n queuePush = jobs, one\n queuePush = jobs, two\n queueCount = jobs, size\n queuePop = jobs, item\n)");
            Same("300", host.Get("total"), "atomic counter"); Same("2", host.Get("size"), "queue size"); Same("one", host.Get("item"), "queue order");
        });
        yield return ("lock block serialises a read-modify-write", async () =>
        {
            var host = await Run("state = total: 0\nasync = bump() (\n repeat = 50 (\n  lock = t (\n   let = v, ${total}\n   delay = 1\n   total = v + 1\n  )\n )\n)\nasync = main() (\n start = bump() as a\n start = bump() as b\n awaitAll = a, b\n)");
            Same("100", host.Get("total"), "locked total");
        });
        yield return ("queuePop times out and reports it", async () =>
        {
            await Fails("async = main() (\n queuePop = empty, x, 50\n)\nstate = x: ", "stayed empty", "x=");
        });
        yield return ("processes: procRun captures output and the exit code, errors are readable", async () =>
        {
            var host = await Run("state = text: \nstate = code: \nasync = main() (\n procRun = dotnet, --version, text, code\n)");
            Same("0", host.Get("code"), "exit code"); Check(host.Get("text").Length > 0, "no output captured");
            await Fails("async = main() (\n procRun = definitely-not-a-program-xyz, , out\n)\nstate = out: ", "Could not start");
        });
        yield return ("process start/read/wait/kill", async () =>
        {
            var host = await Run("state = lines: \nstate = code: \nasync = main() (\n procStart = p, dotnet, --version\n procWait = p, 30000, code\n procRead = p, lines\n)");
            Same("0", host.Get("code"), "exit"); Check(host.Get("lines").Length > 0, "no output");
        });
        yield return ("TLS: encrypted echo over loopback, untrusted certificates are rejected unless `insecure`", async () =>
        {
            var pfx = Path.Combine(Path.GetTempPath(), "txl-tls-" + Guid.NewGuid().ToString("N") + ".pfx");
            try
            {
                using (var rsa = System.Security.Cryptography.RSA.Create(2048))
                {
                    var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
                    var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); san.AddIpAddress(System.Net.IPAddress.Loopback);
                    request.CertificateExtensions.Add(san.Build());
                    using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
                    File.WriteAllBytes(pfx, cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "secret"));
                }
                var host = await Run("state = got: \nstate = bad: \nasync = echo(conn, remote) (\n try (\n  while = true (\n   tcpReadLine = conn, line\n   tcpSendLine = conn, secure ${line}\n  )\n ) catch = e (\n  delay = 1\n ) finally (\n  tcpClose = conn\n )\n)\nasync = main() (\n let = port, 0\n tlsListen = srv, 0, " + pfx + ", secret, echo\n tcpPort = srv, port\n try (\n  tlsConnect = bad1, 127.0.0.1, ${port}, 3000\n ) catch = e (\n  bad = ${e}\n )\n tlsConnect = c, 127.0.0.1, ${port}, 3000, insecure\n tcpSendLine = c, hello\n tcpReadLine = c, got, 3000\n tcpClose = c\n tcpStop = srv\n)");
                Same("secure hello", host.Get("got"), "TLS echo");
                Check(host.Get("bad").Contains("TLS handshake"), "untrusted certificate must be rejected: " + host.Get("bad"));
            }
            finally { if (File.Exists(pfx)) File.Delete(pfx); }
        });
        yield return ("gradients and themes: parsing, angles and @name substitution", () =>
        {
            Check(TxlGradient.TryParse("linear(90, #ff0000, #0000ff 60%)", out var g) && !g.Radial && g.Angle == 90 && g.Stops.Count == 2 && g.Stops[0].Offset == 0 && Math.Abs(g.Stops[1].Offset - 0.6) < 1e-9, "linear gradient");
            var (x1, y1, x2, y2) = g.Points(); Check(Math.Abs(x1) < 1e-9 && Math.Abs(x2 - 1) < 1e-9 && Math.Abs(y1 - 0.5) < 1e-9 && Math.Abs(y2 - 0.5) < 1e-9, "90 degrees must run left to right");
            Check(TxlGradient.TryParse("radial(@a, #000, #fff)", out var r) && r.Radial && r.Stops.Count == 3 && Math.Abs(r.Stops[1].Offset - 0.5) < 1e-9, "radial gradient");
            Check(!TxlGradient.TryParse("#ff0000", out _) && !TxlGradient.TryParse("linear(#fff)", out _), "plain colours and one-stop gradients are not gradients");
            var palette = new Dictionary<string, string> { ["accent"] = "#123456" };
            Same("linear(0, #123456, #000)", TxlTheme.Resolve("linear(0, @accent, #000)", palette), "theme substitution");
            Same("@missing", TxlTheme.Resolve("@missing", palette), "unknown theme names stay visible");
            return Task.CompletedTask;
        });
        yield return ("theme, modal, computed and reactive blocks compile and emit runtime code", () =>
        {
            const string source = "theme = dark (\n background = #111\n accent = #0af\n)\ntheme = light (\n background = #eee\n accent = #06a\n)\nstate = isAdmin: false\nstate = items: [\"a\",\"b\"]\nstate = price: 2\nstate = qty: 3\ncomputed = total: price * qty\nmodal = ask (\n title = Question\n width = 300\n text = Hi {total}\n button = Close\n action = closeModal()\n)\ngroup = bar (\n layout = responsive(500)\n text = A\n text = B\n)\nif = isAdmin = true (\n text = Admin\n) else (\n text = Guest\n)\nfor = item in items (\n text = Row {item}\n)\ntext = Total {total}\nbutton = Go\naction = setTheme(light)\nstyle (\n main (\n  background = linear(90, @accent, #000)\n  border = 1 @accent\n )\n)";
            var parsed = Parser.Parse(source, "t.txl");
            if (parsed.Program is null || parsed.Diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception(string.Join(" | ", parsed.Diagnostics));
            Check(ThemeCatalog.Themes.Count == 2 && ThemeCatalog.Themes["dark"]["accent"] == "#0af", "themes not collected");
            Check(ModalCatalog.Definitions.ContainsKey("ask") && ModalCatalog.Definitions["ask"].Properties["title"] == "Question", "modal not collected");
            Check(RuntimeStateCatalog.Computed["total"] == "price * qty", "computed not collected");
            var info = new ProjectInfo("T", "1.0.0", "TXL", "t", "t.txl", null, new WindowInfo());
            var code = WpfEmitter.Emit(info, parsed.Program, ".");
            Check(code.Contains("rebuild_cond_") && code.Contains("RuntimeCondition(") , "if on a runtime state must be reactive");
            Check(code.Contains("rebuild_each_") && code.Contains("Row ${item}"), "for over a runtime state must be reactive");
            Check(code.Contains("RegisterResponsive(") && code.Contains("case \"ask\":"), "responsive group and modal case missing");
            Check(!code.Contains("Admin\"") || code.Contains("Guest"), "both branches must be present");
            return Task.CompletedTask;
        });
        yield return ("hot reload ignores generated folders and temp files", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "proj");
            Check(HotReload.IsRelevant(root, Path.Combine(root, "main.txl")) && HotReload.IsRelevant(root, Path.Combine(root, "assets", "a.png")), "sources are relevant");
            Check(!HotReload.IsRelevant(root, Path.Combine(root, "dist", "app.exe")) && !HotReload.IsRelevant(root, Path.Combine(root, ".txl-generated", "Runtime.cs")) && !HotReload.IsRelevant(root, Path.Combine(root, "main.txl~")) && !HotReload.IsRelevant(root, Path.Combine(root, ".hidden")), "generated files are ignored");
            return Task.CompletedTask;
        });
        yield return ("module system: short imports find modules/ and lib/, modules can ship functions, components, themes and modals", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "txl-mod-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "modules")); Directory.CreateDirectory(Path.Combine(dir, "lib"));
                File.WriteAllText(Path.Combine(dir, "modules", "mathx.txl"), "function = triple(v) (\n return = v * 3\n)\n");
                File.WriteAllText(Path.Combine(dir, "lib", "ui.txl"), "component = badge (\n text = Badge\n)\ntheme = night (\n background = #000\n)\nmodal = about (\n text = About\n)\n");
                File.WriteAllText(Path.Combine(dir, "main.txl"), "import = mathx\nimport = ui\nset = n: triple(4)\ntext = ${n}\nbadge()\nbutton = Go\naction = showModal(about)\n");
                Parser.ResetCatalogs();
                var loaded = ModuleLoader.LoadImports(dir, "main.txl");
                if (loaded.Any(d => d.Severity == Severity.Error)) throw new Exception(string.Join(" | ", loaded));
                var parsed = Parser.ParseAdditionalPage(File.ReadAllText(Path.Combine(dir, "main.txl")), "main.txl");
                if (parsed.Program is null || parsed.Diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception(string.Join(" | ", parsed.Diagnostics));
                var errors = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["main.txl"] = parsed.Program }).Where(d => d.Severity == Severity.Error).ToList();
                if (errors.Count > 0) throw new Exception(string.Join(" | ", errors));
                Check(FunctionCatalog.Definitions.ContainsKey("triple") && ComponentCatalog.Definitions.ContainsKey("badge") && ThemeCatalog.Themes.ContainsKey("night") && ModalCatalog.Definitions.ContainsKey("about"), "module contents missing");
                var bad = Parser.ParseAdditionalPage("button = X\naction = showModal(abuot)\n", "x.txl");
                var diagnostics = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["x.txl"] = bad.Program! });
                Check(diagnostics.Any(d => d.Message.Contains("Did you mean 'about'")), "modal typo should suggest the right name");
            }
            finally { Directory.Delete(dir, true); }
            return Task.CompletedTask;
        });
        yield return ("time, uuid, random and file helpers", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "txl-std-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "a.txt"), "hello");
                var host = await Run($"state = id: \nstate = r: \nstate = t: \nstate = list: \nstate = size: \nasync = main() (\n uuid = id\n random = r, 5, 5\n now = t, yyyy\n dirCreate = {Path.Combine(dir, "sub")}\n fileCopy = {Path.Combine(dir, "a.txt")}, {Path.Combine(dir, "b.txt")}\n fileList = {dir}, list\n fileSize = {Path.Combine(dir, "b.txt")}, size\n)");
                Check(Guid.TryParse(host.Get("id"), out _), "uuid"); Same("5", host.Get("r"), "random"); Same(DateTime.Now.Year.ToString(), host.Get("t"), "now");
                Same("[\"a.txt\",\"b.txt\",\"sub\"]", host.Get("list"), "fileList"); Same("5", host.Get("size"), "fileSize");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        });
    }
}
