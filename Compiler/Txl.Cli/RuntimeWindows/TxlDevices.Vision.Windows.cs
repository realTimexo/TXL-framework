#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;

namespace TxlRuntime;

// Webcam capture and OpenCV processing (OpenCvSharp4). Copied next to Runtime.cs only when the project uses cam*/cv*/frame.
// Frames live in a named store; cam* writes into it, cv* reads and writes it, and `frame = name` elements display it.

public sealed class TxlVision : ITxlCameraBackend, ITxlVisionBackend
{
    public static TxlVision Instance { get; } = new();

    private sealed class Camera
    {
        public VideoCapture Capture = null!;
        public readonly object Lock = new();
        public readonly object Publish = new();
        public CancellationTokenSource? Cts;
        public Task? Loop;
        public volatile string State = "open";
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Mat> frames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Camera> cameras = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CascadeClassifier> cascades = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised (on a background thread) whenever a frame is replaced.</summary>
    public event Action<string>? FrameUpdated;

    // ----- frame store -----------------------------------------------------------------------------------------

    private void Put(string name, Mat mat)
    {
        name = TxlFrames.CheckName(name);
        lock (gate)
        {
            if (!frames.ContainsKey(name) && frames.Count >= TxlFrames.MaxFrames) { mat.Dispose(); throw new InvalidOperationException($"At most {TxlFrames.MaxFrames} frames can exist at once. Free some with cvFree."); }
            if (frames.TryGetValue(name, out var old)) old.Dispose();
            frames[name] = mat;
        }
        FrameUpdated?.Invoke(name);
    }

    /// <summary>Returns a private copy of a frame; the caller disposes it.</summary>
    private Mat Take(string name)
    {
        name = TxlFrames.CheckName(name);
        lock (gate)
        {
            if (!frames.TryGetValue(name, out var mat) || mat.Empty()) throw new InvalidOperationException($"Frame '{name}' is empty. Capture it with camRead/camStart or load it with cvLoad first.");
            return mat.Clone();
        }
    }

    /// <summary>The frame as a WPF bitmap for the `frame` element (null while it is empty).</summary>
    public BitmapSource? ToBitmap(string name)
    {
        Mat? copy = null;
        lock (gate) { if (frames.TryGetValue(name.Trim(), out var mat) && !mat.Empty()) copy = mat.Clone(); }
        if (copy is null) return null;
        using (copy)
        {
            var bitmap = BitmapSourceConverter.ToBitmapSource(copy);
            bitmap.Freeze();
            return bitmap;
        }
    }

    // ----- camera ----------------------------------------------------------------------------------------------

    public IReadOnlyList<int> ListCameras()
    {
        // Probes camera indexes 0-7. A camera that this app already has open cannot be probed again and is not listed.
        var found = new List<int>();
        for (var index = 0; index < 8; index++)
        {
            using var probe = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
            if (probe.IsOpened()) found.Add(index);
        }
        return found;
    }

    private Camera Get(string id)
    {
        lock (gate) { if (cameras.TryGetValue(id, out var camera)) return camera; }
        throw new InvalidOperationException($"Camera '{id}' is not open. Open it first with camOpen = {id},0.");
    }

    public void Open(string id, int index, int width, int height, int fps)
    {
        lock (gate) { if (cameras.ContainsKey(id)) throw new InvalidOperationException($"A camera named '{id}' is already open."); }
        var capture = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
        if (!capture.IsOpened()) { capture.Dispose(); capture = new VideoCapture(index, VideoCaptureAPIs.MSMF); }
        if (!capture.IsOpened()) { capture.Dispose(); throw new InvalidOperationException($"Camera {index} could not be opened. Is it connected, not used by another app, and allowed in Windows privacy settings (Camera access for desktop apps)?"); }
        if (width >= 1280) capture.Set(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
        if (width > 0 && height > 0) { capture.Set(VideoCaptureProperties.FrameWidth, width); capture.Set(VideoCaptureProperties.FrameHeight, height); }
        if (fps > 0) capture.Set(VideoCaptureProperties.Fps, fps);
        lock (gate)
        {
            if (cameras.ContainsKey(id)) { capture.Dispose(); throw new InvalidOperationException($"A camera named '{id}' is already open."); }
            cameras[id] = new Camera { Capture = capture };
        }
    }

    public void Start(string id, int fps, Action<string>? onFrame)
    {
        var camera = Get(id);
        lock (camera.Lock)
        {
            if (camera.Loop is { IsCompleted: false }) throw new InvalidOperationException($"Camera '{id}' is already streaming. Stop it first with camStop = {id}.");
            camera.Cts = new CancellationTokenSource();
            var token = camera.Cts.Token;
            var period = TimeSpan.FromMilliseconds(1000.0 / fps);
            camera.State = "streaming";
            camera.Loop = Task.Run(async () =>
            {
                var failures = 0;
                var clock = Stopwatch.StartNew();
                while (!token.IsCancellationRequested)
                {
                    var started = clock.Elapsed;
                    var mat = new Mat();
                    bool ok;
                    try { lock (camera.Lock) ok = camera.Capture.IsOpened() && camera.Capture.Read(mat); }
                    catch { ok = false; }
                    if (!ok || mat.Empty())
                    {
                        mat.Dispose();
                        if (++failures > 100) { camera.State = "error"; return; }
                        try { await Task.Delay(20, token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                        continue;
                    }
                    failures = 0;
                    try { lock (camera.Publish) { if (token.IsCancellationRequested) { mat.Dispose(); return; } Put(id, mat); onFrame?.Invoke(id); } } catch { /* a closed camera or a full frame store must not kill the loop */ }
                    var wait = period - (clock.Elapsed - started);
                    if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, token).ConfigureAwait(false); } catch (OperationCanceledException) { return; } }
                }
            });
        }
    }

    private static void StopLoop(Camera camera)
    {
        CancellationTokenSource? cts; Task? loop;
        lock (camera.Lock) { cts = camera.Cts; loop = camera.Loop; camera.Cts = null; }
        cts?.Cancel();
        lock (camera.Publish) { } // after this, the old loop cannot publish any more frames
        try { loop?.Wait(2000); } catch { /* cancelled */ }
        if (camera.State != "error") camera.State = "open";
        cts?.Dispose();
    }

    public void Stop(string id) => StopLoop(Get(id));

    public Task ReadAsync(string id, string frame, CancellationToken ct)
    {
        var camera = Get(id);
        return Task.Run(() =>
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var mat = new Mat();
                bool ok;
                lock (camera.Lock) ok = camera.Capture.Read(mat);
                if (ok && !mat.Empty()) { Put(frame, mat); return; }
                mat.Dispose();
                Thread.Sleep(30);
            }
            throw new InvalidOperationException($"Camera '{id}' did not deliver a frame.");
        }, ct);
    }

    private static VideoCaptureProperties Prop(string property) => property.ToLowerInvariant() switch
    {
        "width" => VideoCaptureProperties.FrameWidth, "height" => VideoCaptureProperties.FrameHeight, "fps" => VideoCaptureProperties.Fps,
        "brightness" => VideoCaptureProperties.Brightness, "contrast" => VideoCaptureProperties.Contrast, "saturation" => VideoCaptureProperties.Saturation,
        "exposure" => VideoCaptureProperties.Exposure, "gain" => VideoCaptureProperties.Gain, "focus" => VideoCaptureProperties.Focus,
        "autofocus" => VideoCaptureProperties.AutoFocus, "autoexposure" => VideoCaptureProperties.AutoExposure,
        _ => throw new InvalidOperationException($"Unknown camera property '{property}'.")
    };

    public void SetProperty(string id, string property, double value)
    {
        var camera = Get(id);
        var which = Prop(property);
        // DirectShow auto-exposure uses 0.75 for "on" and 0.25 for "off".
        if (which == VideoCaptureProperties.AutoExposure) value = value >= 0.5 ? 0.75 : 0.25;
        bool ok;
        lock (camera.Lock) ok = camera.Capture.Set(which, value);
        if (!ok) throw new InvalidOperationException($"Camera '{id}' does not support changing {property}.");
    }

    public double GetProperty(string id, string property)
    {
        var camera = Get(id); var which = Prop(property);
        lock (camera.Lock) return camera.Capture.Get(which);
    }

    /// <summary>Sets resolution and FPS and checks what the camera really uses. HD modes try MJPG first (USB 2 cameras only reach 30 FPS at 720p+ with it), then YUY2.</summary>
    private static bool Apply(VideoCapture capture, int width, int height, int fps)
    {
        var codecs = width >= 1280 ? new[] { "MJPG", "YUY2" } : new[] { "", "MJPG" };
        foreach (var codec in codecs)
        {
            if (codec.Length == 4) capture.Set(VideoCaptureProperties.FourCC, VideoWriter.FourCC(codec[0], codec[1], codec[2], codec[3]));
            capture.Set(VideoCaptureProperties.FrameWidth, width); capture.Set(VideoCaptureProperties.FrameHeight, height);
            if (fps > 0) capture.Set(VideoCaptureProperties.Fps, fps);
            using (var flush = new Mat()) { capture.Read(flush); capture.Read(flush); } // drop frames still in the old mode
            var okSize = Math.Abs(capture.Get(VideoCaptureProperties.FrameWidth) - width) < 1 && Math.Abs(capture.Get(VideoCaptureProperties.FrameHeight) - height) < 1;
            var okFps = fps <= 0 || Math.Abs(capture.Get(VideoCaptureProperties.Fps) - fps) <= 1.5;
            if (okSize && okFps) return true;
        }
        return false;
    }

    public bool SetMode(string id, int width, int height, int fps)
    {
        var camera = Get(id);
        lock (camera.Lock) return Apply(camera.Capture, width, height, fps);
    }

    public TxlImage GetImage(string frame)
    {
        using var taken = Take(frame);
        using var converted = taken.Channels() == 4 ? ToBgr(taken) : taken.Clone();
        var image = new TxlImage(converted.Width, converted.Height, converted.Channels() == 1 ? 1 : 3);
        using var continuous = converted.Clone();
        Marshal.Copy(continuous.Data, image.Data, 0, image.Data.Length);
        return image;
    }

    public void PutImage(string frame, TxlImage image)
    {
        var mat = new Mat(image.Height, image.Width, image.Channels == 1 ? MatType.CV_8UC1 : MatType.CV_8UC3);
        Marshal.Copy(image.Data, 0, mat.Data, image.Data.Length);
        Put(frame, mat);
    }


    public string Status(string id)
    {
        lock (gate) { if (!cameras.TryGetValue(id, out var camera)) return "closed"; return camera.State; }
    }

    public void Close(string id)
    {
        Camera? camera;
        lock (gate) { cameras.Remove(id, out camera); }
        if (camera is null) return;
        StopLoop(camera);
        lock (camera.Lock) camera.Capture.Dispose();
    }

    public void CloseAll()
    {
        string[] ids;
        lock (gate) ids = cameras.Keys.ToArray();
        foreach (var id in ids) { try { Close(id); } catch { /* best effort */ } }
        lock (gate)
        {
            foreach (var mat in frames.Values) mat.Dispose();
            frames.Clear();
            foreach (var cascade in cascades.Values) cascade.Dispose();
            cascades.Clear();
        }
    }

    // ----- OpenCV operations -----------------------------------------------------------------------------------

    private static readonly string[] NoResult = Array.Empty<string>();

    private static double Num(IReadOnlyList<string> a, int i, string label, double min, double max, double? fallback = null)
    {
        if (i >= a.Count || a[i].Trim().Length == 0)
            return fallback ?? throw new InvalidOperationException($"{label} is required.");
        if (!double.TryParse(a[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || double.IsNaN(v) || v < min || v > max)
            throw new InvalidOperationException($"{label} must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
        return v;
    }

    private static int Int(IReadOnlyList<string> a, int i, string label, int min, int max, int? fallback = null) => (int)Math.Round(Num(a, i, label, min, max, fallback));

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static Mat Gray(Mat src)
    {
        var gray = new Mat();
        switch (src.Channels())
        {
            case 1: src.CopyTo(gray); break;
            case 4: Cv2.CvtColor(src, gray, ColorConversionCodes.BGRA2GRAY); break;
            default: Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY); break;
        }
        return gray;
    }

    private static Scalar Color(IReadOnlyList<string> a, int i)
    {
        if (i >= a.Count || a[i].Trim().Length == 0) return new Scalar(0, 255, 0);
        if (!TxlColors.TryParse(a[i], out var r, out var g, out var b)) throw new InvalidOperationException($"'{a[i]}' is not a colour. Use #RRGGBB or a name such as red, green, blue, yellow, white.");
        return new Scalar(b, g, r);
    }

    private static int Odd(IReadOnlyList<string> a, int i, string label, int fallback)
    {
        var k = Int(a, i, label, 1, 99, fallback);
        if (k % 2 == 0) throw new InvalidOperationException($"{label} must be an odd number (1, 3, 5, ...).");
        return k;
    }

    public IReadOnlyList<string> Execute(string op, IReadOnlyList<string> a)
    {
        switch (op.ToLowerInvariant())
        {
            case "cvload":
            {
                if (!File.Exists(a[1])) throw new FileNotFoundException("Image file does not exist.", a[1]);
                var mat = Cv2.ImRead(a[1], ImreadModes.Color);
                if (mat.Empty()) { mat.Dispose(); throw new InvalidOperationException("OpenCV could not read that image file."); }
                Put(a[0], mat); return NoResult;
            }
            case "cvsave":
            {
                using var src = Take(a[0]);
                Directory.CreateDirectory(Path.GetDirectoryName(a[1])!);
                if (!Cv2.ImWrite(a[1], src)) throw new InvalidOperationException("OpenCV could not write the image. Use a .png, .jpg or .bmp file name.");
                return NoResult;
            }
            case "cvcopy": Put(a[1], Take(a[0])); return NoResult;
            case "cvfree":
            {
                if (a[0].Trim().Equals("all", StringComparison.OrdinalIgnoreCase)) { lock (gate) { foreach (var m in frames.Values) m.Dispose(); frames.Clear(); } return NoResult; }
                var name = TxlFrames.CheckName(a[0]);
                lock (gate) { if (frames.Remove(name, out var m)) m.Dispose(); }
                return NoResult;
            }
            case "cvinfo": { using var src = Take(a[0]); return new[] { src.Width.ToString(CultureInfo.InvariantCulture), src.Height.ToString(CultureInfo.InvariantCulture), src.Channels().ToString(CultureInfo.InvariantCulture) }; }
            case "cvgray": { using var src = Take(a[0]); Put(a[1], Gray(src)); return NoResult; }
            case "cvblur":
            {
                var k = Odd(a, 2, "cvBlur kernel size", 5);
                using var src = Take(a[0]); var dst = new Mat();
                Cv2.GaussianBlur(src, dst, new Size(k, k), 0); Put(a[1], dst); return NoResult;
            }
            case "cvcanny":
            {
                var low = Num(a, 2, "cvCanny low threshold", 0, 1000, 100); var high = Num(a, 3, "cvCanny high threshold", 0, 1000, 200);
                using var src = Take(a[0]); using var gray = Gray(src); var dst = new Mat();
                Cv2.Canny(gray, dst, low, high); Put(a[1], dst); return NoResult;
            }
            case "cvthreshold":
            {
                var type = a.Count > 3 && a[3].Trim().Length > 0 ? a[3].Trim().ToLowerInvariant() : "binary";
                var value = Num(a, 2, "cvThreshold value", 0, 255, 127);
                using var src = Take(a[0]); using var gray = Gray(src); var dst = new Mat();
                var mode = type switch
                {
                    "binary" => ThresholdTypes.Binary, "binaryinv" => ThresholdTypes.BinaryInv, "trunc" => ThresholdTypes.Trunc,
                    "tozero" => ThresholdTypes.Tozero, "otsu" => ThresholdTypes.Binary | ThresholdTypes.Otsu,
                    _ => throw new InvalidOperationException("cvThreshold type must be binary, binaryinv, trunc, tozero or otsu.")
                };
                Cv2.Threshold(gray, dst, value, 255, mode); Put(a[1], dst); return NoResult;
            }
            case "cvresize":
            {
                var w = Int(a, 2, "cvResize width", 1, 16384); var h = Int(a, 3, "cvResize height", 1, 16384);
                if ((long)w * h > 64_000_000) throw new InvalidOperationException("cvResize target is larger than 64 megapixels.");
                using var src = Take(a[0]); var dst = new Mat();
                Cv2.Resize(src, dst, new Size(w, h)); Put(a[1], dst); return NoResult;
            }
            case "cvflip":
            {
                var how = a.Count > 2 && a[2].Trim().Length > 0 ? a[2].Trim().ToLowerInvariant() : "horizontal";
                var mode = how switch { "horizontal" => FlipMode.Y, "vertical" => FlipMode.X, "both" => FlipMode.XY, _ => throw new InvalidOperationException("cvFlip direction must be horizontal, vertical or both.") };
                using var src = Take(a[0]); var dst = new Mat();
                Cv2.Flip(src, dst, mode); Put(a[1], dst); return NoResult;
            }
            case "cvrotate":
            {
                var degrees = Int(a, 2, "cvRotate degrees", 0, 360);
                var flag = degrees switch { 90 => RotateFlags.Rotate90Clockwise, 180 => RotateFlags.Rotate180, 270 => RotateFlags.Rotate90Counterclockwise, _ => throw new InvalidOperationException("cvRotate degrees must be 90, 180 or 270.") };
                using var src = Take(a[0]); var dst = new Mat();
                Cv2.Rotate(src, dst, flag); Put(a[1], dst); return NoResult;
            }
            case "cvcrop":
            {
                var x = Int(a, 2, "cvCrop x", 0, 16384); var y = Int(a, 3, "cvCrop y", 0, 16384);
                var w = Int(a, 4, "cvCrop width", 1, 16384); var h = Int(a, 5, "cvCrop height", 1, 16384);
                using var src = Take(a[0]);
                if (x + w > src.Width || y + h > src.Height) throw new InvalidOperationException($"cvCrop area {x},{y} {w}x{h} is outside the {src.Width}x{src.Height} frame.");
                using var view = new Mat(src, new Rect(x, y, w, h)); Put(a[1], view.Clone()); return NoResult;
            }
            case "cvinrange":
            {
                var lo = new Scalar(Num(a, 2, "hue min", 0, 179), Num(a, 3, "saturation min", 0, 255), Num(a, 4, "value min", 0, 255));
                var hi = new Scalar(Num(a, 5, "hue max", 0, 179), Num(a, 6, "saturation max", 0, 255), Num(a, 7, "value max", 0, 255));
                using var src = Take(a[0]); using var bgr = src.Channels() == 3 ? src.Clone() : ToBgr(src); using var hsv = new Mat(); var dst = new Mat();
                Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
                if (lo.Val0 <= hi.Val0) Cv2.InRange(hsv, lo, hi, dst);
                else
                {
                    // Hue wraps around (for example red: 170..10), so combine the two halves.
                    using var low = new Mat(); using var high = new Mat();
                    Cv2.InRange(hsv, new Scalar(0, lo.Val1, lo.Val2), hi, low);
                    Cv2.InRange(hsv, lo, new Scalar(179, hi.Val1, hi.Val2), high);
                    Cv2.BitwiseOr(low, high, dst);
                }
                Put(a[1], dst); return NoResult;
            }
            case "cvmorph":
            {
                var kind = a[2].Trim().ToLowerInvariant();
                var k = Odd(a, 3, "cvMorph kernel size", 3); var iterations = Int(a, 4, "cvMorph iterations", 1, 20, 1);
                var type = kind switch { "erode" => MorphTypes.Erode, "dilate" => MorphTypes.Dilate, "open" => MorphTypes.Open, "close" => MorphTypes.Close, _ => throw new InvalidOperationException("cvMorph operation must be erode, dilate, open or close.") };
                using var src = Take(a[0]); using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(k, k)); var dst = new Mat();
                Cv2.MorphologyEx(src, dst, type, kernel, iterations: iterations); Put(a[1], dst); return NoResult;
            }
            case "cvadjust":
            {
                var contrast = Num(a, 2, "cvAdjust contrast", 0, 10); var brightness = Num(a, 3, "cvAdjust brightness", -255, 255);
                using var src = Take(a[0]); var dst = new Mat();
                src.ConvertTo(dst, -1, contrast, brightness); Put(a[1], dst); return NoResult;
            }
            case "cvabsdiff":
            {
                using var first = Take(a[0]); using var second = Take(a[1]); using var fit = SameSize(second, first); var dst = new Mat();
                Cv2.Absdiff(first, fit, dst); Put(a[2], dst); return NoResult;
            }
            case "cvequalize": { using var src = Take(a[0]); using var gray = Gray(src); var dst = new Mat(); Cv2.EqualizeHist(gray, dst); Put(a[1], dst); return NoResult; }
            case "cvcountnonzero": { using var src = Take(a[0]); using var gray = Gray(src); return new[] { Cv2.CountNonZero(gray).ToString(CultureInfo.InvariantCulture) }; }
            case "cvcentroid":
            {
                using var src = Take(a[0]); using var gray = Gray(src);
                var m = Cv2.Moments(gray, true);
                if (m.M00 <= 0) return new[] { "-1", "-1", "0" };
                return new[] { Fmt(m.M10 / m.M00), Fmt(m.M01 / m.M00), Fmt(m.M00) };
            }
            case "cvlargest":
            {
                using var src = Take(a[0]); using var gray = Gray(src); using var bin = new Mat();
                Cv2.Threshold(gray, bin, 0, 255, ThresholdTypes.Binary);
                Cv2.FindContours(bin, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                Point[]? best = null; var bestArea = 0.0;
                foreach (var contour in contours) { var area = Cv2.ContourArea(contour); if (area > bestArea) { bestArea = area; best = contour; } }
                if (best is null) return new[] { "-1", "-1", "0", "0", "0" };
                var box = Cv2.BoundingRect(best);
                return new[] { Fmt(box.X + box.Width / 2.0), Fmt(box.Y + box.Height / 2.0), Fmt(bestArea), box.Width.ToString(CultureInfo.InvariantCulture), box.Height.ToString(CultureInfo.InvariantCulture) };
            }
            case "cvmean":
            {
                using var src = Take(a[0]); using var bgr = src.Channels() == 3 ? src.Clone() : ToBgr(src);
                var mean = Cv2.Mean(bgr);
                return new[] { Fmt(mean.Val2), Fmt(mean.Val1), Fmt(mean.Val0) };
            }
            case "cvmotion":
            {
                using var previous = Take(a[0]); using var current = Take(a[1]); using var fit = SameSize(current, previous);
                using var diff = new Mat(); using var bin = new Mat();
                Cv2.Absdiff(previous, fit, diff); using var g = Gray(diff);
                Cv2.Threshold(g, bin, 25, 255, ThresholdTypes.Binary);
                var percent = 100.0 * Cv2.CountNonZero(bin) / Math.Max(1, bin.Width * bin.Height);
                return new[] { Fmt(percent) };
            }
            case "cvdetect":
            {
                var scale = Num(a, 3, "cvDetect scale", 1.01, 2, 1.1); var neighbors = Int(a, 4, "cvDetect neighbors", 0, 50, 4); var minSize = Int(a, 5, "cvDetect min size", 0, 4096, 30);
                if (!File.Exists(a[2])) throw new FileNotFoundException("Cascade file does not exist. Add the haarcascade .xml to your project assets.", a[2]);
                CascadeClassifier cascade;
                lock (gate)
                {
                    if (!cascades.TryGetValue(a[2], out cascade!)) { cascade = new CascadeClassifier(a[2]); if (cascade.Empty()) { cascade.Dispose(); throw new InvalidOperationException("The cascade file could not be loaded."); } cascades[a[2]] = cascade; }
                }
                using var src = Take(a[0]); using var gray = Gray(src);
                Rect[] hits;
                lock (cascade) hits = cascade.DetectMultiScale(gray, scale, neighbors, HaarDetectionTypes.ScaleImage, new Size(minSize, minSize));
                var items = hits.Select(r => $"\"{r.X},{r.Y},{r.Width},{r.Height}\"");
                return new[] { "[" + string.Join(",", items) + "]" };
            }
            case "cvrect":
            {
                var x = Int(a, 1, "x", -100000, 100000); var y = Int(a, 2, "y", -100000, 100000); var w = Int(a, 3, "width", 0, 100000); var h = Int(a, 4, "height", 0, 100000);
                var thickness = Int(a, 6, "thickness", -1, 100, 2);
                using var src = Take(a[0]); Cv2.Rectangle(src, new Rect(x, y, w, h), Color(a, 5), thickness); Put(a[0], src.Clone()); return NoResult;
            }
            case "cvcircle":
            {
                var x = Int(a, 1, "x", -100000, 100000); var y = Int(a, 2, "y", -100000, 100000); var r = Int(a, 3, "radius", 0, 100000);
                var thickness = Int(a, 5, "thickness", -1, 100, 2);
                using var src = Take(a[0]); Cv2.Circle(src, new Point(x, y), r, Color(a, 4), thickness); Put(a[0], src.Clone()); return NoResult;
            }
            case "cvline":
            {
                var x1 = Int(a, 1, "x1", -100000, 100000); var y1 = Int(a, 2, "y1", -100000, 100000); var x2 = Int(a, 3, "x2", -100000, 100000); var y2 = Int(a, 4, "y2", -100000, 100000);
                var thickness = Int(a, 6, "thickness", 1, 100, 2);
                using var src = Take(a[0]); Cv2.Line(src, new Point(x1, y1), new Point(x2, y2), Color(a, 5), thickness); Put(a[0], src.Clone()); return NoResult;
            }
            case "cvtext":
            {
                var x = Int(a, 2, "x", -100000, 100000); var y = Int(a, 3, "y", -100000, 100000); var scale = Num(a, 5, "text scale", 0.1, 20, 1);
                using var src = Take(a[0]);
                Cv2.PutText(src, a[1], new Point(x, y), HersheyFonts.HersheySimplex, scale, Color(a, 4), Math.Max(1, (int)Math.Round(scale * 2)));
                Put(a[0], src.Clone()); return NoResult;
            }
        }
        throw new InvalidOperationException($"Unknown OpenCV action '{op}'.");
    }

    private static Mat ToBgr(Mat src)
    {
        var bgr = new Mat();
        Cv2.CvtColor(src, bgr, src.Channels() == 4 ? ColorConversionCodes.BGRA2BGR : ColorConversionCodes.GRAY2BGR);
        return bgr;
    }

    /// <summary>Returns `other` resized to the size and channel count of `reference` (a copy; the caller disposes it).</summary>
    private static Mat SameSize(Mat other, Mat reference)
    {
        var result = other.Clone();
        if (result.Channels() != reference.Channels())
        {
            var converted = new Mat();
            if (reference.Channels() == 1) { using var gray = Gray(result); gray.CopyTo(converted); }
            else { using var bgr = ToBgr(result); bgr.CopyTo(converted); }
            result.Dispose(); result = converted;
        }
        if (result.Width != reference.Width || result.Height != reference.Height)
        {
            var resized = new Mat();
            Cv2.Resize(result, resized, new Size(reference.Width, reference.Height));
            result.Dispose(); result = resized;
        }
        return result;
    }
}
