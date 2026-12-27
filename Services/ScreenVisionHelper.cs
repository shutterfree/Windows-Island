using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.Services;

public sealed record CapturedScreen(byte[] JpegBytes, BitmapImage Thumbnail, int Width, int Height);

/// <summary>
/// Lean zero-WinForms / zero-System.Drawing.Common screen capture helper for AI Vision &amp; Computer Use:
/// - Left-click: 1-step full active monitor capture (resized JPEG via WPF WIC)
/// - Right-click: crisp translucent region selection overlay to crop an exact area
/// - Supports zero-flicker DWM capture exclusion during Computer Use so the live Island pill stays rock-solid.
/// </summary>
public static class ScreenVisionHelper
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint pdwAffinity);

    public static async Task<CapturedScreen?> CaptureMonitorAsync(
        Window islandWindow,
        bool preferZeroFlickerExclusion = false,
        int maxDim = 1536,
        int quality = 80,
        bool createThumbnail = true)
    {
        Visibility prevVis = Visibility.Visible;
        MonitorDescriptor monitor = NativeDesktopUtil.GetPrimaryMonitor();
        IntPtr hwnd = IntPtr.Zero;
        bool alreadyExcluded = false;
        bool appliedTransientExclude = false;
        bool hidWindow = false;

        await islandWindow.Dispatcher.InvokeAsync(() =>
        {
            prevVis = islandWindow.Visibility;
            monitor = ResolveMonitorForWindow(islandWindow);
            hwnd = new WindowInteropHelper(islandWindow).Handle;

            if (prevVis != Visibility.Visible)
                return;

            if (hwnd != IntPtr.Zero && GetWindowDisplayAffinity(hwnd, out uint curAff) && curAff == WDA_EXCLUDEFROMCAPTURE)
            {
                alreadyExcluded = true;
                return;
            }

            if (preferZeroFlickerExclusion && hwnd != IntPtr.Zero && SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
            {
                appliedTransientExclude = true;
                return;
            }

            islandWindow.Visibility = Visibility.Hidden;
            hidWindow = true;
        });

        try
        {
            if (hidWindow)
                await Task.Delay(55);
            else if (appliedTransientExclude)
                await Task.Delay(18);
            // If alreadyExcluded or not visible -> 0ms delay!

            var b = monitor.Bounds;
            return await Task.Run(() => CaptureRectangle(b.Left, b.Top, b.Width, b.Height, maxDim, quality, createThumbnail));
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hidWindow || appliedTransientExclude)
            {
                await islandWindow.Dispatcher.InvokeAsync(() =>
                {
                    if (appliedTransientExclude && hwnd != IntPtr.Zero && !alreadyExcluded)
                    {
                        try { SetWindowDisplayAffinity(hwnd, WDA_NONE); } catch { }
                    }
                    if (hidWindow)
                        islandWindow.Visibility = prevVis;
                });
            }
        }
    }

    public static async Task<CapturedScreen?> CaptureRegionAsync(Window islandWindow)
    {
        var prevVis = islandWindow.Visibility;
        try
        {
            var monitor = ResolveMonitorForWindow(islandWindow);
            islandWindow.Visibility = Visibility.Hidden;
            await Task.Delay(65);

            var bounds = monitor.Bounds;
            byte[]? fullBgra = NativeDesktopUtil.CaptureScreenBgra32(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            if (fullBgra == null) return null;

            var bgImg = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgr32, null, fullBgra, bounds.Width * 4);
            bgImg.Freeze();

            var selected = ShowRegionOverlay(bgImg, bounds);
            if (selected == null || selected.Value.Width < 12 || selected.Value.Height < 12)
                return null;

            var rect = selected.Value;
            byte[] cropped = CropBgra32(fullBgra, bounds.Width, rect.X, rect.Y, rect.Width, rect.Height);
            return EncodeCapturedScreen(cropped, rect.Width, rect.Height);
        }
        catch
        {
            return null;
        }
        finally
        {
            islandWindow.Visibility = prevVis;
        }
    }

    private static MonitorDescriptor ResolveMonitorForWindow(Window window)
    {
        try
        {
            var src = PresentationSource.FromVisual(window);
            double sx = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double sy = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            int px = (int)Math.Round((window.Left + window.Width * 0.5) * sx);
            int py = (int)Math.Round((window.Top + 40) * sy);
            return NativeDesktopUtil.GetMonitorFromPoint(px, py);
        }
        catch
        {
            return NativeDesktopUtil.GetPrimaryMonitor();
        }
    }

    private static CapturedScreen? CaptureRectangle(int x, int y, int width, int height, int maxDim = 1536, int quality = 80, bool createThumbnail = true)
    {
        byte[]? bgra = NativeDesktopUtil.CaptureScreenBgra32(x, y, width, height);
        return bgra != null ? EncodeCapturedScreen(bgra, width, height, maxDim, quality, createThumbnail) : null;
    }

    private static byte[] CropBgra32(byte[] src, int srcWidth, int x, int y, int w, int h)
    {
        byte[] dst = new byte[w * h * 4];
        int srcStride = srcWidth * 4;
        int dstStride = w * 4;
        for (int row = 0; row < h; row++)
        {
            Buffer.BlockCopy(src, (y + row) * srcStride + x * 4, dst, row * dstStride, dstStride);
        }
        return dst;
    }

    private static CapturedScreen EncodeCapturedScreen(byte[] bgra, int width, int height, int maxDim = 1536, int quality = 80, bool createThumbnail = true)
    {
        var (bytes, encW, encH) = NativeDesktopUtil.EncodeBgraToJpeg(bgra, width, height, maxDim: maxDim, quality: quality);

        BitmapImage thumb;
        if (createThumbnail)
        {
            thumb = new BitmapImage();
            using (var thumbMs = new MemoryStream(bytes))
            {
                thumb.BeginInit();
                thumb.StreamSource = thumbMs;
                thumb.CacheOption = BitmapCacheOption.OnLoad;
                thumb.DecodePixelWidth = 180;
                thumb.EndInit();
                thumb.Freeze();
            }
        }
        else
        {
            thumb = new BitmapImage();
        }

        return new CapturedScreen(bytes, thumb, encW, encH);
    }

    private static Rectangle? ShowRegionOverlay(BitmapSource bgImg, Rectangle screenBounds)
    {
        Rectangle? result = null;
        var overlay = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowInTaskbar = false,
            Cursor = Cursors.Cross,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = new ImageBrush(bgImg) { Stretch = Stretch.Fill }
        };

        var canvas = new Canvas { Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(115, 0, 0, 0)) };
        var hint = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 12, 14, 20)),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 7, 14, 7),
            Child = new TextBlock { Text = "拖动框选要让 AI 看的屏幕区域 · 右键或 Esc 取消", Foreground = System.Windows.Media.Brushes.White, FontSize = 12.5 }
        };
        Canvas.SetLeft(hint, 24);
        Canvas.SetTop(hint, 20);
        canvas.Children.Add(hint);

        var selRect = new System.Windows.Shapes.Rectangle
        {
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(10, 132, 255)),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 10, 132, 255)),
            Visibility = Visibility.Collapsed
        };
        canvas.Children.Add(selRect);
        overlay.Content = canvas;

        overlay.SourceInitialized += (_, _) =>
        {
            var src = PresentationSource.FromVisual(overlay);
            double sx = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double sy = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            overlay.Left = screenBounds.Left / sx;
            overlay.Top = screenBounds.Top / sy;
            overlay.Width = screenBounds.Width / sx;
            overlay.Height = screenBounds.Height / sy;
        };

        System.Windows.Point startPt = default;
        bool dragging = false;

        overlay.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { result = null; overlay.Close(); } };
        overlay.MouseRightButtonDown += (_, _) => { result = null; overlay.Close(); };
        overlay.MouseLeftButtonDown += (_, e) =>
        {
            startPt = e.GetPosition(canvas);
            dragging = true;
            selRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(selRect, startPt.X);
            Canvas.SetTop(selRect, startPt.Y);
            selRect.Width = 0;
            selRect.Height = 0;
            overlay.CaptureMouse();
        };
        overlay.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var cur = e.GetPosition(canvas);
            Canvas.SetLeft(selRect, Math.Min(startPt.X, cur.X));
            Canvas.SetTop(selRect, Math.Min(startPt.Y, cur.Y));
            selRect.Width = Math.Abs(cur.X - startPt.X);
            selRect.Height = Math.Abs(cur.Y - startPt.Y);
        };
        overlay.MouseLeftButtonUp += (_, _) =>
        {
            if (!dragging) return;
            dragging = false;
            overlay.ReleaseMouseCapture();

            var src = PresentationSource.FromVisual(overlay);
            double sx = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double sy = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            int rx = Math.Clamp((int)Math.Round(Canvas.GetLeft(selRect) * sx), 0, screenBounds.Width - 1);
            int ry = Math.Clamp((int)Math.Round(Canvas.GetTop(selRect) * sy), 0, screenBounds.Height - 1);
            int rw = Math.Clamp((int)Math.Round(selRect.Width * sx), 0, screenBounds.Width - rx);
            int rh = Math.Clamp((int)Math.Round(selRect.Height * sy), 0, screenBounds.Height - ry);
            result = new Rectangle(rx, ry, rw, rh);
            overlay.Close();
        };

        overlay.ShowDialog();
        return result;
    }
}
