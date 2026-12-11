using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.Rendering;

/// <summary>
/// Captures the desktop region directly behind the Dynamic Island window without flickering or
/// self-mirroring by marking the host HWND with WDA_EXCLUDEFROMCAPTURE (Windows 10 2004+).
/// Reuses a single DIB section & WriteableBitmap for near-zero GC pressure.
/// </summary>
public sealed class BackdropCaptureService : IDisposable
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int SRCCOPY = 0x00CC0020;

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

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

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldObj;
    private IntPtr _dibBits;
    private int _capWidth;
    private int _capHeight;
    private WriteableBitmap? _targetBitmap;
    private bool _excludedFromCapture;
    private bool _disposed;

    public bool IsExclusionSupported => _excludedFromCapture;
    public WriteableBitmap? Bitmap => _targetBitmap;

    public bool ExcludeWindowFromCapture(IntPtr hwnd) => SetCaptureExclusion(hwnd, true);

    public bool SetCaptureExclusion(IntPtr hwnd, bool exclude)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            bool ok = SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
            _excludedFromCapture = exclude && ok;
            return ok;
        }
        catch
        {
            _excludedFromCapture = false;
            return false;
        }
    }

    /// <summary>
    /// Captures the screen rectangle corresponding to the given logical WPF window coordinates.
    /// Returns true if the WriteableBitmap was updated.
    /// </summary>
    public bool CaptureWindowBackdrop(Window window, double logicalLeft, double logicalTop, double logicalWidth, double logicalHeight)
    {
        if (_disposed || !_excludedFromCapture) return false;

        try
        {
            var source = PresentationSource.FromVisual(window);
            double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

            int physX = (int)Math.Round(logicalLeft * scaleX);
            int physY = (int)Math.Round(logicalTop * scaleY);
            int physW = Math.Max(16, (int)Math.Round(logicalWidth * scaleX));
            int physH = Math.Max(16, (int)Math.Round(logicalHeight * scaleY));

            EnsureBuffers(physW, physH, scaleX * 96.0, scaleY * 96.0);
            if (_memDc == IntPtr.Zero || _dibBits == IntPtr.Zero || _targetBitmap == null) return false;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;
            try
            {
                if (!BitBlt(_memDc, 0, 0, physW, physH, screenDc, physX, physY, SRCCOPY))
                    return false;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }

            int stride = physW * 4;
            _targetBitmap.Lock();
            try
            {
                unsafe
                {
                    long totalBytes = (long)stride * physH;
                    Buffer.MemoryCopy(_dibBits.ToPointer(), _targetBitmap.BackBuffer.ToPointer(), totalBytes, totalBytes);
                }
                _targetBitmap.AddDirtyRect(new Int32Rect(0, 0, physW, physH));
            }
            finally
            {
                _targetBitmap.Unlock();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void EnsureBuffers(int width, int height, double dpiX, double dpiY)
    {
        if (_capWidth == width && _capHeight == height && _targetBitmap != null && _memDc != IntPtr.Zero)
            return;

        ReleaseGdiResources();

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;
        try
        {
            _memDc = CreateCompatibleDC(screenDc);
            if (_memDc == IntPtr.Zero) return;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB to match WPF WriteableBitmap row order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            _hBitmap = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
            if (_hBitmap == IntPtr.Zero || _dibBits == IntPtr.Zero)
            {
                ReleaseGdiResources();
                return;
            }

            _oldObj = SelectObject(_memDc, _hBitmap);
            _capWidth = width;
            _capHeight = height;
            _targetBitmap = new WriteableBitmap(width, height, dpiX, dpiY, PixelFormats.Bgr32, null);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void ReleaseGdiResources()
    {
        if (_memDc != IntPtr.Zero && _oldObj != IntPtr.Zero)
        {
            SelectObject(_memDc, _oldObj);
            _oldObj = IntPtr.Zero;
        }
        if (_hBitmap != IntPtr.Zero)
        {
            DeleteObject(_hBitmap);
            _hBitmap = IntPtr.Zero;
        }
        if (_memDc != IntPtr.Zero)
        {
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        _dibBits = IntPtr.Zero;
        _capWidth = 0;
        _capHeight = 0;
    }

    public void Dispose()
    {
        _disposed = true;
        ReleaseGdiResources();
        _targetBitmap = null;
    }
}
