using System.Globalization;
using Txl;
using TxlRuntime;

sealed class FakeKeyboard : ITxlKeyboardBackend
{
    public readonly List<string> Log = new();
    public readonly HashSet<int> Down = new();
    public void Key(int virtualKey, bool down) { lock (Log) { Log.Add((down ? "down " : "up ") + virtualKey); if (down) Down.Add(virtualKey); else Down.Remove(virtualKey); } }
    public void Text(string text) { lock (Log) Log.Add("text " + text); }
    public bool IsDown(int virtualKey) => Down.Contains(virtualKey);
}

sealed class FakeJoystick : ITxlJoystickBackend
{
    public readonly List<string> Log = new();
    public readonly HashSet<int> Owned = new();
    public bool Enabled => true;
    public string Status(int device) => Owned.Contains(device) ? "own" : "free";
    public void Acquire(int device) { Log.Add("acquire " + device); Owned.Add(device); }
    public void Release(int device) { Log.Add("release " + device); Owned.Remove(device); }
    public void Axis(int device, TxlJoyAxis axis, double fraction) => Log.Add($"axis {device} {axis} {fraction.ToString("0.###", CultureInfo.InvariantCulture)}");
    public void Button(int device, int button, bool down) => Log.Add($"button {device} {button} {(down ? "down" : "up")}");
    public void Pov(int device, int pov, int centidegrees) => Log.Add($"pov {device} {pov} {centidegrees}");
    public void Reset(int device) => Log.Add("reset " + device);
}

sealed class FakeCamera : ITxlCameraBackend
{
    public readonly List<string> Log = new();
    public Action<string>? OnFrame;
    public int FailOpens;
    public string Forced = "";
    public readonly HashSet<string> Open_ = new(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<string> Streaming = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<int> ListCameras() => new[] { 0, 2 };
    public void Open(string id, int index, int width, int height, int fps) { Log.Add($"open {id} {index} {width}x{height}@{fps}"); if (FailOpens > 0) { FailOpens--; throw new InvalidOperationException("fake open failure"); } Open_.Add(id); }
    public void Start(string id, int fps, Action<string>? onFrame) { Log.Add($"start {id} {fps}"); OnFrame = onFrame; Streaming.Add(id); }
    public void Stop(string id) { Log.Add("stop " + id); Streaming.Remove(id); }
    public Task ReadAsync(string id, string frame, CancellationToken ct) { Log.Add($"read {id} {frame}"); return Task.CompletedTask; }
    public void SetProperty(string id, string property, double value) => Log.Add($"set {id} {property} {value.ToString(CultureInfo.InvariantCulture)}");
    public double GetProperty(string id, string property) => property == "width" ? (ModeWidth == 0 ? 640 : ModeWidth) : property == "height" ? (ModeHeight == 0 ? 480 : ModeHeight) : 30;
    public int ModeWidth, ModeHeight;
    public bool SetMode(string id, int width, int height, int fps) { ModeWidth = width; ModeHeight = height; return true; }
    public string Status(string id) => Forced.Length > 0 ? Forced : Streaming.Contains(id) ? "streaming" : Open_.Contains(id) ? "open" : "closed";
    public void Close(string id) { Log.Add("close " + id); Open_.Remove(id); Streaming.Remove(id); }
    public void CloseAll() { Log.Add("closeall"); Open_.Clear(); Streaming.Clear(); }
}

sealed class FakeVision : ITxlVisionBackend
{
    public readonly List<string> Log = new();
    public readonly Dictionary<string, TxlImage> Frames = new(StringComparer.OrdinalIgnoreCase);
    public TxlImage GetImage(string frame) => Frames.TryGetValue(frame, out var image) ? image.Clone() : throw new InvalidOperationException("Frame '" + frame + "' is empty. Capture it or load it first.");
    public void PutImage(string frame, TxlImage image) => Frames[frame] = image.Clone();
    public IReadOnlyList<string> Execute(string op, IReadOnlyList<string> args)
    {
        Log.Add(op + ":" + string.Join("|", args));
        if (op.Equals("cvCopy", StringComparison.OrdinalIgnoreCase) && args.Count >= 2 && Frames.TryGetValue(args[0], out var frame)) Frames[args[1]] = frame.Clone();
        return op.ToLowerInvariant() switch
        {
            "cvinfo" => new[] { "640", "480", "3" },
            "cvcentroid" => new[] { "320.5", "240", "999" },
            "cvcountnonzero" => new[] { "42" },
            _ => Array.Empty<string>()
        };
    }
}

sealed class DeviceFakeHost : FakeHost, ITxlDeviceHost
{
    public readonly FakeKeyboard Kb = new(); public readonly FakeJoystick Joy = new(); public readonly FakeCamera Cam = new(); public readonly FakeVision Cv = new();
    public ITxlCameraBackend? CameraBackend => Cam;
    public ITxlVisionBackend? VisionBackend => Cv;
    public ITxlKeyboardBackend? KeyboardBackend => Kb;
    public ITxlJoystickBackend? JoystickBackend => Joy;
    public string ResolveDevicePath(string path, bool forWrite) => (forWrite ? "data:" : "asset:") + path;
}

static class DeviceTests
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

    static async Task<DeviceFakeHost> Run(string body, Action<DeviceFakeHost>? afterRun = null, bool dispose = true)
    {
        var (engine, host) = Build("async = main() (\n" + body + "\n)");
        try { await engine.CallRoutineAsync("main", new List<string>()); afterRun?.Invoke(host); }
        finally { if (dispose) engine.Dispose(); }
        return host;
    }

    static async Task Fails(string body, string expected)
    {
        try { await Run(body); }
        catch (Exception e) { if (!TxlEngine.Unwrap(e).Message.Contains(expected, StringComparison.OrdinalIgnoreCase)) throw new Exception($"expected error containing '{expected}' but got '{TxlEngine.Unwrap(e).Message}'"); return; }
        throw new Exception($"expected an error containing '{expected}' but the script succeeded");
    }

    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    static void Same(string expected, string actual, string what) { if (expected != actual) throw new Exception($"{what}: expected '{expected}' but got '{actual}'"); }

    public static IEnumerable<(string Name, Func<Task> Body)> All()
    {
        yield return ("device keys: names, raw codes and extended keys", () =>
        {
            Check(TxlKeys.Parse("A") == 0x41 && TxlKeys.Parse("enter") == 0x0D && TxlKeys.Parse("F5") == 0x74 && TxlKeys.Parse("numpad3") == 0x63 && TxlKeys.Parse("vk:0x41") == 0x41 && TxlKeys.Parse("vk:27") == 27, "key names");
            Check(!TxlKeys.TryParse("nonsense", out _) && !TxlKeys.TryParse("vk:999", out _), "invalid keys must be rejected");
            Check(TxlKeys.IsExtended(TxlKeys.Parse("left")) && TxlKeys.IsExtended(TxlKeys.Parse("delete")) && !TxlKeys.IsExtended(TxlKeys.Parse("a")) && TxlKeys.IsMedia(TxlKeys.Parse("volumeup")), "extended/media flags");
            return Task.CompletedTask;
        });
        yield return ("keyboard: kbPress, kbCombo order, kbType, kbIsDown", async () =>
        {
            var host = await Run("kbPress = a,5\nkbCombo = ctrl+shift+s,5\nkbType = Hi\nkbDown = space\nkbIsDown = space,down1\nkbUp = space\nkbIsDown = space,down2");
            Same("down 65|up 65|down 17|down 16|down 83|up 83|up 16|up 17|text Hi|down 32|up 32", string.Join("|", host.Kb.Log), "keyboard events");
            Same("true", host.Get("down1"), "kbIsDown while held"); Same("false", host.Get("down2"), "kbIsDown after release");
        });
        yield return ("keyboard: held keys are released when the engine is disposed", async () =>
        {
            var (engine, host) = Build("async = main() (\nkbDown = w\nkbDown = shift\n)");
            await engine.CallRoutineAsync("main", new List<string>());
            Check(host.Kb.Down.Count == 2, "keys should be held");
            engine.Dispose();
            Check(host.Kb.Down.Count == 0, "Dispose must release every held key so none stays stuck");
        });
        yield return ("keyboard: kbReleaseAll and bad input", async () =>
        {
            var host = await Run("kbDown = a\nkbDown = b\nkbReleaseAll()");
            Check(host.Kb.Down.Count == 0, "kbReleaseAll");
            await Fails("kbPress = notakey", "Unknown key");
            await Fails("kbCombo = ctrl++a", "kbCombo needs keys");
            await Fails("kbPress = a,99999999", "hold time");
        });
        yield return ("vJoy: auto-acquire, axis percent, buttons, toggle, press and POV", async () =>
        {
            var host = await Run("vjoyAxis = 1,x,50\nvjoyAxis = 1,slider1,100\nvjoyButton = 1,3,down\nvjoyButton = 1,3,toggle\nvjoyButton = 1,4,toggle\nvjoyPress = 1,5,5\nvjoyPov = 1,1,right\nvjoyPov = 1,1,center\nvjoyPov = 1,2,45.5\nvjoyStatus = 1,st\nvjoyEnabled = en", dispose: false);
            Same("acquire 1|axis 1 X 0.5|axis 1 Slider1 1|button 1 3 down|button 1 3 up|button 1 4 down|button 1 5 down|button 1 5 up|pov 1 1 9000|pov 1 1 -1|pov 1 2 4550",
                string.Join("|", host.Joy.Log), "vJoy calls");
            Same("own", host.Get("st"), "vjoyStatus"); Same("true", host.Get("en"), "vjoyEnabled");
        });
        yield return ("vJoy: invalid values are rejected and devices are released on dispose", async () =>
        {
            await Fails("vjoyAxis = 1,x,150", "0 to 100");
            await Fails("vjoyAxis = 1,banana,50", "Unknown vJoy axis");
            await Fails("vjoyAxis = 17,x,50", "device number");
            await Fails("vjoyButton = 1,0,down", "button number");
            await Fails("vjoyButton = 1,1,sideways", "down, up or toggle");
            await Fails("vjoyPov = 1,5,up", "POV hat number");
            await Fails("vjoyPov = 1,1,sideways", "direction");
            var (engine, host) = Build("async = main() (\nvjoyAxis = 2,y,25\nvjoyButton = 2,1,down\n)");
            await engine.CallRoutineAsync("main", new List<string>());
            engine.Dispose();
            Check(host.Joy.Log.Contains("reset 2") && host.Joy.Log.Contains("release 2") && host.Joy.Owned.Count == 0, "Dispose must reset and release vJoy devices: " + string.Join("|", host.Joy.Log));
        });
        yield return ("vJoy POV directions", () =>
        {
            Check(TxlEngine.ParsePovDirection("up") == 0 && TxlEngine.ParsePovDirection("Left") == 27000 && TxlEngine.ParsePovDirection("upright") == 4500 && TxlEngine.ParsePovDirection("center") == -1 && TxlEngine.ParsePovDirection("90") == 9000 && TxlEngine.ParsePovDirection("359.99") == 35999, "pov parse");
            try { TxlEngine.ParsePovDirection("360"); throw new Exception("360 must be rejected"); } catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
        yield return ("camera: open, list, read, set, status, close and name validation", async () =>
        {
            var host = await Run("camList = cams\ncamOpen = cam1,0,640,480,30\ncamSet = cam1,brightness,0.5\ncamSet = cam1,autofocus,off\ncamRead = cam1,shot\ncamStatus = cam1,s1\ncamClose = cam1\ncamStatus = cam1,s2");
            Same("0,2", host.Get("cams"), "camList");
            Same("open cam1 0 640x480@30|set cam1 brightness 0.5|set cam1 autofocus 0|read cam1 shot|close cam1", string.Join("|", host.Cam.Log.Where(l => !l.StartsWith("closeall"))), "camera calls");
            Same("open", host.Get("s1"), "status while open"); Same("closed", host.Get("s2"), "status after close");
            await Fails("camOpen = 9bad,0", "camera name");
            await Fails("camOpen = c,0,640", "both width and height");
            await Fails("camOpen = c,99", "camera index");
            await Fails("camSet = c,sparkle,1", "Unknown camera property");
            await Fails("camRead = c,bad name!", "frame name");
        });
        yield return ("camera: continuous capture calls the routine per frame and skips overlapping frames", async () =>
        {
            var source = "async = onFrame(tag) (\nappend = log,${tag}\ndelay = 150\n)\nasync = main() (\ncamOpen = cam1,0\ncamStart = cam1,30,onFrame(F)\n)";
            var (engine, host) = Build(source);
            host.State["log"] = "";
            await engine.CallRoutineAsync("main", new List<string>());
            Check(host.Cam.OnFrame is not null && host.Cam.Log.Contains("start cam1 30"), "camStart should register a frame handler");
            for (var i = 0; i < 5; i++) host.Cam.OnFrame!("cam1");   // five frames arrive while the first call is still running
            await Task.Delay(500);
            Same("F", host.Get("log"), "only the first frame runs while the routine is busy");
            host.Cam.OnFrame!("cam1"); await Task.Delay(300);
            Same("FF", host.Get("log"), "the next frame runs once the routine finished");
            engine.Dispose();
            Check(host.Cam.Log.Contains("closeall"), "Dispose must close the cameras");
        });
        yield return ("camera: camStart rejects an unknown routine and wrong argument count", async () =>
        {
            var (engine, host) = Build("async = one(a) (\ndelay = 1\n)\nasync = bad() (\ncamOpen = c,0\ncamStart = c,30,one()\n)\nasync = bad2() (\ncamStart = c,30,missing()\n)");
            using (engine)
            {
                try { await engine.CallRoutineAsync("bad", new List<string>()); throw new Exception("expected failure"); } catch (InvalidOperationException e) when (e.Message.Contains("expects 1")) { }
                try { await engine.CallRoutineAsync("bad2", new List<string>()); throw new Exception("expected failure"); } catch (InvalidOperationException e) when (e.Message.Contains("not one")) { }
            }
        });
        yield return ("OpenCV: outputs, path resolution and argument checks", async () =>
        {
            var host = await Run("cvLoad = pic,images/a.png\ncvInfo = pic,w,h,c\ncvCentroid = mask,cx,cy\ncvCountNonZero = mask,n\ncvSave = pic,out/b.png\ncvResize = pic,small,320,240");
            Same("640", host.Get("w"), "width"); Same("480", host.Get("h"), "height"); Same("3", host.Get("c"), "channels");
            Same("320.5", host.Get("cx"), "centroid x"); Same("240", host.Get("cy"), "centroid y"); Same("42", host.Get("n"), "count");
            Check(host.Cv.Log[0] == "cvLoad:pic|asset:images/a.png" && host.Cv.Log[4] == "cvSave:pic|data:out/b.png", "paths must be resolved by the host: " + string.Join(";", host.Cv.Log));
            await Fails("cvResize = a,b,10", "takes 4 argument");
            await Fails("cvBlur = a", "2 to 3 arguments");
        });
        yield return ("device actions are validated at compile time", () =>
        {
            var parsed = Parser.Parse("async = main() (\ncvResize = a,b\nkbPress()\nvjoyAxis = 1,x\ncamStart = c,30,main(),extra\n)", "test.txl");
            var found = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["test.txl"] = parsed.Program! }).Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
            Check(found.Count(m => m.Contains("takes")) >= 3, "wrong argument counts should be compile errors: " + string.Join(" | ", found));
            var good = Parser.Parse("async = ok() (\nkbCombo = ctrl+c\nvjoyAxis = 1,x,50\ncvGray = a,b\ncamOpen = c,0\n)", "test.txl");
            var clean = ActionValidator.Validate(new Dictionary<string, ProgramAst> { ["test.txl"] = good.Program! });
            Check(clean.Count == 0, "valid device actions must produce no diagnostics: " + string.Join(" | ", clean));
            return Task.CompletedTask;
        });
        yield return ("vision detection, frame element, project file and support files", () =>
        {
            Check(TxlDeviceOps.UsesVision("button = go\nasync = x() (\ncamOpen = c,0\n)") && TxlDeviceOps.UsesVision("frame(view) = cam1") && TxlDeviceOps.UsesVision("  cvGray = a,b") && !TxlDeviceOps.UsesVision("text = camera shop\nkbPress = a\nvjoyAxis = 1,x,5"), "UsesVision");
            Parser.ResetCatalogs();
            var parsed = Parser.Parse("frame = cam1\nframe(view) = cam1");
            if (parsed.Diagnostics.Any(d => d.Severity == Severity.Error)) throw new Exception(string.Join(";", parsed.Diagnostics));
            var emitted = WpfEmitter.Emit(new ProjectInfo("Test", "1.0.0", "TXL", "test", "main.txl", null, new WindowInfo()), parsed.Program!, ".");
            foreach (var fragment in new[] { "ITxlDeviceHost", "MakeFrameView", "TxlWinKeyboard", "TxlWinJoystick", "TxlVision.Instance", "ResolveDevicePath" })
                if (!emitted.Contains(fragment)) throw new Exception("emitted app is missing " + fragment);
            if (emitted.Contains("{{")) throw new Exception("unreplaced placeholder");
            var info = new ProjectInfo("Test", "1.0.0", "TXL", "test", "main.txl", null, new WindowInfo());
            Check(WpfEmitter.ProjectFile(info, true).Contains("OpenCvSharp4.runtime.win") && !WpfEmitter.ProjectFile(info).Contains("OpenCvSharp"), "OpenCV packages only when used");
            var plain = WpfEmitter.SupportFiles(false).Select(f => f.Name).ToList(); var vision = WpfEmitter.SupportFiles(true).Select(f => f.Name).ToList();
            Check(plain.Contains("TxlRuntime.Devices.cs") && plain.Contains("TxlDevices.Input.Windows.cs") && plain.Contains("TxlDevices.Vision.Stub.cs") && !plain.Contains("TxlDevices.Vision.Windows.cs"), "plain support files: " + string.Join(",", plain));
            Check(vision.Contains("TxlDevices.Vision.Windows.cs") && !vision.Contains("TxlDevices.Vision.Stub.cs"), "vision support files: " + string.Join(",", vision));
            return Task.CompletedTask;
        });
        yield return ("TxlColors", () =>
        {
            Check(TxlColors.TryParse("#FF8000", out var r, out var g, out var b) && r == 255 && g == 128 && b == 0 && TxlColors.TryParse("#0f0", out r, out g, out b) && g == 255 && TxlColors.TryParse("Red", out r, out _, out _) && r == 255 && !TxlColors.TryParse("nope", out _, out _, out _), "colours");
            return Task.CompletedTask;
        });
    }
}
