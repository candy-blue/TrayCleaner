using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrayCleaner.Services;

public static class IconExtractor
{
    private const int IconSize = 32;
    private const uint DI_NORMAL = 0x0003;
    private const uint DI_MASK = 0x0001;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    public static string ExtractHIconToBgraBase64(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero) return string.Empty;
        try
        {
            var screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return string.Empty;

            var memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, screenDc);
                return string.Empty;
            }

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = IconSize,
                    biHeight = -IconSize,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            var hBmp = CreateDIBSection(screenDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (hBmp == IntPtr.Zero || bits == IntPtr.Zero)
            {
                if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
                return string.Empty;
            }

            var oldObj = SelectObject(memDc, hBmp);
            var byteCount = IconSize * IconSize * 4;
            var pixels = new byte[byteCount];
            Marshal.Copy(pixels, 0, bits, byteCount);

            string result = string.Empty;
            if (DrawIconEx(memDc, 0, 0, hIcon, IconSize, IconSize, 0, IntPtr.Zero, DI_NORMAL))
            {
                Marshal.Copy(bits, pixels, 0, byteCount);
                bool anyVisible = false;
                bool anyAlpha = false;
                for (int i = 0; i < byteCount; i += 4)
                {
                    if ((pixels[i] | pixels[i + 1] | pixels[i + 2] | pixels[i + 3]) != 0) anyVisible = true;
                    if (pixels[i + 3] != 0) anyAlpha = true;
                }

                if (anyVisible)
                {
                    if (!anyAlpha)
                    {
                        var maskBytes = new byte[byteCount];
                        Marshal.Copy(maskBytes, 0, bits, byteCount);
                        if (DrawIconEx(memDc, 0, 0, hIcon, IconSize, IconSize, 0, IntPtr.Zero, DI_MASK))
                        {
                            Marshal.Copy(bits, maskBytes, 0, byteCount);
                            for (int i = 0; i < byteCount; i += 4)
                            {
                                bool transparent = maskBytes[i] != 0 || maskBytes[i + 1] != 0 || maskBytes[i + 2] != 0;
                                pixels[i + 3] = transparent ? (byte)0 : (byte)255;
                            }
                        }
                        else
                        {
                            for (int i = 0; i < byteCount; i += 4)
                            {
                                if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0)
                                    pixels[i + 3] = 255;
                            }
                        }
                    }
                    result = Convert.ToBase64String(pixels);
                }
            }

            SelectObject(memDc, oldObj);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            return result;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static BitmapSource? DecodeOrFallback(string? bgraBase64, string? exePath)
    {
        if (!string.IsNullOrEmpty(bgraBase64))
        {
            try
            {
                var raw = Convert.FromBase64String(bgraBase64);
                if (raw.Length == IconSize * IconSize * 4)
                {
                    var bmp = BitmapSource.Create(
                        IconSize, IconSize,
                        96, 96,
                        PixelFormats.Bgra32,
                        null,
                        raw,
                        IconSize * 4);
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch
            {
                // Fall back to executable icon
            }
        }

        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            try
            {
                using var ico = Icon.ExtractAssociatedIcon(exePath);
                if (ico != null)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(
                        ico.Handle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(IconSize, IconSize));
                    src.Freeze();
                    return src;
                }
            }
            catch
            {
                // Ignore
            }
        }

        return null;
    }

    public static BitmapFrame? LoadWindowIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/TrayCleaner.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo != null)
            {
                using var s = streamInfo.Stream;
                var frame = BitmapFrame.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                frame.Freeze();
                return frame;
            }
        }
        catch
        {
            // Ignore when resource is not bundled (e.g. test harness)
        }
        return null;
    }

    public static Icon CreateAppTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/TrayCleaner.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo != null)
            {
                using var s = streamInfo.Stream;
                using var rawIcon = new Icon(s, new System.Drawing.Size(32, 32));
                return (Icon)rawIcon.Clone();
            }
        }
        catch
        {
            // Fall back to procedural minimalist icon when running outside TrayCleaner assembly
        }

        return CreateFallbackTrayIcon();
    }

    private static Icon CreateFallbackTrayIcon()
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.Clear(System.Drawing.Color.Transparent);

            float s = size;
            float margin = s * 0.045f;
            float box = s - 2f * margin;
            float radius = box * 0.24f;

            using var bgPath = CreateRoundedRectPath(margin, margin, box, box, radius);
            using var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                new RectangleF(margin, margin, box, box),
                System.Drawing.Color.FromArgb(255, 59, 130, 246),
                System.Drawing.Color.FromArgb(255, 29, 78, 216),
                45f);
            g.FillPath(bgBrush, bgPath);

            using var chevPen = new System.Drawing.Pen(System.Drawing.Color.White, s * 0.092f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round
            };
            g.DrawLines(chevPen, new[]
            {
                new PointF(s * 0.305f, s * 0.295f),
                new PointF(s * 0.500f, s * 0.475f),
                new PointF(s * 0.695f, s * 0.295f)
            });

            float dockX = s * 0.19f;
            float dockW = s * 0.62f;
            float dockY = s * 0.61f;
            float dockH = s * 0.165f;
            using var dockPath = CreateRoundedRectPath(dockX, dockY, dockW, dockH, dockH * 0.5f);
            using var dockFill = new SolidBrush(System.Drawing.Color.FromArgb(72, 255, 255, 255));
            using var dockPen = new System.Drawing.Pen(System.Drawing.Color.White, 1.4f);
            g.FillPath(dockFill, dockPath);
            g.DrawPath(dockPen, dockPath);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static System.Drawing.Drawing2D.GraphicsPath CreateRoundedRectPath(float x, float y, float w, float h, float r)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        float d = Math.Min(Math.Min(r * 2f, w), h);
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
