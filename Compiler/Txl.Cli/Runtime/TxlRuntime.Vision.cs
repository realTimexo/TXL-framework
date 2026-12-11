#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TxlRuntime;

// Engine side of the advanced image analysis (cvPixel, cvFloodFill, cvBlobs, ...), the advanced camera actions
// (reconnect, timestamps, frame buffer, status events), precise timing and dedicated worker threads.
// Everything here is portable .NET and testable on Linux; only the backends in RuntimeWindows/ touch OpenCV.

/// <summary>Per-camera bookkeeping that the engine keeps next to the backend: open parameters, frame statistics, buffer, supervisor.</summary>
internal sealed class TxlCamState
{
    public string Id = "";
    public int Index = -1, Width, Height, Fps;
    public int StartFps = 30;
    public bool StreamRequested;
    public Action<string>? UserTrigger;
    public long Count;
    public long LastTicks;             // Stopwatch ticks of the newest frame, 0 = none yet
    public long StartedTicks;          // when streaming (re)started, for the "no frames at all" check
    public double FpsAverage;
    public int BufferSize;
    public long BufferWrites;
    public string? StatusRoutine;
    public string LastStatus = "closed";
    public bool Auto, Reconnecting, Failed;
    public int IntervalMs = 1000, MaxTries, StaleMs = 2000;
    public CancellationTokenSource? WatchCts;
    public Task? Watch;
    public TaskCompletionSource<bool> Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly object Lock = new();
}

public sealed partial class TxlEngine
{
    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();
    private readonly ConcurrentDictionary<string, TxlCamState> camStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TxlIntegral> integrals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> eventChains = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxIntegrals = 16;

    /// <summary>How often the camera supervisor looks at the cameras (milliseconds).</summary>
    public int CameraWatchMs { get; set; } = 100;

    private static double MillisecondsNow() => (Stopwatch.GetTimestamp() - ClockOrigin) * 1000.0 / Stopwatch.Frequency;

    // ----- dispatch --------------------------------------------------------------------------------------------

    /// <summary>cv image analysis, advanced camera actions, timing and dedicated workers. Returns false for other names.</summary>
    private async Task<bool> TryExecuteVisionPlusAsync(string op, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (TxlDeviceOps.Image.TryGetValue(op, out var spec)) { RunImage(op, spec, args); return true; }
        switch (op.ToLowerInvariant())
        {
            case "caminfo": CameraInfo(args); return true;
            case "camprop": CameraProp(args); return true;
            case "cammode": CameraMode(args); return true;
            case "camauto": CameraAuto(args); return true;
            case "camonstatus": CameraOnStatus(args); return true;
            case "camframeinfo": CameraFrameInfo(args); return true;
            case "cambuffer": CameraBuffer(args); return true;
            case "camframe": CameraFrame(args); return true;
            case "camwait": await CameraWaitAsync(args, ct).ConfigureAwait(true); return true;
            case "clock": SetOut(Arg(args, 0), MillisecondsNow().ToString("0.###", CultureInfo.InvariantCulture)); return true;
            case "delayprecise": await DelayPreciseAsync(DoubleArg(args, 0, "delayPrecise milliseconds", 0, 3_600_000), ct).ConfigureAwait(true); return true;
            case "workerthread": StartWorkerThread(args); return true;
        }
        return await TryExecuteShiftAsync(op, args, ct).ConfigureAwait(true);
    }

    // ----- image analysis ----------------------------------------------------------------------------------------

    private TxlImage Img(IReadOnlyList<string> args, int index) => Vision.GetImage(TxlFrames.CheckName(host.ResolveValue(Arg(args, index))));
    private void PutImg(IReadOnlyList<string> args, int index, TxlImage image) => Vision.PutImage(TxlFrames.CheckName(host.ResolveValue(Arg(args, index))), image);
    private void Out(IReadOnlyList<string> args, int index, double value) { if (index < args.Count) SetOut(args[index], TxlImageOps.Fmt(value)); }
    private void OutText(IReadOnlyList<string> args, int index, string value) { if (index < args.Count) SetOut(args[index], value); }
    private int Coord(IReadOnlyList<string> args, int index, string label) => IntArg(args, index, label, -1_000_000, 1_000_000);
    private double OptDouble(IReadOnlyList<string> args, int index, string label, double min, double max, double fallback)
        => index < args.Count && host.ResolveValue(args[index]).Trim().Length > 0 ? DoubleArg(args, index, label, min, max) : fallback;

    private void RunImage(string op, TxlDeviceOps.Spec spec, IReadOnlyList<string> args)
    {
        if (args.Count < spec.Min || args.Count > spec.Max) throw new InvalidOperationException(TxlDeviceOps.CheckArity(op, args.Count) ?? $"Wrong number of arguments for {op}.");
        switch (op.ToLowerInvariant())
        {
            case "cvpixel":
            {
                var (b, g, r) = TxlImageOps.Pixel(Img(args, 0), Coord(args, 1, "x"), Coord(args, 2, "y"));
                Out(args, 3, r); Out(args, 4, g); Out(args, 5, b); return;
            }
            case "cvpixelhsv":
            {
                var (pb, pg, pr) = TxlImageOps.Pixel(Img(args, 0), Coord(args, 1, "x"), Coord(args, 2, "y"));
                var (h, s, v) = TxlImageOps.ToHsv(pb, pg, pr);
                Out(args, 3, h); Out(args, 4, s); Out(args, 5, v); return;
            }
            case "cvsetpixel":
            {
                var img = Img(args, 0);
                if (!TxlColors.TryParse(host.ResolveValue(Arg(args, 3)), out var r, out var g, out var b)) throw new InvalidOperationException("cvSetPixel colour must be #RRGGBB or a name such as red.");
                TxlImageOps.SetPixel(img, Coord(args, 1, "x"), Coord(args, 2, "y"), b, g, r);
                PutImg(args, 0, img); return;
            }
            case "cvpixels":
            {
                var img = Img(args, 0); var x = Coord(args, 1, "x"); var y = Coord(args, 2, "y");
                var w = IntArg(args, 3, "width", 1, 64); var h = IntArg(args, 4, "height", 1, 64);
                if (x < 0 || y < 0 || x + w > img.Width || y + h > img.Height) throw new InvalidOperationException($"cvPixels area {x},{y} {w}x{h} is outside the {img.Width}x{img.Height} frame.");
                var items = new List<string>();
                for (var yy = y; yy < y + h; yy++) for (var xx = x; xx < x + w; xx++) { var (b, g, r) = TxlImageOps.Pixel(img, xx, yy); items.Add($"\"#{r:X2}{g:X2}{b:X2}\""); }
                OutText(args, 5, "[" + string.Join(",", items) + "]"); return;
            }
            case "cvareargb":
            {
                var (b, g, r) = TxlImageOps.AreaMeanBgr(Img(args, 0), Coord(args, 1, "x"), Coord(args, 2, "y"), Coord(args, 3, "width"), Coord(args, 4, "height"));
                Out(args, 5, r); Out(args, 6, g); Out(args, 7, b); return;
            }
            case "cvareahsv":
            {
                var (h, s, v) = TxlImageOps.AreaMeanHsv(Img(args, 0), Coord(args, 1, "x"), Coord(args, 2, "y"), Coord(args, 3, "width"), Coord(args, 4, "height"));
                Out(args, 5, h); Out(args, 6, s); Out(args, 7, v); return;
            }
            case "cvtohsv": PutImg(args, 1, TxlImageOps.ToHsvImage(Img(args, 0))); return;
            case "cvfromhsv": PutImg(args, 1, TxlImageOps.FromHsvImage(Img(args, 0))); return;
            case "cvcolormask":
            {
                var mask = TxlImageOps.ColorMask(Img(args, 0), DoubleArg(args, 2, "hue", 0, 179), DoubleArg(args, 3, "saturation", 0, 255), DoubleArg(args, 4, "value", 0, 255),
                    DoubleArg(args, 5, "hue tolerance", 0, 90), OptDouble(args, 6, "saturation tolerance", 0, 255, 60), OptDouble(args, 7, "value tolerance", 0, 255, 70));
                PutImg(args, 1, mask); return;
            }
            case "cvautocolor":
            {
                var found = TxlImageOps.DominantColor(Img(args, 0), Coord(args, 1, "x"), Coord(args, 2, "y"), Coord(args, 3, "width"), Coord(args, 4, "height"));
                if (found is null) { Out(args, 5, -1); Out(args, 6, -1); Out(args, 7, -1); Out(args, 8, 0); Out(args, 9, 0); return; }
                var (h, s, v, tol, percent) = found.Value;
                Out(args, 5, h); Out(args, 6, s); Out(args, 7, v); Out(args, 8, tol); Out(args, 9, percent); return;
            }
            case "cvfloodfill":
            {
                var image = Img(args, 0);
                var fill = TxlImageOps.FloodFill(image, Coord(args, 1, "x"), Coord(args, 2, "y"), IntArg(args, 3, "tolerance", 0, 255));
                PutImg(args, 4, new TxlImage(image.Width, image.Height, 1, fill.Mask));
                Out(args, 5, fill.Area); Out(args, 6, fill.X); Out(args, 7, fill.Y); return;
            }
            case "cvintegral":
            {
                var name = TxlFrames.CheckName(host.ResolveValue(Arg(args, 1)));
                if (!integrals.ContainsKey(name) && integrals.Count >= MaxIntegrals) throw new InvalidOperationException($"At most {MaxIntegrals} integral images can exist at once. Free some with cvFree.");
                integrals[name] = TxlImageOps.BuildIntegral(Img(args, 0), args.Count > 2 ? host.ResolveValue(args[2]) : "gray");
                return;
            }
            case "cvintegralsum":
            {
                var name = TxlFrames.CheckName(host.ResolveValue(Arg(args, 0)));
                if (!integrals.TryGetValue(name, out var integral)) throw new InvalidOperationException($"Integral image '{name}' does not exist. Build it first with cvIntegral = frame,{name}.");
                int x = Coord(args, 1, "x"), y = Coord(args, 2, "y"), w = Coord(args, 3, "width"), h = Coord(args, 4, "height");
                if (w == 0 && h == 0) { x = 0; y = 0; w = integral.Width; h = integral.Height; }
                var x0 = Math.Max(0, x); var y0 = Math.Max(0, y); var x1 = Math.Min(integral.Width, x + w); var y1 = Math.Min(integral.Height, y + h);
                if (w < 0 || h < 0 || x1 <= x0 || y1 <= y0) throw new InvalidOperationException($"Area {x},{y} {w}x{h} is outside the {integral.Width}x{integral.Height} integral image.");
                var sum = integral.Sum(x0, y0, x1 - x0, y1 - y0); var area = (double)(x1 - x0) * (y1 - y0);
                Out(args, 5, sum); Out(args, 6, sum / (255.0 * area) * 100.0); Out(args, 7, sum / area); return;
            }
            case "cvmoments":
            {
                var m = TxlImageOps.Moments(Img(args, 0));
                Out(args, 1, m.Area); Out(args, 2, m.X); Out(args, 3, m.Y); Out(args, 4, m.Angle); Out(args, 5, m.Major); Out(args, 6, m.Minor); Out(args, 7, m.Ratio); return;
            }
            case "cvblobs":
            {
                var blobs = TxlImageOps.Blobs(Img(args, 0), OptionalIntArg(args, 2, "minimum area", 1, 0, 100_000_000), OptionalIntArg(args, 3, "maximum blob count", 16, 1, 256), false, 0);
                OutText(args, 1, TxlImageOps.BlobsJson(blobs, false)); return;
            }
            case "cvcontours":
            {
                var epsilon = OptDouble(args, 3, "epsilon", 0, 100, 2);
                var blobs = TxlImageOps.Blobs(Img(args, 0), OptionalIntArg(args, 2, "minimum area", 20, 0, 100_000_000), 16, true, epsilon);
                OutText(args, 1, TxlImageOps.BlobsJson(blobs, true)); return;
            }
        }
        throw new InvalidOperationException($"Unknown image action '{op}'.");
    }

    private void FreeIntegral(string name) { integrals.TryRemove(name.Trim(), out _); }
    private void FreeAllIntegrals() => integrals.Clear();

    // ----- camera supervisor -------------------------------------------------------------------------------------

    private TxlCamState CamState(string id) => camStates.GetOrAdd(id, key => new TxlCamState { Id = key });

    private TxlCamState OpenCamState(string id)
        => camStates.TryGetValue(id, out var state) ? state : throw new InvalidOperationException($"Camera '{id}' is not open. Open it first with camOpen = {id},0.");

    /// <summary>Called by camOpen after the backend opened the camera.</summary>
    private void CameraOpened(string id, int index, int width, int height, int fps)
    {
        var s = CamState(id);
        lock (s.Lock) { s.Index = index; s.Width = width; s.Height = height; s.Fps = fps; s.Failed = false; s.Reconnecting = false; s.StreamRequested = false; s.Count = 0; s.LastTicks = 0; }
        NotifyCamera(s, "open");
    }

    private void CameraClosed(string id)
    {
        if (!camStates.TryRemove(id, out var s)) return;
        s.WatchCts?.Cancel(); s.Next.TrySetResult(false);
        NotifyCamera(s, "closed");
    }

    /// <summary>Starts (or restarts) the backend stream with the engine's frame wrapper: statistics, buffer, waiters, then the user's routine.</summary>
    private void StartCameraStream(TxlCamState s)
    {
        lock (s.Lock) { s.StartedTicks = Stopwatch.GetTimestamp(); s.LastTicks = 0; }
        Camera.Start(s.Id, s.StartFps, frameName => OnCameraFrame(s, frameName));
        s.StreamRequested = true;
        NotifyCamera(s, "streaming");
    }

    private void OnCameraFrame(TxlCamState s, string frameName)
    {
        var now = Stopwatch.GetTimestamp();
        int slot = -1; int buffer;
        lock (s.Lock)
        {
            if (s.LastTicks != 0)
            {
                var seconds = (now - s.LastTicks) / (double)Stopwatch.Frequency;
                if (seconds > 0) s.FpsAverage = s.FpsAverage <= 0 ? 1.0 / seconds : s.FpsAverage * 0.9 + 0.1 / seconds;
            }
            s.LastTicks = now; s.Count++;
            buffer = s.BufferSize;
            if (buffer > 0) slot = (int)(s.BufferWrites % buffer);
        }
        if (slot >= 0)
        {
            try { Vision.Execute("cvCopy", new[] { frameName, BufferName(s.Id, slot) }); lock (s.Lock) s.BufferWrites++; } catch { /* the buffer must never stop the stream */ }
        }
        var previous = Interlocked.Exchange(ref s.Next, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.TrySetResult(true);
        s.UserTrigger?.Invoke(frameName);
    }

    private static string BufferName(string id, int slot) => id + "_buf" + slot.ToString(CultureInfo.InvariantCulture);

    private string CameraStatusNow(TxlCamState s)
    {
        if (s.Failed) return "failed";
        if (s.Reconnecting) return "reconnecting";
        var backend = Camera.Status(s.Id);
        if (backend == "streaming" && s.StreamRequested)
        {
            long last; long started; lock (s.Lock) { last = s.LastTicks; started = s.StartedTicks; }
            var reference = last != 0 ? last : started;
            if (reference != 0 && (Stopwatch.GetTimestamp() - reference) * 1000.0 / Stopwatch.Frequency > s.StaleMs) return "lost";
        }
        return backend;
    }

    private void NotifyCamera(TxlCamState s, string status)
    {
        string previous;
        lock (s.Lock) { if (s.LastStatus == status) return; previous = s.LastStatus; s.LastStatus = status; }
        if (s.StatusRoutine is { } routine) FireEvent("cam:" + s.Id, routine, new[] { s.Id, status, previous });
    }

    private void EnsureCameraWatch(TxlCamState s)
    {
        lock (s.Lock)
        {
            if (s.Watch is { IsCompleted: false }) return;
            s.WatchCts = CancellationTokenSource.CreateLinkedTokenSource(appCts.Token);
            var token = s.WatchCts.Token;
            s.Watch = Task.Run(() => WatchCameraAsync(s, token));
        }
    }

    private async Task WatchCameraAsync(TxlCamState s, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(Math.Max(10, CameraWatchMs), ct).ConfigureAwait(false);
                string status;
                try { status = CameraStatusNow(s); } catch { continue; }
                NotifyCamera(s, status);
                if (s.Auto && !s.Reconnecting && !s.Failed && s.Index >= 0 && (status == "error" || status == "lost")) await ReconnectCameraAsync(s, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { ReportError("camera " + s.Id, e); }
    }

    private async Task ReconnectCameraAsync(TxlCamState s, CancellationToken ct)
    {
        s.Reconnecting = true;
        NotifyCamera(s, "reconnecting");
        var tries = 0;
        while (!ct.IsCancellationRequested)
        {
            if (!s.Auto) { s.Reconnecting = false; return; }
            tries++;
            try
            {
                try { Camera.Stop(s.Id); } catch { /* may already be stopped */ }
                Camera.Close(s.Id);
                Camera.Open(s.Id, s.Index, s.Width, s.Height, s.Fps);
                if (ct.IsCancellationRequested || !camStates.TryGetValue(s.Id, out var current) || current != s)
                {
                    try { Camera.Close(s.Id); } catch { /* closed meanwhile */ }
                    return;
                }
                if (s.StreamRequested) StartCameraStream(s);
                s.Reconnecting = false;
                lock (s.Lock) { s.StartedTicks = Stopwatch.GetTimestamp(); s.LastTicks = 0; }
                NotifyCamera(s, s.StreamRequested ? "streaming" : "open");
                return;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (s.MaxTries > 0 && tries >= s.MaxTries) { s.Reconnecting = false; s.Failed = true; NotifyCamera(s, "failed"); return; }
                await Task.Delay(s.IntervalMs, ct).ConfigureAwait(false);
            }
        }
    }

    // ----- camera actions ----------------------------------------------------------------------------------------

    /// <summary>camInfo = id,outWidth[,outHeight[,outFps]] — the values the camera really uses.</summary>
    private void CameraInfo(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera"); cameraUsed = true;
        for (var i = 1; i <= 3 && i < args.Count; i++) Out(args, i, Camera.GetProperty(id, i == 1 ? "width" : i == 2 ? "height" : "fps"));
    }

    /// <summary>camProp = id,property,outValue</summary>
    private void CameraProp(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera");
        var property = host.ResolveValue(Arg(args, 1)).Trim().ToLowerInvariant();
        if (!CameraProperties.Contains(property)) throw new InvalidOperationException($"Unknown camera property '{property}'. Use: {string.Join(", ", CameraProperties.OrderBy(p => p))}.");
        cameraUsed = true;
        Out(args, 2, Camera.GetProperty(id, property));
    }

    /// <summary>camMode = id,width,height[,fps[,okState]] — changes resolution and FPS of an open camera and reports whether the camera accepted it exactly.</summary>
    private void CameraMode(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera");
        var width = IntArg(args, 1, "camera width", 16, 7680); var height = IntArg(args, 2, "camera height", 16, 4320);
        var fps = OptionalIntArg(args, 3, "camera fps", 0, 1, 240);
        cameraUsed = true;
        var ok = Camera.SetMode(id, width, height, fps);
        if (camStates.TryGetValue(id, out var s)) lock (s.Lock) { s.Width = width; s.Height = height; if (fps > 0) s.Fps = fps; }
        OutText(args, 4, ok ? "true" : "false");
    }

    /// <summary>camAuto = id,on|off[,intervalMs[,maxTries[,staleMs]]] — reconnect automatically when the camera fails or stops delivering frames.</summary>
    private void CameraAuto(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera"); var s = OpenCamState(id);
        var on = ParseOnOff(host.ResolveValue(Arg(args, 1)), "camAuto");
        var interval = OptionalIntArg(args, 2, "reconnect interval", s.IntervalMs, 50, 600_000);
        var maxTries = OptionalIntArg(args, 3, "maximum tries", s.MaxTries, 0, 10_000);
        var stale = OptionalIntArg(args, 4, "stale time", s.StaleMs, 100, 600_000);
        (s.Auto, s.IntervalMs, s.MaxTries, s.StaleMs) = (on, interval, maxTries, stale);
        s.Failed = false;
        if (on) EnsureCameraWatch(s);
    }

    private static bool ParseOnOff(string text, string what) => text.Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "1" or "yes" => true,
        "off" or "false" or "0" or "no" => false,
        _ => throw new InvalidOperationException($"{what} needs on or off.")
    };

    /// <summary>camOnStatus = id,routine — the routine receives (camera, status, previous). Status: open, streaming, lost, reconnecting, failed, error, closed.</summary>
    private void CameraOnStatus(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera"); var s = OpenCamState(id);
        s.StatusRoutine = CheckEventRoutine(Arg(args, 1), 3, "camOnStatus");
        EnsureCameraWatch(s);
    }

    /// <summary>Accepts `routine` or `routine()` and checks that it takes at most `maxParameters` parameters.</summary>
    private string CheckEventRoutine(string text, int maxParameters, string action)
    {
        var name = host.ResolveValue(text).Trim();
        if (name.EndsWith("()", StringComparison.Ordinal)) name = name[..^2].Trim();
        if (!routines.TryGetValue(name, out var routine)) throw new InvalidOperationException($"{action} needs the name of an async routine, but '{name}' is not one.");
        if (routine.Parameters.Count > maxParameters) throw new InvalidOperationException($"Routine '{name}' takes {routine.Parameters.Count} parameters but {action} can pass at most {maxParameters}.");
        return routine.Name;
    }

    /// <summary>Runs an event routine in order per source, on a background task. Parameters beyond what the routine declares are dropped.</summary>
    private void FireEvent(string source, string routineName, string[] values)
    {
        if (appCts.IsCancellationRequested || !routines.TryGetValue(routineName, out var routine)) return;
        var arguments = values.Take(routine.Parameters.Count).ToList();
        lock (eventChains)
        {
            var previous = eventChains.TryGetValue(source, out var p) ? p : Task.CompletedTask;
            eventChains[source] = previous.ContinueWith(async _ =>
            {
                try { await CallRoutineAsync(routineName, arguments, appCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception e) { ReportError("event " + routineName, e); }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    /// <summary>camFrameInfo = id,outCount[,outTimestampMs[,outFps[,outAgeMs]]] — frame number, time of the newest frame (see `clock`), measured FPS, and its age.</summary>
    private void CameraFrameInfo(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera");
        if (!camStates.TryGetValue(id, out var s)) throw new InvalidOperationException($"Camera '{id}' is not open.");
        long count, last; double fps;
        lock (s.Lock) { count = s.Count; last = s.LastTicks; fps = s.FpsAverage; }
        Out(args, 1, count);
        Out(args, 2, last == 0 ? -1 : (last - ClockOrigin) * 1000.0 / Stopwatch.Frequency);
        Out(args, 3, fps);
        Out(args, 4, last == 0 ? -1 : (Stopwatch.GetTimestamp() - last) * 1000.0 / Stopwatch.Frequency);
    }

    /// <summary>camBuffer = id,count — keeps the newest `count` frames (0 turns it off). Read them with camFrame.</summary>
    private void CameraBuffer(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera"); var s = OpenCamState(id);
        var count = IntArg(args, 1, "buffer size", 0, 16);
        if (id.Length > 40) throw new InvalidOperationException("The camera name is too long for camBuffer (at most 40 characters).");
        lock (s.Lock) { s.BufferSize = count; s.BufferWrites = 0; }
    }

    /// <summary>camFrame = id,age,frame — copies the frame that is `age` frames old (0 = newest) from the buffer.</summary>
    private void CameraFrame(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera");
        if (!camStates.TryGetValue(id, out var s)) throw new InvalidOperationException($"Camera '{id}' is not open.");
        var age = IntArg(args, 1, "frame age", 0, 15);
        var frame = TxlFrames.CheckName(host.ResolveValue(Arg(args, 2)));
        long count; int size; lock (s.Lock) { count = s.BufferWrites; size = s.BufferSize; }
        if (size == 0) throw new InvalidOperationException($"Camera '{id}' has no frame buffer. Turn it on with camBuffer = {id},5.");
        if (age >= size || age >= count) throw new InvalidOperationException($"Frame {age} is not in the buffer yet ({Math.Min(count, size)} frame(s) available).");
        Vision.Execute("cvCopy", new[] { BufferName(id, (int)((count - 1 - age) % size)), frame });
    }

    /// <summary>camWait = id[,timeoutMs[,okState]] — waits until the next frame arrives (for loops in a worker thread).</summary>
    private async Task CameraWaitAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var id = DeviceId(args, 0, "camera");
        if (!camStates.TryGetValue(id, out var s)) throw new InvalidOperationException($"Camera '{id}' is not open.");
        var timeout = OptionalIntArg(args, 1, "wait timeout", 5000, 1, 3_600_000);
        var next = s.Next.Task;
        var ok = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try { ok = await next.WaitAsync(limit.Token).ConfigureAwait(true); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        OutText(args, 2, ok ? "true" : "false");
    }

    // ----- timing and dedicated threads ----------------------------------------------------------------------------

    /// <summary>Sleeps for a number of milliseconds with sub-millisecond accuracy: a normal wait for most of it, then a short spin for the rest.</summary>
    private static async Task DelayPreciseAsync(double milliseconds, CancellationToken ct)
    {
        var target = Stopwatch.GetTimestamp() + (long)(milliseconds * Stopwatch.Frequency / 1000.0);
        var coarse = milliseconds - 20;
        if (coarse >= 1) await Task.Delay((int)coarse, ct).ConfigureAwait(false);
        SpinUntil(target, ct);
    }

    private static void SpinUntil(long targetTicks, CancellationToken ct)
    {
        var spinner = new SpinWait();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = targetTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            if (remaining * 1000.0 / Stopwatch.Frequency > 1.5) Thread.Sleep(0); else spinner.SpinOnce(-1);
        }
    }

    /// <summary>workerThread = name,intervalMs,routine(args)[,priority] — runs the routine on its own OS thread. intervalMs 0 runs it once; otherwise it repeats on a drift-free clock (late runs are skipped, never queued).</summary>
    private void StartWorkerThread(IReadOnlyList<string> args)
    {
        var name = host.ResolveValue(Arg(args, 0)).Trim();
        var interval = DoubleArg(args, 1, "workerThread interval", 0, 86_400_000);
        if (interval is > 0 and < 1) throw new InvalidOperationException("workerThread interval must be 0 (run once) or at least 1 millisecond.");
        if (!TxlArgs.TryParseCall(Arg(args, 2), out var routine, out var callArgs)) throw new InvalidOperationException("workerThread needs: workerThread = name,intervalMs,routine(args).");
        if (!routines.ContainsKey(routine)) throw new InvalidOperationException($"Unknown async routine '{routine}'.");
        var priority = (args.Count > 3 ? host.ResolveValue(args[3]).Trim().ToLowerInvariant() : "normal") switch
        {
            "normal" or "" => ThreadPriority.Normal, "high" => ThreadPriority.AboveNormal, "low" => ThreadPriority.BelowNormal,
            _ => throw new InvalidOperationException("workerThread priority must be low, normal or high.")
        };
        var resolved = callArgs.Select(host.ResolveValue).ToList();
        var worker = NewWorker(name);
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Attach(done.Task);
        FinishWorker(worker);
        var thread = new Thread(() =>
        {
            CurrentWorker.Value = worker;
            var token = worker.Cts.Token;
            var period = (long)(interval * Stopwatch.Frequency / 1000.0);
            var next = Stopwatch.GetTimestamp();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try { CallRoutineAsync(routine, resolved, token).GetAwaiter().GetResult(); }
                    catch (Exception e) when (TxlEngine.Unwrap(e) is OperationCanceledException) { break; }
                    catch (Exception e) when (period > 0) { ReportError("worker " + name, TxlEngine.Unwrap(e)); }
                    if (period == 0) break;
                    next += period;
                    var now = Stopwatch.GetTimestamp();
                    if (next <= now) { next = now; continue; }
                    var wait = (next - now) * 1000.0 / Stopwatch.Frequency;
                    if (wait > 20 && token.WaitHandle.WaitOne((int)(wait - 15))) break;
                    try { SpinUntil(next, token); } catch (OperationCanceledException) { break; }
                }
                done.TrySetResult(null);
            }
            catch (Exception e) { done.TrySetException(TxlEngine.Unwrap(e)); }
        }) { IsBackground = true, Name = "txl-" + name, Priority = priority };
        thread.Start();
    }
}
