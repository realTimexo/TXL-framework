#nullable enable
using System.Runtime.InteropServices;
using System.IO;

namespace TxlRuntime;

// Windows backends for native keyboard input (SendInput) and vJoy (vJoyInterface.dll).
// Copied next to Runtime.cs in generated apps. Not compiled into the txl CLI.

/// <summary>Sends real keyboard input with SendInput: it reaches any focused app, like a physical keyboard.</summary>
public sealed class TxlWinKeyboard : ITxlKeyboardBackend
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventExtended = 0x0001, KeyEventKeyUp = 0x0002, KeyEventUnicode = 0x0004, KeyEventScanCode = 0x0008;
    private const int VkReturn = 0x0D, VkTab = 0x09;

    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct HardwareInput { public uint uMsg; public ushort wParamL, wParamH; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput mi; [FieldOffset(0)] public KeyboardInput ki; [FieldOffset(0)] public HardwareInput hi; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    private readonly object gate = new();

    public void Key(int virtualKey, bool down)
    {
        ushort scan = TxlKeys.IsMedia(virtualKey) ? (ushort)0 : (ushort)MapVirtualKeyW((uint)virtualKey, 0);
        uint flags = down ? 0u : KeyEventKeyUp;
        var input = new Input { type = InputKeyboard };
        if (scan != 0)
        {
            // Scan codes are what games and DirectInput apps read; Windows still translates them to the right virtual key for normal apps.
            flags |= KeyEventScanCode;
            if (TxlKeys.IsExtended(virtualKey)) flags |= KeyEventExtended;
            input.u.ki = new KeyboardInput { wVk = 0, wScan = scan, dwFlags = flags };
        }
        else
        {
            if (TxlKeys.IsExtended(virtualKey)) flags |= KeyEventExtended;
            input.u.ki = new KeyboardInput { wVk = (ushort)virtualKey, wScan = 0, dwFlags = flags };
        }
        Send(new[] { input });
    }

    public void Text(string text)
    {
        var list = new List<Input>();
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n') { Key(VkReturn, true); Key(VkReturn, false); continue; }
            if (ch == '\t') { Key(VkTab, true); Key(VkTab, false); continue; }
            list.Add(Unicode(ch, false));
            list.Add(Unicode(ch, true));
        }
        if (list.Count > 0) Send(list.ToArray());
    }

    public bool IsDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private static Input Unicode(char ch, bool up) => new()
    {
        type = InputKeyboard,
        u = new InputUnion { ki = new KeyboardInput { wVk = 0, wScan = ch, dwFlags = KeyEventUnicode | (up ? KeyEventKeyUp : 0u) } }
    };

    private void Send(Input[] inputs)
    {
        lock (gate)
        {
            var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
            if (sent != inputs.Length)
            {
                var error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(error == 5
                    ? "Windows blocked the keyboard input (access denied). The focused window may be running as administrator; run this app as administrator too."
                    : $"Windows accepted {sent} of {inputs.Length} keyboard events (error {error}). Input can be blocked by the secure desktop or a higher-privilege window.");
            }
        }
    }
}

/// <summary>vJoy virtual joystick through vJoyInterface.dll (install vJoy from https://github.com/njz3/vJoy and configure a device).</summary>
public sealed class TxlWinJoystick : ITxlJoystickBackend
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnBool();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnUint(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FnVoidUint(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetAxis(int value, uint id, uint axis);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetBtn(int value, uint id, byte button);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetDiscPov(int value, uint id, byte pov);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetContPov(uint value, uint id, byte pov);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnAxisExist(uint id, uint axis);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnAxisMax(uint id, uint axis, out int max);

    private readonly object gate = new();
    private nint library;
    private string? loadError;
    private FnBool? vJoyEnabled; private FnUint? getStatus, acquire, reset, getButtons, getContPovs, getDiscPovs; private FnVoidUint? relinquish;
    private FnSetAxis? setAxis; private FnSetBtn? setBtn; private FnSetDiscPov? setDiscPov; private FnSetContPov? setContPov; private FnAxisExist? axisExist; private FnAxisMax? axisMax;
    private readonly Dictionary<(int, uint), int> axisMaxCache = new();

    private static IEnumerable<string> Candidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "vJoyInterface.dll");
        foreach (var variable in new[] { "ProgramW6432", "ProgramFiles", "ProgramFiles(x86)" })
        {
            var root = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(root)) continue;
            yield return Path.Combine(root, "vJoy", "x64", "vJoyInterface.dll");
            yield return Path.Combine(root, "vJoy", "vJoyInterface.dll");
        }
    }

    private T Fn<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    private void Load()
    {
        lock (gate)
        {
            if (library != 0) return;
            if (loadError is not null) throw new InvalidOperationException(loadError);
            nint handle = 0;
            foreach (var path in Candidates()) if (File.Exists(path) && NativeLibrary.TryLoad(path, out handle)) break;
            if (handle == 0 && !NativeLibrary.TryLoad("vJoyInterface.dll", out handle))
            {
                loadError = "vJoy is not installed (vJoyInterface.dll was not found). Install vJoy, then add a device in 'Configure vJoy'.";
                throw new InvalidOperationException(loadError);
            }
            try
            {
                library = handle;
                vJoyEnabled = Fn<FnBool>("vJoyEnabled"); getStatus = Fn<FnUint>("GetVJDStatus"); acquire = Fn<FnUint>("AcquireVJD"); relinquish = Fn<FnVoidUint>("RelinquishVJD");
                reset = Fn<FnUint>("ResetVJD"); setAxis = Fn<FnSetAxis>("SetAxis"); setBtn = Fn<FnSetBtn>("SetBtn"); setDiscPov = Fn<FnSetDiscPov>("SetDiscPov"); setContPov = Fn<FnSetContPov>("SetContPov");
                getButtons = Fn<FnUint>("GetVJDButtonNumber"); getContPovs = Fn<FnUint>("GetVJDContPovNumber"); getDiscPovs = Fn<FnUint>("GetVJDDiscPovNumber");
                axisExist = Fn<FnAxisExist>("GetVJDAxisExist"); axisMax = Fn<FnAxisMax>("GetVJDAxisMax");
            }
            catch (Exception e)
            {
                library = 0;
                loadError = "vJoyInterface.dll was found but is not usable: " + e.Message;
                throw new InvalidOperationException(loadError);
            }
        }
    }

    public bool Enabled
    {
        get { try { Load(); return vJoyEnabled!() != 0; } catch (InvalidOperationException) { return false; } }
    }

    private void RequireDriver()
    {
        Load();
        if (vJoyEnabled!() == 0) throw new InvalidOperationException("The vJoy driver is not enabled. Install vJoy and check that it shows up in 'Configure vJoy'.");
    }

    public string Status(int device)
    {
        try { RequireDriver(); } catch (InvalidOperationException) { return "unavailable"; }
        return getStatus!((uint)device) switch { 0 => "own", 1 => "free", 2 => "busy", 3 => "missing", _ => "unknown" };
    }

    public void Acquire(int device)
    {
        RequireDriver();
        var status = getStatus!((uint)device);
        if (status == 2) throw new InvalidOperationException($"vJoy device {device} is already used by another program.");
        if (status == 3) throw new InvalidOperationException($"vJoy device {device} does not exist. Add it in 'Configure vJoy'.");
        if (status != 0 && status != 1) throw new InvalidOperationException($"vJoy device {device} is in an unknown state.");
        if (status == 1 && acquire!((uint)device) == 0) throw new InvalidOperationException($"vJoy device {device} could not be acquired.");
        reset!((uint)device);
    }

    public void Release(int device)
    {
        if (library == 0) return;
        relinquish!((uint)device);
    }

    private int AxisMax(int device, TxlJoyAxis axis)
    {
        lock (gate)
        {
            if (axisMaxCache.TryGetValue((device, (uint)axis), out var cached)) return cached;
            if (axisExist!((uint)device, (uint)axis) == 0) throw new InvalidOperationException($"vJoy device {device} has no {axis} axis. Enable it in 'Configure vJoy'.");
            var max = axisMax!((uint)device, (uint)axis, out var value) != 0 && value > 0 ? value : 32767;
            axisMaxCache[(device, (uint)axis)] = max;
            return max;
        }
    }

    public void Axis(int device, TxlJoyAxis axis, double fraction)
    {
        RequireDriver();
        var max = AxisMax(device, axis);
        var value = (int)Math.Round(Math.Clamp(fraction, 0, 1) * max);
        if (setAxis!(value, (uint)device, (uint)axis) == 0) throw new InvalidOperationException($"vJoy refused the {axis} axis on device {device}. Is the device acquired?");
    }

    public void Button(int device, int button, bool down)
    {
        RequireDriver();
        var count = getButtons!((uint)device);
        if (button > count) throw new InvalidOperationException($"vJoy device {device} has {count} button(s); button {button} does not exist. Raise the button count in 'Configure vJoy'.");
        if (setBtn!(down ? 1 : 0, (uint)device, (byte)button) == 0) throw new InvalidOperationException($"vJoy refused button {button} on device {device}.");
    }

    public void Pov(int device, int pov, int centidegrees)
    {
        RequireDriver();
        if (getContPovs!((uint)device) >= pov)
        {
            var value = centidegrees < 0 ? 0xFFFFFFFFu : (uint)centidegrees;
            if (setContPov!(value, (uint)device, (byte)pov) == 0) throw new InvalidOperationException($"vJoy refused POV hat {pov} on device {device}.");
            return;
        }
        if (getDiscPovs!((uint)device) >= pov)
        {
            // Discrete hats only know four directions; diagonals snap to the nearest one.
            var value = centidegrees < 0 ? -1 : (int)(Math.Round(centidegrees / 9000.0) % 4);
            if (setDiscPov!(value, (uint)device, (byte)pov) == 0) throw new InvalidOperationException($"vJoy refused POV hat {pov} on device {device}.");
            return;
        }
        throw new InvalidOperationException($"vJoy device {device} has no POV hat {pov}. Add one in 'Configure vJoy'.");
    }

    public void Reset(int device)
    {
        RequireDriver();
        reset!((uint)device);
    }
}
