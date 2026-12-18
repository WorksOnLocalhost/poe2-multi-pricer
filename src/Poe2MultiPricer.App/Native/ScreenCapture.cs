using System.Runtime.InteropServices;
using Poe2MultiPricer.Core.Imaging;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.App.Native;

/// <summary>
/// Performs a single-shot GDI BitBlt capture of the configured desktop screen rectangle
/// strictly into memory. Never opens game process handles, never captures continuously,
/// and never writes pixels to disk.
/// </summary>
public static class ScreenCapture
{
    private const int SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint start, uint cLines, byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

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

    public static RawImage CaptureRegion(PixelRect region)
    {
        if (!region.IsValid)
            throw new ArgumentException("Capture region must have positive width and height.", nameof(region));

        var desktop = GetDesktopWindow();
        var srcDc = GetWindowDC(desktop);
        if (srcDc == IntPtr.Zero)
            throw new InvalidOperationException("Failed to acquire desktop device context.");

        var memDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var oldObj = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(srcDc);
            hBitmap = CreateCompatibleBitmap(srcDc, region.Width, region.Height);
            oldObj = SelectObject(memDc, hBitmap);

            if (!BitBlt(memDc, 0, 0, region.Width, region.Height, srcDc, region.X, region.Y, SRCCOPY))
                throw new InvalidOperationException("BitBlt failed to capture the requested screen region.");

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = region.Width,
                    biHeight = -region.Height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            var buffer = new byte[region.Width * region.Height * 4];
            var lines = GetDIBits(memDc, hBitmap, 0, (uint)region.Height, buffer, ref bmi, DIB_RGB_COLORS);
            if (lines == 0)
                throw new InvalidOperationException("GetDIBits failed to read captured pixels.");

            return new RawImage(region.Width, region.Height, buffer);
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(desktop, srcDc);
        }
    }
}
