using System.Globalization;
using Txl;
using TxlRuntime;

// Tests for image analysis, camera supervisor, timing and the ShiftTracker library.
static class VisionTests
{
    static (TxlEngine Engine, DeviceFakeHost Host) Build(string source)
    {
        var parsed = Parser.Parse(source, "test.txl");
        if (parsed.Program is null || parsed.Diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception("parse failed: " + string.Join(" | ", parsed.Diagnostics));
        var diagnostics = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["test.txl"] = parsed.Program });
        if (diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception("validation failed: " + string.Join(" | ", diagnostics));
        var host = new DeviceFakeHost();
        var routines = TxlRoutineJson.Deserialize(TxlRoutineJson.Serialize(RoutineCatalog.Definitions.Values));
        return (new TxlEngine(host, routines, RoutineCatalog.ErrorHandler), host);
    }

    static async Task<DeviceFakeHost> Run(string body, Action<DeviceFakeHost>? setup = null, string extra = "")
    {
        var (engine, host) = Build(extra + "\nasync = main() (\n" + body + "\n)");
        setup?.Invoke(host);
        try { await engine.CallRoutineAsync("main", new List<string>()); }
        finally { engine.Dispose(); }
        return host;
    }

    static void Check(bool c, string m) { if (!c) throw new Exception(m); }
    static void Same(string e, string a, string w) { if (e != a) throw new Exception($"{w}: expected '{e}' but got '{a}'"); }
    static double Num(DeviceFakeHost h, string k) => double.Parse(h.Get(k), CultureInfo.InvariantCulture);

    static TxlImage Scene()
    {
        // 40x30 black image: red 10x6 rectangle at (5,4), green 4x4 square at (30,20), one stray blue pixel.
        var img = new TxlImage(40, 30, 3);
        for (var y = 4; y < 10; y++) for (var x = 5; x < 15; x++) TxlImageOps.SetPixel(img, x, y, 0, 0, 255);
        for (var y = 20; y < 24; y++) for (var x = 30; x < 34; x++) TxlImageOps.SetPixel(img, x, y, 0, 200, 0);
        TxlImageOps.SetPixel(img, 1, 1, 255, 0, 0);
        return img;
    }

    public static IEnumerable<(string Name, Func<Task> Body)> All()
    {
        yield return ("image: HSV conversion round trip and OpenCV ranges", () =>
        {
            Check(TxlImageOps.ToHsv(0, 0, 255) == (0, 255, 255), "red");
            Check(TxlImageOps.ToHsv(0, 255, 0) == (60, 255, 255), "green");
            Check(TxlImageOps.ToHsv(255, 0, 0) == (120, 255, 255), "blue");
            var (b, g, r) = TxlImageOps.FromHsv(60, 255, 255); Check(b == 0 && g == 255 && r == 0, "hsv->bgr");
            return Task.CompletedTask;
        });
        yield return ("cvPixel, cvPixelHsv, cvSetPixel, cvPixels, cvAreaRgb, cvAreaHsv", async () =>
        {
            var h = await Run("cvPixel = f,6,5,r,g,b\ncvPixelHsv = f,6,5,hh,ss,vv\ncvSetPixel = f,0,0,green\ncvPixel = f,0,0,r2,g2,b2\ncvPixels = f,5,4,2,1,list\ncvAreaRgb = f,5,4,10,6,ar,ag,ab\ncvAreaHsv = f,5,4,10,6,ah,as,av",
                x => { x.Cv.Frames["f"] = Scene(); foreach (var k in new[] { "r","g","b","hh","ss","vv","r2","g2","b2","list","ar","ag","ab","ah","as","av" }) x.State[k] = ""; });
            Same("255", h.Get("r"), "red"); Same("0", h.Get("b"), "blue"); Same("0", h.Get("hh"), "hue"); Same("255", h.Get("ss"), "sat");
            Same("200", h.Get("g2"), "set pixel"); Same("[\"#FF0000\",\"#FF0000\"]", h.Get("list"), "pixels"); Same("255", h.Get("ar"), "area red"); Same("0", h.Get("ah"), "area hue");
        });
        yield return ("cvColorMask + cvAutoColor find the marker colour", async () =>
        {
            var h = await Run("cvAutoColor = f,0,0,0,0,hue,sat,val,tol,pct\ncvColorMask = f,m,${hue},${sat},${val},${tol}\ncvMoments = m,n,mx,my",
                x => { x.Cv.Frames["f"] = Scene(); foreach (var k in new[] { "hue","sat","val","tol","pct","n","mx","my" }) x.State[k] = ""; });
            Same("0", h.Get("hue"), "dominant hue is red"); Same("60", h.Get("n"), "mask covers the red rectangle only");
            Check(Num(h, "pct") > 0, "coverage");
        });
        yield return ("cvFloodFill, cvIntegral/cvIntegralSum, cvMoments", async () =>
        {
            var h = await Run("cvFloodFill = f,6,5,10,mask,area,cx,cy\ncvIntegral = mask,ii\ncvIntegralSum = ii,5,4,10,6,sum,pct,mean\ncvIntegralSum = ii,0,0,0,0,all\ncvMoments = mask,ma,mx,my,ang,maj,mnr,ratio",
                x => { x.Cv.Frames["f"] = Scene(); foreach (var k in new[] { "area","cx","cy","sum","pct","mean","all","ma","mx","my","ang","maj","mnr","ratio" }) x.State[k] = ""; });
            Same("60", h.Get("area"), "fill area"); Same("9.5", h.Get("cx"), "centre x"); Same("6.5", h.Get("cy"), "centre y");
            Same((60 * 255).ToString(), h.Get("sum"), "integral sum"); Same("100", h.Get("pct"), "coverage percent"); Same((60 * 255).ToString(), h.Get("all"), "whole sum");
            Check(Math.Abs(Num(h, "ang")) < 1 || Math.Abs(Num(h, "ang") - 180) < 1, "a wide rectangle is horizontal"); Check(Num(h, "maj") > Num(h, "mnr"), "major > minor"); Same("60", h.Get("ma"), "moment area");
        });
        yield return ("cvBlobs and cvContours: sizes, order, outline", async () =>
        {
            var blobs = TxlImageOps.Blobs(TxlImageOps.Gray(Scene()), 1, 10, true, 1.5);
            Check(blobs.Count == 3, "3 blobs, got " + blobs.Count);
            Check(blobs[0].Area == 60 && blobs[1].Area == 16 && blobs[2].Area == 1, "sorted by area");
            Check(blobs[0].Width == 10 && blobs[0].Height == 6 && blobs[0].Left == 5 && blobs[0].Top == 4, "bounding box");
            Check(blobs[0].Points.Count == 4, "rectangle simplifies to 4 corners, got " + blobs[0].Points.Count);
            Check(Math.Abs(blobs[0].Perimeter - 28) < 1.5, "perimeter " + blobs[0].Perimeter);
            var h = await Run("cvBlobs = f,list,2\njsonGet = list,[0].area,a0\njsonCount = list,,count\ncvContours = f,poly,5\njsonGet = poly,[0].vertices,v",
                x => { x.Cv.Frames["f"] = Scene(); foreach (var k in new[] { "list", "a0", "count", "poly", "v" }) x.State[k] = ""; });
            Same("60", h.Get("a0"), "blob area via JSON"); Same("2", h.Get("count"), "min area filters the stray pixel"); Same("4", h.Get("v"), "contour vertices");
        });
        yield return ("camera: frame info, buffer, camInfo/camProp/camMode, camWait", async () =>{
            var (engine, host) = Build("async = main() (\ncamOpen = c,0,640,480,30\ncamBuffer = c,3\ncamStart = c,30\ncamInfo = c,w,hh,f\ncamProp = c,fps,pf\ncamMode = c,1280,720,60,ok\ncamInfo = c,w2\n)\nasync = info() (\ncamFrameInfo = c,n,ts,fps,age\ncamFrame = c,0,newest\ncamFrame = c,2,oldest\ncamWait = c,50,got\n)");
            try
            {
                await engine.CallRoutineAsync("main", new List<string>());
                Same("640", host.Get("w"), "camInfo width"); Same("30", host.Get("pf"), "camProp"); Same("true", host.Get("ok"), "camMode ok"); Same("1280", host.Get("w2"), "mode applied");
                for (var i = 1; i <= 4; i++) { host.Cv.Frames["c"] = new TxlImage(2, 2, 1, new byte[] { (byte)i, (byte)i, (byte)i, (byte)i }); host.Cam.OnFrame!("c"); await Task.Delay(5); }
                await engine.CallRoutineAsync("info", new List<string>());
                Same("4", host.Get("n"), "frame count"); Check(Num(host, "ts") >= 0 && Num(host, "age") >= 0 && Num(host, "fps") > 0, "timestamp, age and fps");
                Same("4", host.Cv.Frames["newest"].Data[0].ToString(), "newest buffered frame"); Same("2", host.Cv.Frames["oldest"].Data[0].ToString(), "age 2 frame");
                Same("false", host.Get("got"), "camWait times out without a new frame");
            }
            finally { engine.Dispose(); }
        });
        yield return ("camera: status events and automatic reconnect", async () =>
        {
            var (engine, host) = Build("async = onStatus(cam, status) (\nappend = log,${status};\n)\nasync = main() (\ncamOpen = c,2,640,480,30\ncamOnStatus = c,onStatus\ncamAuto = c,on,50,0,300\ncamStart = c,30\n)");
            host.State["log"] = "";
            engine.CameraWatchMs = 20;
            try
            {
                await engine.CallRoutineAsync("main", new List<string>());
                host.Cam.FailOpens = 1; host.Cam.Forced = "error";
                for (var i = 0; i < 100 && !host.Get("log").Contains("streaming;streaming") && !(host.Get("log").Split(';').Count(s => s == "streaming") >= 2); i++) await Task.Delay(50);
                var log = host.Get("log");
                Check(log.Contains("reconnecting"), "reconnecting event: " + log);
                Check(host.Cam.Log.Count(l => l.StartsWith("open c 2")) >= 3, "reopened with the same parameters (one failed): " + string.Join(",", host.Cam.Log));
                Check(host.Cam.Log.Count(l => l.StartsWith("start c")) >= 2, "stream restarted");
                Check(log.Split(';').Count(s => s == "streaming") >= 2, "streaming again: " + log);
            }
            finally { engine.Dispose(); }
        });
        yield return ("clock, delayPrecise and workerThread run on time", async () =>
        {
            var h = await Run("clock = t0\ndelayPrecise = 25.5\nclock = t1\nworkerThread = w,10,tick()\ndelay = 120\nworkerStop = w", x => { x.State["t0"] = ""; x.State["t1"] = ""; x.State["n"] = "0"; }, "state = n: 0\nasync = tick() (\nn += 1\n)");
            var dt = Num(h, "t1") - Num(h, "t0"); Check(dt >= 25.4 && dt < 45, "precise delay took " + dt);
            var n = Num(h, "n"); Check(n >= 5 && n <= 14, "dedicated thread ticked " + n + " times in 120 ms");
        });
        yield return ("shift: training, weighted classification, hysteresis and confirm", () =>
        {
            var t = new TxlShiftTracker("t"); t.SetFeatures(new[] { "x", "y*2" });
            for (var i = 0; i < 10; i++) { t.AddSample("1", new[] { 100 + i % 3.0, 50.0 }); t.AddSample("2", new[] { 200 + i % 3.0, 50.0 }); t.AddSample("3", new[] { 150.0, 150 + i % 3.0 }); }
            t.SetOption("confirm", "2"); t.SetOption("smooth", "0");
            Check(t.Classify(new[] { 101.0, 50.0 }).Gear == "1", "gear 1"); Check(t.Classify(new[] { 150.0, 151.0 }).Gear == "3", "gear 3");
            Check(t.Classify(new[] { 400.0, 400.0 }).Gear == "N", "far away is neutral");
            var d = t.Feed(new[] { 201.0, 50.0 }); Check(!d.Changed && t.Gear == "N", "needs confirm frames");
            d = t.Feed(new[] { 201.0, 50.0 }); Check(d.Changed && d.Gear == "2" && d.Previous == "N", "confirmed gear 2");
            Check(t.Feed(new[] { 100.0, 50.0 }).Gear == "2", "single outlier ignored"); 
            Check(t.Feed(new[] { 100.0, 50.0 }).Gear == "1", "then switches");
            var x = new TxlShiftTracker("x"); x.Import(t.Export()); Check(x.Classify(new[] { 201.0, 50.0 }).Gear == "2" && x.SampleCount("1") == 10, "export/import keeps training");
            return Task.CompletedTask;
        });
        yield return ("shift: smoothing and lost frames (v2 releases, hold keeps)", () =>
        {
            TxlShiftTracker Make(string mode) { var t = new TxlShiftTracker("t", mode); for (var i = 0; i < 5; i++) { t.AddSample("1", new[] { 100.0, 100.0 }); t.AddSample("2", new[] { 200.0, 100.0 }); } t.SetOption("confirm", "1"); t.SetOption("lostFrames", "2"); return t; }
            var v2 = Make("v2"); v2.Feed(new[] { 100.0, 100.0 }); Check(v2.Gear == "1", "v2 gear 1");
            v2.Lost(); v2.Lost(); Check(v2.Gear == "1" && v2.Status == "tracking", "short loss tolerated"); v2.Lost(); Check(v2.Gear == "N" && v2.Status == "lost", "long loss -> neutral");
            var hold = Make("hold"); hold.Feed(new[] { 200.0, 100.0 }); for (var i = 0; i < 5; i++) hold.Lost(); Check(hold.Gear == "2" && hold.Status == "lost", "hold keeps the gear");
            var s = Make("v2"); s.SetOption("smooth", "0.9"); s.Feed(new[] { 100.0, 100.0 }); s.Feed(new[] { 200.0, 100.0 }); Check(s.Gear == "1", "heavy smoothing resists a jump");
            return Task.CompletedTask;
        });
        yield return ("shift: V2 holds keys and vJoy buttons, V1 taps, neutral and dispose release", async () =>
        {
            var setup = "shiftNew = t,v2\nshiftFeatures = t,x,y\nshiftSet = t,confirm,1\nshiftSet = t,smooth,0\nshiftMapKey = t,1,a\nshiftMapButton = t,2,1,7\nshiftMapKey = t,3,ctrl+f\n"
                + "shiftTrain = t,1,10,10\nshiftTrain = t,1,10,11\nshiftTrain = t,2,50,10\nshiftTrain = t,3,90,10\n";
            var h = await Run(setup + "shiftFeed = t,10,10\nshiftFeed = t,50,10\nshiftGear = t,g,c,raw,dist\nshiftFeed = t,90,10\nshiftLost = t\nshiftSet = t,lostFrames,0\nshiftLost = t\nshiftFeed = t,10,10\nshiftSet = t,mode,v1\nshiftFeed = t,50,10\nshiftFeed = t,10,10", null);
            var kb = string.Join("|", h.Kb.Log); var joy = string.Join("|", h.Joy.Log);
            Check(kb.StartsWith("down 65|up 65|down 17|down 70|up 70|up 17"), "keys: " + kb);
            Check(kb.Contains("down 17|down 70|up 70|up 17|down 65|up 65") || kb.EndsWith("down 65|up 65"), "release before press / v1 tap: " + kb);
            Check(joy.Contains("button 1 7 down|button 1 7 up"), "vJoy button held then released: " + joy);
            Same("2", h.Get("g"), "shiftGear"); Check(h.Kb.Down.Count == 0, "no key stuck after the run");
        });
        yield return ("shift: shiftRecord collects measurements and gear events fire", async () =>
        {
            var (engine, host) = Build("async = changed(t, gear, prev) (\nappend = ev,${prev}>${gear};\n)\nasync = main() (\nshiftNew = t\nshiftSet = t,confirm,1\nshiftSet = t,smooth,0\nshiftOnGear = t,changed\nshiftRecord = t,1,3,3000,added\n)\nasync = feed() (\nshiftFeed = t,10,10\nshiftFeed = t,10,10\nshiftFeed = t,10,10\nshiftFeed = t,10,10\n)");
            host.State["ev"] = "";
            try
            {
                var rec = engine.CallRoutineAsync("main", new List<string>());
                await Task.Delay(100);
                await engine.CallRoutineAsync("feed", new List<string>());
                await rec; await Task.Delay(100);
                Same("3", host.Get("added"), "recorded count"); Check(host.Get("ev").Contains("N>1;"), "gear event: " + host.Get("ev"));
            }
            finally { engine.Dispose(); }
        });
        yield return ("shift: bad input is rejected", async () =>
        {
            async Task Fails(string body, string expected)
            {
                try { await Run(body); } catch (Exception e) { if (!TxlEngine.Unwrap(e).Message.Contains(expected, StringComparison.OrdinalIgnoreCase)) throw new Exception($"wanted '{expected}' got '{TxlEngine.Unwrap(e).Message}'"); return; }
                throw new Exception("expected failure: " + expected);
            }
            await Fails("shiftFeed = nope,1,2", "does not exist");
            await Fails("shiftNew = t\nshiftFeed = t,1", "2 feature");
            await Fails("shiftNew = t,v9", "mode must be");
            await Fails("shiftNew = t\nshiftTrain = t,toolonggear1,1,2", "not a gear");
            await Fails("cvPixel = nofr,0,0,r", "empty");
            await Fails("cvIntegralSum = nothing,0,0,1,1,s", "does not exist");
        });
        yield return ("review: computed cycles and empty tcpListen handler are validated", async () =>
        {
            await Task.Yield();
            var cyc = Parser.Parse("state = a: 1\ncomputed = x: y + 1\ncomputed = y: x + 1\ntext = {x}", "t.txl");
            Check(cyc.Diagnostics.Any(d => d.Severity == Severity.Error), "a computed cycle must be an error");
            var ok = Parser.Parse("async = main() (\ntcpListen = srv,0,,lan\n)", "t.txl");
            Check(ok.Program is not null, "parse");
            var diags = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["t.txl"] = ok.Program! });
            Check(!diags.Any(d => d.Severity == Severity.Error), "empty handler slot must validate: " + string.Join(" | ", diags));
        });
        yield return ("review: && short-circuits and a full queue reports instead of blocking", async () =>
        {
            var h = await Run("let = n, 0\nlet = r, x\nlet = ok, x\nr = n != 0 && 10 / n > 1\nn = 5\nok = n != 0 && 10 / n > 1\nappend = log,${r}/${ok}");
            Same("false/true", h.Get("log").ToLowerInvariant().Trim(';', ','), "short-circuit");
            try { await Run("repeat = 10050 (\nqueuePush = q,x\n)"); throw new Exception("expected full queue"); }
            catch (Exception e) when (TxlEngine.Unwrap(e).Message.Contains("full", StringComparison.OrdinalIgnoreCase)) { }
        });
    }

}
