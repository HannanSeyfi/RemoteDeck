using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteDeck;

internal sealed record ScreenFrame(ReadOnlyMemory<byte> Bytes, bool Motion, bool HasActivity);

internal sealed class ScreenFrameEncoder : IDisposable
{
    private const int TileSize = 160;
    private readonly ImageCodecInfo _jpeg = ImageCodecInfo.GetImageEncoders().Single(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
    private Bitmap? _capture;
    private Bitmap? _scaled;
    private Rectangle _source;
    private Size _desktop;
    private byte[] _previous = [];
    private byte[] _current = [];
    private Point _cursor;
    private long _lastQuality;
    private bool _needsFullFrame = true;

    public ScreenFrame? Capture(int sequence, Rectangle desktop, int targetHeight, long quality, ScreenRegion? visible, bool heartbeat)
    {
        EnsureInteractiveDesktop();
        var source = GetCaptureBounds(desktop, visible);
        // Keep the aspect ratio and cap pixel count for ultrawide displays. A zoomed
        // region can use original screen pixels within the same frame budget.
        var scale = Math.Min((double)targetHeight / source.Height, targetHeight * (16d / 9) / source.Width);
        scale = Math.Min(1, scale);
        var size = new Size(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
        var reset = _source != source || _desktop != desktop.Size || _scaled?.Size != size || _needsFullFrame;
        if (reset)
        {
            if (_capture?.Size != source.Size)
            {
                _capture?.Dispose();
                _capture = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppRgb);
            }
            if (_scaled?.Size != size)
            {
                _scaled?.Dispose();
                _scaled = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
                _previous = new byte[size.Width * size.Height * 4];
                _current = new byte[_previous.Length];
            }
            _source = source;
            _desktop = desktop.Size;
        }

        using (var graphics = Graphics.FromImage(_capture!))
            graphics.CopyFromScreen(source.Location, Point.Empty, source.Size, CopyPixelOperation.SourceCopy);

        var image = _capture!;
        if (image.Size != size)
        {
            using var graphics = Graphics.FromImage(_scaled!);
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.Bilinear;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.DrawImage(image, new Rectangle(Point.Empty, size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            image = _scaled!;
        }
        CopyPixels(image);

        var changed = reset ? [] : FindChangedTiles(size);
        var totalTiles = ((size.Width + TileSize - 1) / TileSize) * ((size.Height + TileSize - 1) / TileSize);
        var motion = !reset && changed.Count >= Math.Ceiling(totalTiles * .18);
        var cursor = new Point(-1, -1);
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (GetCursorInfo(ref info) && (info.Flags & 1) != 0 && desktop.Contains(info.Position))
            cursor = new Point(info.Position.X - desktop.X, info.Position.Y - desktop.Y);
        var hasActivity = reset || changed.Count > 0 || cursor != _cursor;
        if (!hasActivity && !heartbeat) return null;

        var refreshDetail = heartbeat && quality > _lastQuality && changed.Count == 0;
        var full = reset || refreshDetail || changed.Count >= Math.Max(2, totalTiles * .45);
        if (full) changed = [new Rectangle(Point.Empty, size)];
        using var packet = new MemoryStream();
        using var writer = new BinaryWriter(packet);
        writer.Write(sequence);
        writer.Write(desktop.Width);
        writer.Write(desktop.Height);
        writer.Write(source.X - desktop.X);
        writer.Write(source.Y - desktop.Y);
        writer.Write(source.Width);
        writer.Write(source.Height);
        writer.Write(size.Width);
        writer.Write(size.Height);
        writer.Write(cursor.X);
        writer.Write(cursor.Y);
        writer.Write(changed.Count);

        if (changed.Count > 0)
        {
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            using var jpeg = new MemoryStream();
            foreach (var rect in changed)
            {
                jpeg.SetLength(0);
                if (full)
                    image.Save(jpeg, _jpeg, parameters);
                else
                {
                    using var tile = image.Clone(rect, PixelFormat.Format32bppRgb);
                    tile.Save(jpeg, _jpeg, parameters);
                }
                writer.Write(rect.X);
                writer.Write(rect.Y);
                writer.Write((int)jpeg.Length);
                writer.Write(jpeg.GetBuffer(), 0, (int)jpeg.Length);
            }
            (_current, _previous) = (_previous, _current);
            _lastQuality = full ? quality : Math.Min(_lastQuality, quality);
        }
        _needsFullFrame = false;
        _cursor = cursor;
        return new ScreenFrame(packet.GetBuffer().AsMemory(0, (int)packet.Length), motion, hasActivity);
    }

    private static Rectangle GetCaptureBounds(Rectangle desktop, ScreenRegion? region)
    {
        if (region is null) return desktop;
        var left = (int)Math.Floor(region.X * desktop.Width);
        var top = (int)Math.Floor(region.Y * desktop.Height);
        var right = Math.Min(desktop.Width, (int)Math.Ceiling((region.X + region.Width) * desktop.Width));
        var bottom = Math.Min(desktop.Height, (int)Math.Ceiling((region.Y + region.Height) * desktop.Height));
        return Rectangle.FromLTRB(desktop.X + left, desktop.Y + top, desktop.X + right, desktop.Y + bottom);
    }

    private void CopyPixels(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var rowBytes = bitmap.Width * 4;
            if (data.Stride == rowBytes)
                Marshal.Copy(data.Scan0, _current, 0, _current.Length);
            else
                for (var row = 0; row < bitmap.Height; row++)
                    Marshal.Copy(data.Scan0 + row * data.Stride, _current, row * rowBytes, rowBytes);
        }
        finally { bitmap.UnlockBits(data); }
    }

    private List<Rectangle> FindChangedTiles(Size size)
    {
        var changes = new List<Rectangle>();
        for (var y = 0; y < size.Height; y += TileSize)
        {
            for (var x = 0; x < size.Width; x += TileSize)
            {
                var width = Math.Min(TileSize, size.Width - x);
                var height = Math.Min(TileSize, size.Height - y);
                for (var row = y; row < y + height; row++)
                {
                    var start = (row * size.Width + x) * 4;
                    var length = width * 4;
                    if (_previous.AsSpan(start, length).SequenceEqual(_current.AsSpan(start, length))) continue;
                    changes.Add(new Rectangle(x, y, width, height));
                    break;
                }
            }
        }
        return changes;
    }

    public void Reset() => _needsFullFrame = true;

    public void Dispose()
    {
        _capture?.Dispose();
        _scaled?.Dispose();
    }

    private static void EnsureInteractiveDesktop()
    {
        const uint desktopReadObjects = 1;
        const int objectName = 2;
        var desktop = OpenInputDesktop(0, false, desktopReadObjects);
        if (desktop == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var name = new StringBuilder(128);
            if (!GetUserObjectInformation(desktop, objectName, name, name.Capacity * sizeof(char), out _) ||
                !name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase))
                throw new Win32Exception("The Windows desktop is locked or secure.");
        }
        finally { CloseDesktop(desktop); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Cursor;
        public Point Position;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder information, int length, out int needed);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo cursor);
}
