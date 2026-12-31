using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ReoWatch.Media;

namespace ReoWatch.Controls;

public sealed class VideoView : Control
{
    private WriteableBitmap? _bitmap;
    private bool _visible;

    internal void Show(DecodedFrame frame)
    {
        if (_bitmap is null || _bitmap.PixelSize.Width != frame.Width || _bitmap.PixelSize.Height != frame.Height)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        using (var fb = _bitmap.Lock()) frame.CopyTo(fb.Address, fb.RowBytes);
        _visible = true;
        InvalidateVisual();
    }

    public void Clear()
    {
        _visible = false;
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        ctx.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (!_visible || _bitmap is null) return;
        var s = _bitmap.Size;
        var k = Math.Min(Bounds.Width / s.Width, Bounds.Height / s.Height);
        var size = new Size(s.Width * k, s.Height * k);
        ctx.DrawImage(_bitmap, new Rect(s), new Rect(new Point((Bounds.Width - size.Width) / 2, (Bounds.Height - size.Height) / 2), size));
    }
}
