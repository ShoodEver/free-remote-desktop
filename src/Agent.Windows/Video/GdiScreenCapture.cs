using System.Drawing.Imaging;

namespace AvantRD.Agent.Windows.Video;

// Prototype screen capture with GDI (primary screen). Simple and works everywhere.
// Throws Win32Exception while the secure desktop is shown (lock screen, UAC) - that is Phase 3.
internal sealed class GdiScreenCapture : IDisposable
{
    private readonly Bitmap _bitmap;
    private readonly Graphics _graphics;
    private readonly int _left;
    private readonly int _top;

    // Even sizes (H.264 needs them). At most 1 pixel is cut off.
    public int Width { get; }
    public int Height { get; }

    public GdiScreenCapture(Screen screen)
    {
        var bounds = screen.Bounds;
        _left = bounds.Left;
        _top = bounds.Top;
        Width = bounds.Width & ~1;
        Height = bounds.Height & ~1;

        _bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        _graphics = Graphics.FromImage(_bitmap);
    }

    // Captures the screen and gives the pixels (BGRX) and the row stride to "use".
    public void Capture(Action<IntPtr, int> use)
    {
        _graphics.CopyFromScreen(_left, _top, 0, 0, new Size(Width, Height), CopyPixelOperation.SourceCopy);

        var data = _bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            use(data.Scan0, data.Stride);
        }
        finally
        {
            _bitmap.UnlockBits(data);
        }
    }

    public void Dispose()
    {
        _graphics.Dispose();
        _bitmap.Dispose();
    }
}
