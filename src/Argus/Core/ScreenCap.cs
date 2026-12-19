using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Argus.Core;

/// <summary>A screenshot handed to the model, with the mapping needed to turn its pixel coordinates back into screen pixels.</summary>
public sealed record Shot(string Id, Rectangle Screen, double Scale, int Width, int Height)
{
    /// <summary>The window this shot shows (if it shows one) and where that window was at capture time.</summary>
    public IntPtr Hwnd { get; init; }
    public Rectangle WinBounds { get; init; }
    /// <summary>Image pixel → physical screen pixel.</summary>
    public Point ToScreen(double ix, double iy) => new((int)Math.Round(Screen.X + ix / Scale), (int)Math.Round(Screen.Y + iy / Scale));
    public Point ToImage(int sx, int sy) => new((int)Math.Round((sx - Screen.X) * Scale), (int)Math.Round((sy - Screen.Y) * Scale));
}

/// <summary>Screen capture, encoding, cheap change detection and set-of-marks annotation.</summary>
public sealed class ScreenCap
{
    private int _shotSeq;
    private readonly Dictionary<string, Shot> _shots = [];
    private readonly object _gate = new();
    public Shot? LastShot { get; private set; }

    /// <param name="makeDefault">false for a zoom: plain x/y keep meaning the screenshot it zooms into.</param>
    public Shot Register(Rectangle screen, double scale, int w, int h, IntPtr hwnd = default, Rectangle winBounds = default, bool makeDefault = true)
    {
        lock (_gate)
        {
            var s = new Shot("s" + (++_shotSeq), screen, scale, w, h) { Hwnd = hwnd, WinBounds = winBounds };
            _shots[s.Id] = s;
            if (_shots.Count > 32) _shots.Remove("s" + (_shotSeq - 32));
            if (makeDefault) LastShot = s;
            return s;
        }
    }

    public Shot? GetShot(string id) { lock (_gate) return _shots.GetValueOrDefault(id); }

    /// <summary>How many pixels differ between two captures of the same rectangle (exact, full resolution).</summary>
    public static unsafe long CountChanged(Bitmap a, Bitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return a.Width * (long)a.Height;
        var rect = new Rectangle(0, 0, a.Width, a.Height);
        var da = a.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = b.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            long n = 0;
            for (int y = 0; y < a.Height; y++)
            {
                uint* ra = (uint*)((byte*)da.Scan0 + y * da.Stride), rb = (uint*)((byte*)db.Scan0 + y * db.Stride);
                for (int x = 0; x < a.Width; x++) if (((ra[x] ^ rb[x]) & 0x00FFFFFF) != 0) n++;
            }
            return n;
        }
        finally { a.UnlockBits(da); b.UnlockBits(db); }
    }

    /// <summary>Capture a rectangle of the virtual screen in physical pixels.</summary>
    public static Bitmap Capture(Rectangle r)
    {
        var vs = WinMgr.VirtualScreen();
        r.Intersect(vs);
        if (r.Width <= 0 || r.Height <= 0) throw new ToolError("Capture region is empty or completely off-screen.");
        var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(r.X, r.Y, 0, 0, r.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Exception ex)
        {
            bmp.Dispose();
            throw new ToolError($"Screen capture failed ({ex.Message}). The secure desktop (UAC / lock screen) may be active.");
        }
        return bmp;
    }

    /// <summary>Capture a window even when it is covered by other windows (PrintWindow). Returns null when the app renders black.</summary>
    public static Bitmap? CaptureWindowOffscreen(IntPtr hwnd)
    {
        if (!Native.GetWindowRect(hwnd, out var wr)) return null;
        int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
        if (w <= 0 || h <= 0) return null;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        bool ok;
        using (var g = Graphics.FromImage(bmp))
        {
            var hdc = g.GetHdc();
            try { ok = Native.PrintWindow(hwnd, hdc, 2 /*PW_RENDERFULLCONTENT*/); }
            finally { g.ReleaseHdc(hdc); }
        }
        if (!ok || IsBlank(bmp)) { bmp.Dispose(); return null; }
        // Crop the invisible resize borders so the image matches the DWM frame bounds.
        var frame = WinMgr.BoundsOf(hwnd);
        var crop = new Rectangle(frame.X - wr.Left, frame.Y - wr.Top, Math.Min(frame.Width, w), Math.Min(frame.Height, h));
        crop.Intersect(new Rectangle(0, 0, w, h));
        if (crop.Width == w && crop.Height == h || crop.Width <= 0 || crop.Height <= 0) return bmp;
        var cropped = bmp.Clone(crop, PixelFormat.Format32bppRgb);
        bmp.Dispose();
        return cropped;
    }

    private static bool IsBlank(Bitmap bmp)
    {
        var grid = SampleGrid(bmp, 24);
        int first = grid[0];
        foreach (var v in grid) if (v != first) return false;
        return true;
    }

    public static Bitmap Resize(Bitmap src, int w, int h)
    {
        var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe on the edges
        g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
        return dst;
    }

    private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public static (byte[] data, string mime) Encode(Bitmap bmp, string format, int quality)
    {
        using var ms = new MemoryStream();
        if (format == "png") { bmp.Save(ms, ImageFormat.Png); return (ms.ToArray(), "image/png"); }
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(quality, 20, 95));
        bmp.Save(ms, JpegCodec, ep);
        return (ms.ToArray(), "image/jpeg");
    }

    /// <summary>
    /// Sparse luminance-ish sample of a bitmap (every <paramref name="step"/>th pixel). Used to answer
    /// "did the screen change?" in a few milliseconds without encoding anything.
    /// </summary>
    public static int[] SampleGrid(Bitmap bmp, int step)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int cols = (bmp.Width + step - 1) / step, rows = (bmp.Height + step - 1) / step;
            var grid = new int[cols * rows];
            int i = 0;
            unsafe
            {
                for (int y = 0; y < bmp.Height; y += step)
                {
                    int* row = (int*)((byte*)data.Scan0 + y * data.Stride);
                    for (int x = 0; x < bmp.Width; x += step) grid[i++] = row[x] & 0x00F8F8F8; // drop low bits: ignore dithering noise
                }
            }
            return grid;
        }
        finally { bmp.UnlockBits(data); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    /// <summary>
    /// "Did anything change?" in 2–3 ms: the GPU shrinks the area into a tiny bitmap (every Nth pixel), no full-size copy.
    /// Only comparable with other <see cref="SampleFast"/> results of the same rectangle.
    /// </summary>
    public static int[] SampleFast(Rectangle r, int step = 8)
    {
        r.Intersect(WinMgr.VirtualScreen());
        if (r.Width <= 0 || r.Height <= 0) return [];
        int w = Math.Max(1, r.Width / step), h = Math.Max(1, r.Height / step);
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        IntPtr dib = CreateDIBSection(mem, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        IntPtr old = SelectObject(mem, dib);
        try
        {
            SetStretchBltMode(mem, 3 /*COLORONCOLOR: pick pixels, no averaging*/);
            if (!StretchBlt(mem, 0, 0, w, h, screen, r.X, r.Y, r.Width, r.Height, 0x00CC0020 /*SRCCOPY*/)) return [];
            var grid = new int[w * h];
            System.Runtime.InteropServices.Marshal.Copy(bits, grid, 0, grid.Length);
            for (int i = 0; i < grid.Length; i++) grid[i] &= 0x00F8F8F8;
            return grid;
        }
        finally { SelectObject(mem, old); DeleteObject(dib); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen); }
    }

    public static int[] SampleScreen(Rectangle r, int step = 6)
    {
        try { using var bmp = Capture(r); return SampleGrid(bmp, step); }
        catch { return []; }
    }

    /// <summary>Fraction of sample points that differ (0..1); 1 when the grids are incomparable.</summary>
    public static double DiffFraction(int[] a, int[] b)
    {
        if (a.Length == 0 || a.Length != b.Length) return a.Length == b.Length ? 0 : 1;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) diff++;
        return diff / (double)a.Length;
    }

    public static int DiffCount(int[] a, int[] b)
    {
        if (a.Length != b.Length) return int.MaxValue;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) diff++;
        return diff;
    }

    private static readonly Color[] MarkColors =
    [
        Color.FromArgb(230, 25, 75), Color.FromArgb(0, 130, 200), Color.FromArgb(245, 130, 48), Color.FromArgb(145, 30, 180),
        Color.FromArgb(0, 128, 128), Color.FromArgb(170, 110, 40), Color.FromArgb(128, 0, 0), Color.FromArgb(0, 0, 128),
    ];

    /// <summary>Set-of-marks: draw a labelled box for each element ref onto the (already scaled) image.</summary>
    public static void DrawMarks(Bitmap img, IEnumerable<(string label, Rectangle box)> marks)
    {
        using var g = Graphics.FromImage(img);
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using var font = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
        var taken = new List<Rectangle>();
        int i = 0;
        foreach (var (label, box) in marks)
        {
            var color = MarkColors[i++ % MarkColors.Length];
            using var pen = new Pen(color, 1.6f);
            g.DrawRectangle(pen, box.X, box.Y, Math.Max(1, box.Width - 1), Math.Max(1, box.Height - 1));
            var size = Size.Ceiling(g.MeasureString(label, font, 200, StringFormat.GenericTypographic));
            size.Width += 4; size.Height += 1;
            // Prefer the label above the box's top-left corner; fall back to inside when that collides or leaves the image.
            var spots = new[]
            {
                new Point(box.X, box.Y - size.Height), new Point(box.X, box.Y), new Point(box.Right - size.Width, box.Y - size.Height),
                new Point(box.X, box.Bottom), new Point(box.Right - size.Width, box.Y),
            };
            var tag = new Rectangle(spots[1], size);
            foreach (var p in spots)
            {
                var cand = new Rectangle(p, size);
                if (cand.X < 0 || cand.Y < 0 || cand.Right > img.Width || cand.Bottom > img.Height) continue;
                if (taken.Any(t => t.IntersectsWith(cand))) continue;
                tag = cand; break;
            }
            taken.Add(tag);
            using var bg = new SolidBrush(color);
            g.FillRectangle(bg, tag);
            g.DrawString(label, font, Brushes.White, tag.X + 2, tag.Y, StringFormat.GenericTypographic);
        }
    }
}
