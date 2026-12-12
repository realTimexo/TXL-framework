#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TxlRuntime;

/// <summary>The `canvas = gameName` element: runs the game loop and shows it, with keyboard, controller and audio.</summary>
public sealed class TxlGameView : Border, ITxlGameHost
{
    private readonly string contentRoot, dataRoot;
    private readonly Action<string> runRoutine;
    private readonly Action<Exception> report;
    private readonly TxlInput input = new();
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly TxlSurface surface;
    private readonly WriteableBitmap bitmap;
    private TimeSpan last;
    private bool running, failed;
    private MediaPlayer? musicPlayer;
    private string? musicPath;
    private readonly List<MediaPlayer> sounds = new();
    private ushort padButtons;

    public TxlGame Game { get; }
    public bool Paused { get; set; }

    public TxlGameView(string definitionJson, string contentRoot, string dataRoot, Action<string> runRoutine, Action<Exception> report)
    {
        this.contentRoot = Path.GetFullPath(contentRoot); this.dataRoot = dataRoot; this.runRoutine = runRoutine; this.report = report;
        Game = new TxlGame(TxlGameDefinition.FromJson(definitionJson), this, Environment.TickCount);
        surface = new TxlSurface(Game.ViewWidth, Game.ViewHeight);
        bitmap = new WriteableBitmap(surface.Width, surface.Height, 96, 96, PixelFormats.Bgr32, null);
        image.Source = bitmap;
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        Child = image;
        Background = Brushes.Black;
        Focusable = true;
        FocusVisualStyle = null;
        MinWidth = Math.Min(320, Game.ViewWidth); MinHeight = Math.Min(180, Game.ViewHeight);
        Loaded += (_, _) => { Start(); Focus(); Keyboard.Focus(this); HookWindow(); Dispatcher.BeginInvoke(new Action(() => { Focus(); Keyboard.Focus(this); }), System.Windows.Threading.DispatcherPriority.ApplicationIdle); };
        Unloaded += (_, _) => { Stop(); UnhookWindow(); };
        MouseDown += (_, e) => { Focus(); Keyboard.Focus(this); PointerDown(e); };
        MouseMove += (_, e) => PointerMoved(e);
        LostKeyboardFocus += (_, _) => input.Clear();
    }

    // Keys work as soon as the window is active, even if a button or the page has the keyboard focus.
    private Window? hooked;
    private readonly List<TxlButton> release = new();

    private void HookWindow()
    {
        if (hooked is not null || Window.GetWindow(this) is not { } window) return;
        hooked = window;
        window.PreviewKeyDown += WindowKey;
        window.PreviewKeyUp += WindowKey;
        window.Deactivated += WindowDeactivated;
    }

    private void UnhookWindow()
    {
        if (hooked is null) return;
        hooked.PreviewKeyDown -= WindowKey;
        hooked.PreviewKeyUp -= WindowKey;
        hooked.Deactivated -= WindowDeactivated;
        hooked = null;
    }

    private void WindowDeactivated(object? sender, EventArgs e) => input.Clear();

    private void WindowKey(object sender, KeyEventArgs e)
    {
        if (!running || !IsVisible) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Map(key) is not { } button) return;
        input.Set(button, e.IsDown);
        e.Handled = true;
    }

    private bool ToGame(MouseEventArgs e, out double gx, out double gy)
    {
        var p = e.GetPosition(image);
        double aw = image.ActualWidth, ah = image.ActualHeight;
        gx = gy = 0;
        if (aw <= 0 || ah <= 0) return false;
        var scale = Math.Min(aw / surface.Width, ah / surface.Height);
        gx = (p.X - (aw - surface.Width * scale) / 2) / scale;
        gy = (p.Y - (ah - surface.Height * scale) / 2) / scale;
        return gx >= 0 && gy >= 0 && gx < surface.Width && gy < surface.Height;
    }

    private void PointerMoved(MouseEventArgs e)
    {
        if (ToGame(e, out var x, out var y)) Game.Pointer(x, y, false);
    }

    /// <summary>Mouse: click menu rows and dialogue; in the world left click = talk/open, right click = attack.</summary>
    private void PointerDown(MouseButtonEventArgs e)
    {
        if (!ToGame(e, out var x, out var y)) return;
        if (Game.Pointer(x, y, e.ChangedButton == MouseButton.Left)) return;
        var button = e.ChangedButton == MouseButton.Right ? TxlButton.Attack : TxlButton.Interact;
        input.Set(button, true);
        release.Add(button);
    }

    private void Start()
    {
        if (running) return;
        running = true; last = default;
        CompositionTarget.Rendering += Frame;
        if (musicPath is not null) musicPlayer?.Play();
    }

    private void Stop()
    {
        if (!running) return;
        running = false;
        CompositionTarget.Rendering -= Frame;
        musicPlayer?.Pause();
        input.Clear();
    }

    private void Frame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == last) return;
        var delta = last == default ? 0 : (now - last).TotalSeconds; // deltaTime in seconds
        last = now;
        if (failed) return;
        try
        {
            PollController();
            if (!Paused) Game.Update(input, delta);
            if (release.Count > 0) { foreach (var button in release) input.Set(button, false); release.Clear(); }
            Game.Render(surface);
            bitmap.WritePixels(new Int32Rect(0, 0, surface.Width, surface.Height), surface.Pixels, surface.Width * 4, 0);
        }
        catch (Exception exception) { failed = true; report(exception); }
    }

    /// <summary>Restarts the loop after an error, e.g. when the app loads another save.</summary>
    public void Recover() => failed = false;

    private static TxlButton? Map(Key key) => key switch
    {
        Key.Left or Key.A => TxlButton.Left, Key.Right or Key.D => TxlButton.Right, Key.Up or Key.W => TxlButton.Up, Key.Down or Key.S => TxlButton.Down,
        Key.J or Key.X or Key.LeftCtrl => TxlButton.Attack, Key.E or Key.Enter or Key.Z => TxlButton.Interact, Key.LeftShift or Key.RightShift => TxlButton.Run,
        Key.Space => TxlButton.Jump, Key.I or Key.Tab => TxlButton.Inventory, Key.Escape or Key.P => TxlButton.Pause,
        Key.D1 or Key.K => TxlButton.Ability1, Key.D2 or Key.L => TxlButton.Ability2, Key.D3 => TxlButton.Ability3,
        _ => null
    };

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Map(e.Key) is { } button) { input.Set(button, true); e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (Map(e.Key) is { } button) { input.Set(button, false); e.Handled = true; }
        base.OnPreviewKeyUp(e);
    }

    // ----- XInput controller -------------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct Gamepad { public uint Packet; public ushort Buttons; public byte LeftTrigger, RightTrigger; public short LX, LY, RX, RY; }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState(int index, out Gamepad state);

    private bool noController;
    private TimeSpan nextProbe;

    private void PollController()
    {
        if (noController || !IsKeyboardFocusWithin || last < nextProbe) return;
        Gamepad pad;
        try { if (XInputGetState(0, out pad) != 0) { nextProbe = last + TimeSpan.FromSeconds(2); input.AxisX = input.AxisY = 0; return; } }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { noController = true; return; }
        input.AxisX = Math.Abs(pad.LX) > 8000 ? pad.LX / 32767.0 : 0;
        input.AxisY = Math.Abs(pad.LY) > 8000 ? -pad.LY / 32767.0 : 0;
        var changed = (ushort)(pad.Buttons ^ padButtons);
        void Button(int mask, TxlButton button) { if ((changed & mask) != 0) input.Set(button, (pad.Buttons & mask) != 0); }
        Button(0x0001, TxlButton.Up); Button(0x0002, TxlButton.Down); Button(0x0004, TxlButton.Left); Button(0x0008, TxlButton.Right);
        Button(0x1000, TxlButton.Interact); Button(0x4000, TxlButton.Attack); Button(0x2000, TxlButton.Run); Button(0x8000, TxlButton.Jump);
        Button(0x0010, TxlButton.Pause); Button(0x0020, TxlButton.Inventory);
        Button(0x0100, TxlButton.Ability1); Button(0x0200, TxlButton.Ability2);
        padButtons = pad.Buttons;
    }

    // ----- ITxlGameHost ------------------------------------------------------------------------------------------

    private string? Asset(string path)
    {
        var full = Path.GetFullPath(Path.Combine(contentRoot, path));
        return full.StartsWith(contentRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    public byte[]? ReadAsset(string path) => Asset(path) is { } file ? File.ReadAllBytes(file) : null;

    public TxlSprite? LoadImage(string path)
    {
        if (Asset(path) is not { } file) return null;
        var source = new BitmapImage();
        source.BeginInit(); source.CacheOption = BitmapCacheOption.OnLoad; source.UriSource = new Uri(file); source.EndInit();
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new uint[converted.PixelWidth * converted.PixelHeight];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return new TxlSprite(converted.PixelWidth, converted.PixelHeight, pixels);
    }

    public void PlaySound(string nameOrPath, double volume)
    {
        if (volume <= 0 || sounds.Count >= 12) return;
        var file = Asset(nameOrPath);
        if (file is null)
        {
            // Built-in sounds are synthesised, so a game has audio without any files.
            if (TxlSynth.Create(nameOrPath) is not { } wave) return;
            file = Path.Combine(Path.GetTempPath(), "TXL-sfx", nameOrPath + ".wav");
            if (!File.Exists(file))
            {
                try { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file, wave); }
                catch (IOException) { return; }
            }
        }
        var player = new MediaPlayer { Volume = volume };
        sounds.Add(player);
        player.MediaEnded += (_, _) => { player.Close(); sounds.Remove(player); };
        player.MediaFailed += (_, _) => { player.Close(); sounds.Remove(player); };
        player.Open(new Uri(file));
        player.Play();
    }

    public void PlayMusic(string? path, double volume)
    {
        var file = path is null ? null : Asset(path);
        if (file != musicPath)
        {
            musicPlayer?.Close(); musicPlayer = null; musicPath = file;
            if (file is not null)
            {
                var player = musicPlayer = new MediaPlayer();
                player.MediaEnded += (_, _) => { player.Position = TimeSpan.Zero; player.Play(); };
                player.Open(new Uri(file));
                if (running) player.Play();
            }
        }
        if (musicPlayer is not null) musicPlayer.Volume = volume;
    }

    private string SaveFile(int slot) => Path.Combine(dataRoot, $"save{Math.Clamp(slot, 1, 9)}.json");

    public string? ReadSave(int slot) => File.Exists(SaveFile(slot)) ? File.ReadAllText(SaveFile(slot)) : null;

    public void WriteSave(int slot, string json)
    {
        Directory.CreateDirectory(dataRoot);
        var temp = SaveFile(slot) + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, SaveFile(slot), true);
    }

    public void RunRoutine(string name) => runRoutine(name);

    public void Quit() => Window.GetWindow(this)?.Close();
}
