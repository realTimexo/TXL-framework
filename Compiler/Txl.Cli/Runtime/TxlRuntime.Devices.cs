#nullable enable
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace TxlRuntime;

// Device actions: webcam (cam*), OpenCV frame processing (cv*), native keyboard input (kb*) and vJoy (vjoy*).
// This file is portable .NET: it parses and validates arguments and talks to small backend interfaces.
// The Windows backends (OpenCvSharp, SendInput, vJoyInterface.dll) live in RuntimeWindows/ and are only compiled into generated apps.

public interface ITxlCameraBackend
{
    /// <summary>Indexes of cameras that can be opened.</summary>
    IReadOnlyList<int> ListCameras();
    void Open(string id, int index, int width, int height, int fps);
    /// <summary>Starts continuous capture. Every new frame is stored under the camera id, then onFrame(id) is called.</summary>
    void Start(string id, int fps, Action<string>? onFrame);
    void Stop(string id);
    /// <summary>Grabs one frame into the named frame.</summary>
    Task ReadAsync(string id, string frame, CancellationToken ct);
    void SetProperty(string id, string property, double value);
    double GetProperty(string id, string property);
    bool SetMode(string id, int width, int height, int fps);
    /// <summary>closed, open, streaming or error.</summary>
    string Status(string id);
    void Close(string id);
    void CloseAll();
}

public interface ITxlVisionBackend
{
    /// <summary>Runs one cv* operation. Arguments are already resolved; paths are real file paths. Returns one value per output slot in TxlDeviceOps.Vision.</summary>
    IReadOnlyList<string> Execute(string op, IReadOnlyList<string> args);
    /// <summary>A private copy of a frame as raw pixels (BGR or gray).</summary>
    TxlImage GetImage(string frame);
    /// <summary>Stores raw pixels as a frame and updates any frame element showing it.</summary>
    void PutImage(string frame, TxlImage image);
}

public interface ITxlKeyboardBackend
{
    void Key(int virtualKey, bool down);
    void Text(string text);
    bool IsDown(int virtualKey);
}

public enum TxlJoyAxis { X = 0x30, Y = 0x31, Z = 0x32, Rx = 0x33, Ry = 0x34, Rz = 0x35, Slider1 = 0x36, Slider2 = 0x37, Wheel = 0x38 }

public interface ITxlJoystickBackend
{
    bool Enabled { get; }
    /// <summary>own, free, busy, missing, unknown.</summary>
    string Status(int device);
    void Acquire(int device);
    void Release(int device);
    /// <summary>fraction is 0..1 across the axis range (0.5 = centre).</summary>
    void Axis(int device, TxlJoyAxis axis, double fraction);
    void Button(int device, int button, bool down);
    /// <summary>centidegrees 0..35999 (0 = up, 9000 = right) or -1 for centre.</summary>
    void Pov(int device, int pov, int centidegrees);
    void Reset(int device);
}

public interface ITxlDeviceHost : ITxlHost
{
    ITxlCameraBackend? CameraBackend { get; }
    ITxlVisionBackend? VisionBackend { get; }
    ITxlKeyboardBackend? KeyboardBackend { get; }
    ITxlJoystickBackend? JoystickBackend { get; }
    /// <summary>Resolves a project asset or app-data path. Writes always go to the app data folder.</summary>
    string ResolveDevicePath(string path, bool forWrite);
}

/// <summary>Argument shapes of the cv* operations. Out lists the argument positions that receive a result (state/variable names).</summary>
public static class TxlDeviceOps
{
    public sealed record Spec(int Min, int Max, int[] Out);
    private static readonly int[] None = Array.Empty<int>();

    public static readonly IReadOnlyDictionary<string, Spec> Vision = new Dictionary<string, Spec>(StringComparer.OrdinalIgnoreCase)
    {
        ["cvLoad"] = new(2, 2, None),            // frame,path
        ["cvSave"] = new(2, 2, None),            // frame,path
        ["cvCopy"] = new(2, 2, None),            // src,dst
        ["cvFree"] = new(1, 1, None),            // frame | all
        ["cvInfo"] = new(2, 4, new[] { 1, 2, 3 }),   // frame,outWidth[,outHeight[,outChannels]]
        ["cvGray"] = new(2, 2, None),            // src,dst
        ["cvBlur"] = new(2, 3, None),            // src,dst[,kernel]
        ["cvCanny"] = new(2, 4, None),           // src,dst[,low,high]
        ["cvThreshold"] = new(2, 4, None),       // src,dst[,value[,type]]
        ["cvResize"] = new(4, 4, None),          // src,dst,width,height
        ["cvFlip"] = new(2, 3, None),            // src,dst[,horizontal|vertical|both]
        ["cvRotate"] = new(3, 3, None),          // src,dst,90|180|270
        ["cvCrop"] = new(6, 6, None),            // src,dst,x,y,width,height
        ["cvInRange"] = new(8, 8, None),         // src,dst,h1,s1,v1,h2,s2,v2
        ["cvMorph"] = new(4, 5, None),           // src,dst,erode|dilate|open|close,kernel[,iterations]
        ["cvAdjust"] = new(4, 4, None),          // src,dst,contrast,brightness
        ["cvAbsDiff"] = new(3, 3, None),         // a,b,dst
        ["cvEqualize"] = new(2, 2, None),        // src,dst
        ["cvCountNonZero"] = new(2, 2, new[] { 1 }), // frame,out
        ["cvCentroid"] = new(3, 4, new[] { 1, 2, 3 }), // frame,outX,outY[,outArea]
        ["cvLargest"] = new(3, 6, new[] { 1, 2, 3, 4, 5 }), // frame,outX,outY[,outArea[,outWidth[,outHeight]]]
        ["cvMean"] = new(2, 4, new[] { 1, 2, 3 }),   // frame,outRed[,outGreen[,outBlue]]
        ["cvMotion"] = new(3, 3, new[] { 2 }),   // previous,current,outPercent
        ["cvDetect"] = new(3, 6, new[] { 1 }),   // frame,outList,cascadeFile[,scale[,neighbors[,minSize]]]
        ["cvRect"] = new(5, 7, None),            // frame,x,y,width,height[,color[,thickness]]
        ["cvCircle"] = new(4, 6, None),          // frame,x,y,radius[,color[,thickness]]
        ["cvLine"] = new(5, 7, None),            // frame,x1,y1,x2,y2[,color[,thickness]]
        ["cvText"] = new(4, 6, None),            // frame,text,x,y[,color[,scale]]
    };

    /// <summary>Image analysis that runs in portable C# (pixels, HSV, flood fill, integral images, moments, blobs, contours).</summary>
    public static readonly IReadOnlyDictionary<string, Spec> Image = new Dictionary<string, Spec>(StringComparer.OrdinalIgnoreCase)
    {
        ["cvPixel"] = new(4, 6, new[] { 3, 4, 5 }),          // frame,x,y,outRed[,outGreen[,outBlue]]
        ["cvPixelHsv"] = new(4, 6, new[] { 3, 4, 5 }),       // frame,x,y,outHue[,outSat[,outVal]]
        ["cvSetPixel"] = new(4, 4, None),                    // frame,x,y,color
        ["cvPixels"] = new(6, 6, new[] { 5 }),               // frame,x,y,width,height,outList   (#RRGGBB per pixel, max 64x64)
        ["cvAreaRgb"] = new(6, 8, new[] { 5, 6, 7 }),        // frame,x,y,w,h,outRed[,outGreen[,outBlue]]  (w=h=0: whole frame)
        ["cvAreaHsv"] = new(6, 8, new[] { 5, 6, 7 }),        // frame,x,y,w,h,outHue[,outSat[,outVal]]
        ["cvToHsv"] = new(2, 2, None),                       // src,dst
        ["cvFromHsv"] = new(2, 2, None),                     // src,dst
        ["cvColorMask"] = new(6, 8, None),                   // src,dst,hue,sat,val,hueTol[,satTol[,valTol]]
        ["cvAutoColor"] = new(8, 10, new[] { 5, 6, 7, 8, 9 }), // frame,x,y,w,h,outHue,outSat,outVal[,outTol[,outPercent]]
        ["cvFloodFill"] = new(6, 8, new[] { 5, 6, 7 }),      // frame,x,y,tolerance,maskFrame,outArea[,outX[,outY]]
        ["cvIntegral"] = new(2, 3, None),                    // frame,name[,channel]
        ["cvIntegralSum"] = new(6, 8, new[] { 5, 6, 7 }),    // name,x,y,w,h,outSum[,outPercent[,outMean]]
        ["cvMoments"] = new(4, 8, new[] { 1, 2, 3, 4, 5, 6, 7 }), // frame,outArea,outX,outY[,outAngle[,outMajor[,outMinor[,outRatio]]]]
        ["cvBlobs"] = new(2, 4, new[] { 1 }),                // frame,outList[,minArea[,maxCount]]
        ["cvContours"] = new(2, 4, new[] { 1 }),             // frame,outList[,minArea[,epsilon]]
    };

    public static readonly IReadOnlyList<string> Camera = new[] { "camList", "camOpen", "camStart", "camStop", "camRead", "camSet", "camStatus", "camClose", "camInfo", "camProp", "camMode", "camAuto", "camOnStatus", "camFrameInfo", "camBuffer", "camFrame", "camWait" };
    public static readonly IReadOnlyList<string> Timing = new[] { "clock", "delayPrecise", "workerThread" };
    public static readonly IReadOnlyList<string> Shift = new[] { "shiftNew", "shiftDelete", "shiftFeatures", "shiftSet", "shiftMapKey", "shiftMapButton", "shiftMapClear", "shiftTrain", "shiftTrainClear", "shiftSamples", "shiftRecord", "shiftFeed", "shiftLost", "shiftGear", "shiftStatus", "shiftOutput", "shiftReset", "shiftExport", "shiftImport", "shiftOnGear", "shiftOnStatus" };
    public static readonly IReadOnlyList<string> Keyboard = new[] { "kbPress", "kbDown", "kbUp", "kbCombo", "kbType", "kbReleaseAll", "kbIsDown" };
    public static readonly IReadOnlyList<string> Joystick = new[] { "vjoyEnabled", "vjoyStatus", "vjoyAcquire", "vjoyRelease", "vjoyAxis", "vjoyButton", "vjoyPress", "vjoyPov", "vjoyReset" };

    /// <summary>Every device operation name (used by KnownActions and the emitter).</summary>
    public static IEnumerable<string> AllNames => Camera.Concat(Vision.Keys).Concat(Image.Keys).Concat(Timing).Concat(Shift).Concat(Keyboard).Concat(Joystick);

    /// <summary>True when the source uses anything that needs the OpenCV/camera runtime.</summary>
    public static bool UsesVision(string source)
        => VisionPattern.IsMatch(source) || FrameElementPattern.IsMatch(source);

    private static readonly Regex VisionPattern = new(@"\b(" + string.Join("|", Camera.Concat(Vision.Keys).Concat(Image.Keys)) + @")\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FrameElementPattern = new(@"^\s*frame\s*(\([^)]*\))?\s*=", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>Compile-time argument count check. Returns null when fine.</summary>
    public static string? CheckArity(string name, int count)
    {
        var (min, max) = Arity(name);
        if (min < 0) return null;
        if (count < min || count > max) return min == max ? $"{name} takes {min} argument(s) but {count} given." : $"{name} takes {min} to {max} arguments but {count} given.";
        return null;
    }

    private static (int Min, int Max) Arity(string name)
    {
        if (Vision.TryGetValue(name, out var spec) || Image.TryGetValue(name, out spec)) return (spec.Min, spec.Max);
        return name.ToLowerInvariant() switch
        {
            "camlist" => (1, 1), "camopen" => (2, 5), "camstart" => (1, 3), "camstop" => (1, 1), "camread" => (1, 2),
            "camset" => (3, 3), "camstatus" => (2, 2), "camclose" => (1, 1),
            "caminfo" => (2, 4), "camprop" => (3, 3), "cammode" => (3, 5), "camauto" => (2, 5), "camonstatus" => (2, 2), "camframeinfo" => (2, 5), "cambuffer" => (2, 2), "camframe" => (3, 3), "camwait" => (1, 3),
            "clock" => (1, 1), "delayprecise" => (1, 1), "workerthread" => (3, 4),
            "shiftnew" => (1, 2), "shiftdelete" => (1, 1), "shiftfeatures" => (2, 9), "shiftset" => (3, 3), "shiftmapkey" => (3, 3), "shiftmapbutton" => (4, 4), "shiftmapclear" => (1, 2), "shifttrain" => (3, 10), "shifttrainclear" => (1, 2), "shiftsamples" => (3, 3), "shiftrecord" => (3, 5), "shiftfeed" => (2, 9), "shiftlost" => (1, 2), "shiftgear" => (2, 5), "shiftstatus" => (2, 2), "shiftoutput" => (2, 2), "shiftreset" => (1, 2), "shiftexport" => (2, 2), "shiftimport" => (2, 2), "shiftongear" => (2, 2), "shiftonstatus" => (2, 2),
            "kbpress" => (1, 2), "kbdown" => (1, 1), "kbup" => (1, 1), "kbcombo" => (1, 2), "kbtype" => (1, 2), "kbreleaseall" => (0, 0), "kbisdown" => (2, 2),
            "vjoyenabled" => (1, 1), "vjoystatus" => (2, 2), "vjoyacquire" => (1, 1), "vjoyrelease" => (1, 1), "vjoyaxis" => (3, 3),
            "vjoybutton" => (3, 3), "vjoypress" => (2, 3), "vjoypov" => (3, 3), "vjoyreset" => (1, 1),
            _ => (-1, -1)
        };
    }
}

/// <summary>Key names → Windows virtual-key codes.</summary>
public static class TxlKeys
{
    private static readonly Dictionary<string, int> Names = Build();

    private static Dictionary<string, int> Build()
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var c = 'a'; c <= 'z'; c++) d[c.ToString()] = char.ToUpperInvariant(c);
        for (var c = '0'; c <= '9'; c++) d[c.ToString()] = c;
        for (var i = 1; i <= 24; i++) d["f" + i] = 0x6F + i;
        for (var i = 0; i <= 9; i++) d["numpad" + i] = 0x60 + i;
        void Add(int vk, params string[] names) { foreach (var n in names) d[n] = vk; }
        Add(0x0D, "enter", "return"); Add(0x1B, "esc", "escape"); Add(0x09, "tab"); Add(0x20, "space"); Add(0x08, "backspace", "back");
        Add(0x2E, "delete", "del"); Add(0x2D, "insert", "ins"); Add(0x24, "home"); Add(0x23, "end");
        Add(0x21, "pageup", "pgup"); Add(0x22, "pagedown", "pgdn");
        Add(0x26, "up"); Add(0x28, "down"); Add(0x25, "left"); Add(0x27, "right");
        Add(0x10, "shift"); Add(0xA0, "lshift"); Add(0xA1, "rshift");
        Add(0x11, "ctrl", "control"); Add(0xA2, "lctrl", "lcontrol"); Add(0xA3, "rctrl", "rcontrol");
        Add(0x12, "alt"); Add(0xA4, "lalt"); Add(0xA5, "ralt", "altgr");
        Add(0x5B, "win", "lwin", "windows"); Add(0x5C, "rwin"); Add(0x5D, "menu", "apps");
        Add(0x14, "capslock", "caps"); Add(0x90, "numlock"); Add(0x91, "scrolllock"); Add(0x2C, "printscreen", "prtsc"); Add(0x13, "pause");
        Add(0x6A, "numpadmultiply"); Add(0x6B, "numpadadd"); Add(0x6D, "numpadsubtract"); Add(0x6E, "numpaddecimal"); Add(0x6F, "numpaddivide");
        Add(0xBD, "minus", "dash"); Add(0xBB, "equals", "equal"); Add(0xBC, "comma"); Add(0xBE, "period", "dot");
        Add(0xBF, "slash"); Add(0xDC, "backslash"); Add(0xBA, "semicolon"); Add(0xDE, "quote", "apostrophe");
        Add(0xC0, "backtick", "grave", "tilde"); Add(0xDB, "lbracket"); Add(0xDD, "rbracket");
        Add(0xAF, "volumeup"); Add(0xAE, "volumedown"); Add(0xAD, "volumemute", "mute");
        Add(0xB0, "medianext"); Add(0xB1, "mediaprev"); Add(0xB3, "mediaplaypause", "playpause"); Add(0xB2, "mediastop");
        return d;
    }

    /// <summary>Accepts a key name (a, enter, f5, numpad3, ...) or a raw code such as vk:0x41 / vk:65.</summary>
    public static bool TryParse(string name, out int virtualKey)
    {
        name = name.Trim();
        if (Names.TryGetValue(name, out virtualKey)) return true;
        if (name.StartsWith("vk:", StringComparison.OrdinalIgnoreCase))
        {
            var raw = name[3..].Trim();
            var ok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out virtualKey)
                : int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out virtualKey);
            if (ok && virtualKey is >= 1 and <= 254) return true;
        }
        virtualKey = 0;
        return false;
    }

    public static int Parse(string name)
        => TryParse(name, out var vk) ? vk : throw new InvalidOperationException($"Unknown key '{name}'. Use a letter, digit, f1-f24, enter, space, esc, tab, up/down/left/right, shift, ctrl, alt, win, numpad0-9, ... or vk:0x41.");

    /// <summary>Keys that need the extended-key flag when sent by scan code.</summary>
    public static bool IsExtended(int vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2C or 0x2D or 0x2E
        or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5;

    /// <summary>Media and volume keys have no scan code, so they are sent as virtual keys.</summary>
    public static bool IsMedia(int vk) => vk is >= 0xAD and <= 0xB3;
}

public static class TxlColors
{
    private static readonly Dictionary<string, (byte R, byte G, byte B)> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = (255, 0, 0), ["green"] = (0, 200, 0), ["blue"] = (0, 0, 255), ["yellow"] = (255, 255, 0), ["white"] = (255, 255, 255),
        ["black"] = (0, 0, 0), ["cyan"] = (0, 255, 255), ["magenta"] = (255, 0, 255), ["orange"] = (255, 165, 0), ["gray"] = (128, 128, 128), ["grey"] = (128, 128, 128)
    };

    /// <summary>Accepts #RGB, #RRGGBB or a basic colour name.</summary>
    public static bool TryParse(string text, out byte r, out byte g, out byte b)
    {
        text = text.Trim();
        if (Named.TryGetValue(text, out var c)) { (r, g, b) = c; return true; }
        if (text.StartsWith('#'))
        {
            var hex = text[1..];
            if (hex.Length == 3) hex = string.Concat(hex.Select(ch => new string(ch, 2)));
            if (hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            { r = (byte)(v >> 16); g = (byte)(v >> 8); b = (byte)v; return true; }
        }
        r = g = b = 0;
        return false;
    }
}

public static class TxlFrames
{
    public const int MaxFrames = 64;
    private static readonly Regex Valid = new(@"^[A-Za-z_][A-Za-z0-9_-]{0,47}$", RegexOptions.CultureInvariant);
    public static string CheckName(string name)
    {
        name = name.Trim();
        if (!Valid.IsMatch(name)) throw new InvalidOperationException($"'{name}' is not a valid frame name. Use letters, digits, _ or -, starting with a letter (max 48 characters).");
        return name;
    }
}

public sealed partial class TxlEngine
{
    private const int MaxCameras = 8;
    private static readonly Regex DeviceIdPattern = new(@"^[A-Za-z_][A-Za-z0-9_-]{0,47}$", RegexOptions.CultureInvariant);

    private readonly object deviceGate = new();
    private readonly HashSet<int> keysDown = new();
    private readonly HashSet<int> joysticksAcquired = new();
    private readonly Dictionary<(int Device, int Button), bool> joyButtons = new();
    private readonly HashSet<string> openCameras = new(StringComparer.OrdinalIgnoreCase);
    private bool cameraUsed, keyboardUsed, joystickUsed;

    private ITxlDeviceHost DeviceHost => host as ITxlDeviceHost ?? throw new InvalidOperationException("Device actions (camera, OpenCV, keyboard, vJoy) are not available in this app.");

    private ITxlCameraBackend Camera => DeviceHost.CameraBackend ?? throw new InvalidOperationException("Camera actions need Windows with the camera/OpenCV runtime. Rebuild the app with `txl --build` on Windows.");
    private ITxlVisionBackend Vision => DeviceHost.VisionBackend ?? throw new InvalidOperationException("OpenCV actions need Windows with the camera/OpenCV runtime. Rebuild the app with `txl --build` on Windows.");
    private ITxlKeyboardBackend Keyboard => DeviceHost.KeyboardBackend ?? throw new InvalidOperationException("Native keyboard input is only available on Windows.");
    private ITxlJoystickBackend Joystick => DeviceHost.JoystickBackend ?? throw new InvalidOperationException("vJoy is only available on Windows.");

    /// <summary>Handles cam*, cv*, kb* and vjoy* actions. Returns false when the operation is not a device operation.</summary>
    private async Task<bool> TryExecuteDeviceAsync(string op, IReadOnlyList<string> args, CancellationToken ct)
    {
        var lower = op.ToLowerInvariant();
        if (TxlDeviceOps.Vision.TryGetValue(op, out var spec)) { RunVision(op, spec, args); return true; }
        if (await TryExecuteVisionPlusAsync(op, args, ct).ConfigureAwait(true)) return true;
        switch (lower)
        {
            case "camlist": cameraUsed = true; SetOut(Arg(args, 0), string.Join(",", Camera.ListCameras())); return true;
            case "camopen": CameraOpen(args); return true;
            case "camstart": CameraStart(args); return true;
            case "camstop": { var id = DeviceId(args, 0, "camera"); Camera.Stop(id); if (camStates.TryGetValue(id, out var state)) { state.StreamRequested = false; NotifyCamera(state, "open"); } return true; }
            case "camread": await CameraReadAsync(args, ct).ConfigureAwait(true); return true;
            case "camset": CameraSet(args); return true;
            case "camstatus": cameraUsed = true; SetOut(Arg(args, 1), Camera.Status(DeviceId(args, 0, "camera"))); return true;
            case "camclose": { var id = DeviceId(args, 0, "camera"); Camera.Close(id); CameraClosed(id); lock (deviceGate) openCameras.Remove(id); return true; }

            case "kbpress": await KeyboardPressAsync(Arg(args, 0), HoldArg(args, 1, 30), ct).ConfigureAwait(true); return true;
            case "kbcombo": await KeyboardComboAsync(host.ResolveValue(Arg(args, 0)), HoldArg(args, 1, 30), ct).ConfigureAwait(true); return true;
            case "kbdown": KeyboardKey(KeyArg(args, 0), true); return true;
            case "kbup": KeyboardKey(KeyArg(args, 0), false); return true;
            case "kbtype": await KeyboardTypeAsync(args, ct).ConfigureAwait(true); return true;
            case "kbreleaseall": ReleaseAllKeys(); return true;
            case "kbisdown": keyboardUsed = true; SetOut(Arg(args, 1), Keyboard.IsDown(KeyArg(args, 0)) ? "true" : "false"); return true;

            case "vjoyenabled": joystickUsed = true; SetOut(Arg(args, 0), Joystick.Enabled ? "true" : "false"); return true;
            case "vjoystatus": joystickUsed = true; SetOut(Arg(args, 1), Joystick.Status(JoyDevice(args, 0))); return true;
            case "vjoyacquire": JoyAcquire(JoyDevice(args, 0)); return true;
            case "vjoyrelease": JoyRelease(JoyDevice(args, 0)); return true;
            case "vjoyaxis": JoyAxis(args); return true;
            case "vjoybutton": JoyButton(args); return true;
            case "vjoypress": await JoyPressAsync(args, ct).ConfigureAwait(true); return true;
            case "vjoypov": JoyPov(args); return true;
            case "vjoyreset": JoyReset(JoyDevice(args, 0)); return true;
        }
        return false;
    }

    // ----- helpers ---------------------------------------------------------------------------------------------

    private string DeviceId(IReadOnlyList<string> args, int index, string what)
    {
        var id = host.ResolveValue(Arg(args, index)).Trim();
        if (!DeviceIdPattern.IsMatch(id)) throw new InvalidOperationException($"A {what} name must start with a letter and use only letters, digits, _ or - (got '{id}').");
        return id;
    }

    private int HoldArg(IReadOnlyList<string> args, int index, int fallback) => OptionalIntArg(args, index, "hold time in milliseconds", fallback, 0, 60_000);

    private double DoubleArg(IReadOnlyList<string> args, int index, string label, double min, double max)
    {
        if (!double.TryParse(host.ResolveValue(Arg(args, index)).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || double.IsNaN(value) || value < min || value > max)
            throw new InvalidOperationException($"{label} must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
        return value;
    }

    // ----- camera ----------------------------------------------------------------------------------------------

    /// <summary>camOpen = id,index[,width,height[,fps]]</summary>
    private void CameraOpen(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera");
        var index = IntArg(args, 1, "camera index", 0, 31);
        var width = OptionalIntArg(args, 2, "camera width", 0, 16, 7680);
        var height = OptionalIntArg(args, 3, "camera height", 0, 16, 4320);
        if ((width == 0) != (height == 0)) throw new InvalidOperationException("camOpen needs both width and height, or neither.");
        var fps = OptionalIntArg(args, 4, "camera fps", 0, 1, 240);
        bool reserved;
        lock (deviceGate) // take the slot before the slow open
        {
            if (!openCameras.Contains(id) && openCameras.Count >= MaxCameras) throw new InvalidOperationException($"At most {MaxCameras} cameras can be open at once.");
            reserved = openCameras.Add(id);
        }
        cameraUsed = true;
        try { Camera.Open(id, index, width, height, fps); }
        catch { if (reserved) lock (deviceGate) openCameras.Remove(id); throw; }
        CameraOpened(id, index, width, height, fps);
    }

    /// <summary>camStart = id[,fps[,routine(args)]] — continuous capture into the frame named like the camera.</summary>
    private void CameraStart(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera");
        var fps = OptionalIntArg(args, 1, "camera fps", 30, 1, 240);
        Action<string>? onFrame = null;
        if (args.Count > 2 && args[2].Trim().Length > 0)
        {
            if (!TxlArgs.TryParseCall(args[2], out var routine, out var callArgs) || !routines.TryGetValue(routine, out var target))
                throw new InvalidOperationException($"camStart needs a call to an async routine as its third argument, but '{args[2]}' is not one.");
            if (callArgs.Count != target.Parameters.Count) throw new InvalidOperationException($"Routine '{routine}' expects {target.Parameters.Count} argument(s) but camStart passes {callArgs.Count}.");
            var resolved = callArgs.Select(host.ResolveValue).ToList();
            var busy = 0;
            onFrame = frameName =>
            {
                // Frames that arrive while the routine is still running are skipped, so slow processing never queues up.
                if (Interlocked.CompareExchange(ref busy, 1, 0) != 0 || appCts.IsCancellationRequested) return;
                _ = Task.Run(async () =>
                {
                    try { await CallRoutineAsync(routine, resolved, appCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { ReportError("camera " + id, e); }
                    finally { Volatile.Write(ref busy, 0); }
                });
            };
        }
        cameraUsed = true;
        var state = OpenCamState(id);
        var (oldFps, oldTrigger, oldTicks) = (state.StartFps, state.UserTrigger, state.LastTicks);
        state.StartFps = fps;
        state.UserTrigger = onFrame;
        try { StartCameraStream(state); }
        catch { state.StartFps = oldFps; state.UserTrigger = oldTrigger; lock (state.Lock) state.LastTicks = oldTicks; throw; }
    }

    /// <summary>camRead = id[,frame]</summary>
    private async Task CameraReadAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var id = DeviceId(args, 0, "camera");
        var frame = args.Count > 1 && args[1].Trim().Length > 0 ? TxlFrames.CheckName(host.ResolveValue(args[1])) : id;
        cameraUsed = true;
        await Camera.ReadAsync(id, frame, ct).ConfigureAwait(true);
    }

    private static readonly HashSet<string> CameraProperties = new(StringComparer.OrdinalIgnoreCase)
    { "width", "height", "fps", "brightness", "contrast", "saturation", "exposure", "gain", "focus", "autofocus", "autoexposure" };

    /// <summary>camSet = id,property,value</summary>
    private void CameraSet(IReadOnlyList<string> args)
    {
        var id = DeviceId(args, 0, "camera");
        var property = host.ResolveValue(Arg(args, 1)).Trim().ToLowerInvariant();
        if (!CameraProperties.Contains(property)) throw new InvalidOperationException($"Unknown camera property '{property}'. Use: {string.Join(", ", CameraProperties.OrderBy(p => p))}.");
        var raw = host.ResolveValue(Arg(args, 2)).Trim();
        double value;
        if (raw.Equals("on", StringComparison.OrdinalIgnoreCase) || raw.Equals("true", StringComparison.OrdinalIgnoreCase)) value = 1;
        else if (raw.Equals("off", StringComparison.OrdinalIgnoreCase) || raw.Equals("false", StringComparison.OrdinalIgnoreCase)) value = 0;
        else if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || double.IsNaN(value) || double.IsInfinity(value)) throw new InvalidOperationException("camSet value must be a number, on or off.");
        cameraUsed = true;
        Camera.SetProperty(id, property, value);
    }

    // ----- OpenCV ----------------------------------------------------------------------------------------------

    private void RunVision(string op, TxlDeviceOps.Spec spec, IReadOnlyList<string> args)
    {
        if (args.Count < spec.Min || args.Count > spec.Max) throw new InvalidOperationException(TxlDeviceOps.CheckArity(op, args.Count) ?? $"Wrong number of arguments for {op}.");
        var resolved = new string[args.Count];
        for (var i = 0; i < args.Count; i++) resolved[i] = spec.Out.Contains(i) ? args[i] : host.ResolveValue(args[i]);
        var lower = op.ToLowerInvariant();
        // Files: images and cascades come from the project assets or app data; saved images always go to app data.
        if (lower is "cvload") resolved[1] = DeviceHost.ResolveDevicePath(resolved[1], false);
        else if (lower is "cvsave") resolved[1] = DeviceHost.ResolveDevicePath(resolved[1], true);
        else if (lower is "cvdetect") resolved[2] = DeviceHost.ResolveDevicePath(resolved[2], false);
        if (lower is "cvfree" && resolved.Length > 0)
        {
            if (resolved[0].Trim().Equals("all", StringComparison.OrdinalIgnoreCase)) FreeAllIntegrals(); else FreeIntegral(resolved[0]);
        }
        var results = Vision.Execute(op, resolved);
        for (var slot = 0; slot < spec.Out.Length; slot++)
            if (spec.Out[slot] < args.Count && slot < results.Count) SetOut(args[spec.Out[slot]], results[slot]);
    }

    // ----- keyboard --------------------------------------------------------------------------------------------

    private int KeyArg(IReadOnlyList<string> args, int index) => TxlKeys.Parse(host.ResolveValue(Arg(args, index)));

    private void KeyboardKey(int vk, bool down)
    {
        keyboardUsed = true;
        Keyboard.Key(vk, down);
        lock (deviceGate) { if (down) keysDown.Add(vk); else keysDown.Remove(vk); }
    }

    private async Task KeyboardPressAsync(string keyName, int hold, CancellationToken ct)
    {
        var vk = TxlKeys.Parse(host.ResolveValue(keyName));
        KeyboardKey(vk, true);
        try { if (hold > 0) await Task.Delay(hold, ct).ConfigureAwait(true); }
        finally { KeyboardKey(vk, false); }
    }

    /// <summary>kbCombo = ctrl+shift+s[,holdMs] — presses the keys in order, holds, releases in reverse order.</summary>
    private async Task KeyboardComboAsync(string combo, int hold, CancellationToken ct)
    {
        var parts = combo.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(p => p.Length == 0)) throw new InvalidOperationException("kbCombo needs keys joined with +, for example ctrl+shift+s. Use the name 'equals' or 'minus' for those keys.");
        if (parts.Length > 8) throw new InvalidOperationException("kbCombo can press at most 8 keys at once.");
        var keys = parts.Select(TxlKeys.Parse).ToList();
        var pressed = new List<int>();
        try
        {
            foreach (var vk in keys) { KeyboardKey(vk, true); pressed.Add(vk); }
            if (hold > 0) await Task.Delay(hold, ct).ConfigureAwait(true);
        }
        finally
        {
            for (var i = pressed.Count - 1; i >= 0; i--) KeyboardKey(pressed[i], false);
        }
    }

    /// <summary>kbType = text[,delayMsPerCharacter]</summary>
    private async Task KeyboardTypeAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var text = host.ResolveValue(Arg(args, 0));
        if (text.Length > 10_000) throw new InvalidOperationException("kbType can type at most 10,000 characters at once.");
        var delay = OptionalIntArg(args, 1, "kbType delay", 0, 0, 5_000);
        keyboardUsed = true;
        if (delay == 0) { Keyboard.Text(text); return; }
        foreach (var ch in text)
        {
            ct.ThrowIfCancellationRequested();
            Keyboard.Text(ch.ToString());
            await Task.Delay(delay, ct).ConfigureAwait(true);
        }
    }

    private void ReleaseAllKeys()
    {
        int[] pressed;
        lock (deviceGate) pressed = keysDown.ToArray();
        if (pressed.Length == 0 || !keyboardUsed) return;
        var keyboard = DeviceHost.KeyboardBackend;
        if (keyboard is null) return;
        foreach (var vk in pressed)
        {
            // A key stays tracked until Windows accepted the release, so it can be retried.
            try { keyboard.Key(vk, false); lock (deviceGate) keysDown.Remove(vk); } catch { /* try the other keys */ }
        }
    }

    // ----- vJoy ------------------------------------------------------------------------------------------------

    private int JoyDevice(IReadOnlyList<string> args, int index) => IntArg(args, index, "vJoy device number", 1, 16);

    private void JoyAcquire(int device)
    {
        joystickUsed = true;
        lock (deviceGate) { if (joysticksAcquired.Contains(device)) return; }
        Joystick.Acquire(device);
        lock (deviceGate) joysticksAcquired.Add(device);
    }

    private void JoyRelease(int device)
    {
        joystickUsed = true;
        lock (deviceGate) { if (!joysticksAcquired.Remove(device)) return; }
        try { Joystick.Reset(device); } catch { /* best effort */ }
        Joystick.Release(device);
        lock (deviceGate) foreach (var key in joyButtons.Keys.Where(k => k.Device == device).ToList()) joyButtons.Remove(key);
    }

    private static readonly Dictionary<string, TxlJoyAxis> JoyAxes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["x"] = TxlJoyAxis.X, ["y"] = TxlJoyAxis.Y, ["z"] = TxlJoyAxis.Z, ["rx"] = TxlJoyAxis.Rx, ["ry"] = TxlJoyAxis.Ry, ["rz"] = TxlJoyAxis.Rz,
        ["slider1"] = TxlJoyAxis.Slider1, ["sl0"] = TxlJoyAxis.Slider1, ["slider"] = TxlJoyAxis.Slider1, ["slider2"] = TxlJoyAxis.Slider2, ["sl1"] = TxlJoyAxis.Slider2,
        ["wheel"] = TxlJoyAxis.Wheel, ["whl"] = TxlJoyAxis.Wheel
    };

    /// <summary>vjoyAxis = device,axis,percent — percent is 0..100 (50 = centre).</summary>
    private void JoyAxis(IReadOnlyList<string> args)
    {
        var device = JoyDevice(args, 0);
        var axisName = host.ResolveValue(Arg(args, 1)).Trim();
        if (!JoyAxes.TryGetValue(axisName, out var axis)) throw new InvalidOperationException($"Unknown vJoy axis '{axisName}'. Use x, y, z, rx, ry, rz, slider1, slider2 or wheel.");
        var percent = DoubleArg(args, 2, "vjoyAxis percent", 0, 100);
        JoyAcquire(device);
        Joystick.Axis(device, axis, percent / 100.0);
    }

    private int JoyButtonNumber(IReadOnlyList<string> args, int index) => IntArg(args, index, "vJoy button number", 1, 128);

    /// <summary>vjoyButton = device,button,down|up|toggle (also true/false/1/0/on/off)</summary>
    private void JoyButton(IReadOnlyList<string> args)
    {
        var device = JoyDevice(args, 0);
        var button = JoyButtonNumber(args, 1);
        var state = host.ResolveValue(Arg(args, 2)).Trim().ToLowerInvariant();
        bool down;
        switch (state)
        {
            case "down": case "true": case "1": case "on": case "press": down = true; break;
            case "up": case "false": case "0": case "off": case "release": down = false; break;
            case "toggle": lock (deviceGate) down = !(joyButtons.TryGetValue((device, button), out var current) && current); break;
            default: throw new InvalidOperationException("vjoyButton state must be down, up or toggle.");
        }
        JoyAcquire(device);
        Joystick.Button(device, button, down);
        lock (deviceGate) joyButtons[(device, button)] = down;
    }

    /// <summary>vjoyPress = device,button[,holdMs]</summary>
    private async Task JoyPressAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var device = JoyDevice(args, 0);
        var button = JoyButtonNumber(args, 1);
        var hold = HoldArg(args, 2, 50);
        JoyAcquire(device);
        Joystick.Button(device, button, true);
        lock (deviceGate) joyButtons[(device, button)] = true;
        try { if (hold > 0) await Task.Delay(hold, ct).ConfigureAwait(true); }
        finally
        {
            Joystick.Button(device, button, false);
            lock (deviceGate) joyButtons[(device, button)] = false;
        }
    }

    /// <summary>Parses up/right/down/left, diagonals, center, or degrees (0-359.99) into centidegrees (-1 = centre).</summary>
    public static int ParsePovDirection(string text)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "up": case "north": case "n": return 0;
            case "upright": case "northeast": case "ne": return 4500;
            case "right": case "east": case "e": return 9000;
            case "downright": case "southeast": case "se": return 13500;
            case "down": case "south": case "s": return 18000;
            case "downleft": case "southwest": case "sw": return 22500;
            case "left": case "west": case "w": return 27000;
            case "upleft": case "northwest": case "nw": return 31500;
            case "center": case "centre": case "neutral": case "none": return -1;
        }
        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees) && degrees >= 0 && degrees < 360)
            return (int)Math.Round(degrees * 100) % 36000;
        throw new InvalidOperationException("vjoyPov direction must be up, right, down, left, a diagonal such as upright, center, or degrees from 0 to 359.99.");
    }

    /// <summary>vjoyPov = device,pov(1-4),direction</summary>
    private void JoyPov(IReadOnlyList<string> args)
    {
        var device = JoyDevice(args, 0);
        var pov = IntArg(args, 1, "vJoy POV hat number", 1, 4);
        var direction = ParsePovDirection(host.ResolveValue(Arg(args, 2)));
        JoyAcquire(device);
        Joystick.Pov(device, pov, direction);
    }

    private void JoyReset(int device)
    {
        JoyAcquire(device);
        Joystick.Reset(device);
        lock (deviceGate) foreach (var key in joyButtons.Keys.Where(k => k.Device == device).ToList()) joyButtons.Remove(key);
    }

    /// <summary>Releases everything this engine pressed or acquired so no key or button stays stuck when the app closes.</summary>
    private void DisposeDevices()
    {
        if (host is not ITxlDeviceHost devices) return;
        if (keyboardUsed) ReleaseAllKeys();
        if (joystickUsed && devices.JoystickBackend is { } joystick)
        {
            int[] acquired;
            lock (deviceGate) { acquired = joysticksAcquired.ToArray(); joysticksAcquired.Clear(); }
            foreach (var device in acquired)
            {
                try { joystick.Reset(device); } catch { /* best effort */ }
                try { joystick.Release(device); } catch { /* best effort */ }
            }
        }
        if (cameraUsed && devices.CameraBackend is { } camera) { try { camera.CloseAll(); } catch { /* best effort */ } }
    }
}
