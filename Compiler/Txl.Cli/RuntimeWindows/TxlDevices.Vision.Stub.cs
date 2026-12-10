#nullable enable
using System.Windows.Media.Imaging;

namespace TxlRuntime;

// Used when the project does not use camera/OpenCV actions: no OpenCV packages are added, so the app stays small.
public sealed class TxlVision : ITxlCameraBackend, ITxlVisionBackend
{
    public static TxlVision Instance { get; } = new();
    public event Action<string>? FrameUpdated { add { } remove { } }
    public BitmapSource? ToBitmap(string name) => null;
    private static InvalidOperationException Off() => new("This app was built without camera/OpenCV support.");
    public IReadOnlyList<int> ListCameras() => throw Off();
    public void Open(string id, int index, int width, int height, int fps) => throw Off();
    public void Start(string id, int fps, Action<string>? onFrame) => throw Off();
    public void Stop(string id) => throw Off();
    public Task ReadAsync(string id, string frame, CancellationToken ct) => throw Off();
    public void SetProperty(string id, string property, double value) => throw Off();
    public double GetProperty(string id, string property) => throw Off();
    public bool SetMode(string id, int width, int height, int fps) => throw Off();
    public TxlImage GetImage(string frame) => throw Off();
    public void PutImage(string frame, TxlImage image) => throw Off();
    public string Status(string id) => "closed";
    public void Close(string id) { }
    public void CloseAll() { }
    public IReadOnlyList<string> Execute(string op, IReadOnlyList<string> args) => throw Off();
}
