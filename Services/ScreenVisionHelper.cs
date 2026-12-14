using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinForms = System.Windows.Forms;

namespace Island.Services;

public sealed record CapturedScreen(byte[] JpegBytes, BitmapImage Thumbnail, int Width, int Height);

public sealed record WindowCaptureResult(
    byte[] JpegBytes,
    int OriginX,
    int OriginY,
    int PhysicalWidth,
    int PhysicalHeight,
    int EncodedWidth,
    int EncodedHeight);

public sealed record ElementOverlayBox(int Index, Rectangle ScreenRect);

/// <summary>
/// Fast screen capture helper for AI Vision ("看屏幕"):
/// - Left-click: 1-step full active monitor capture (resized to <= 1536px JPEG for fast upload)
/// - Right-click: crisp translucent region selection overlay to crop an exact area
/// </summary>
public static class ScreenVisionHelper
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    /// <summary>
    /// Captures a specific window at high clarity (PrintWindow PW_RENDERFULLCONTENT first so
    /// occluded windows still render cleanly, with CopyFromScreen fallback if blank),
    /// optionally drawing crisp Set-of-Mark element index badges for accurate grounding.
    /// </summary>
    public static async Task<WindowCaptureResult?> CaptureWindowAsync(
        IntPtr hwnd,
        Window islandWindow,
        IReadOnlyList<ElementOverlayBox>? overlays = null,
        int maxDim = 1440)
    {
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect))
            return null;

        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;
        if (w < 24 || h < 24) return null;

        // Try PrintWindow first (doesn't even need to hide the island and works when occluded)
        Bitmap? bmp = await Task.Run(() => CaptureViaPrintWindow(hwnd, w, h));

        if (bmp == null || IsMostlyBlank(bmp))
        {
            bmp?.Dispose();
            bmp = null;

            // Fallback: temporarily hide island for 1 frame and copy the window rectangle from screen
            var prevVis = await islandWindow.Dispatcher.InvokeAsync(() =>
            {
                var prev = islandWindow.Visibility;
                islandWindow.Visibility = Visibility.Hidden;
                return prev;
            });
            try
            {
                await Task.Delay(55);
                bmp = await Task.Run(() => CaptureRawBitmap(rect.Left, rect.Top, w, h));
            }
            finally
            {
                await islandWindow.Dispatcher.InvokeAsync(() => islandWindow.Visibility = prevVis);
            }
        }

        if (bmp == null) return null;

        return await Task.Run(() =>
        {
            using (bmp)
            {
                if (overlays != null && overlays.Count > 0)
                    DrawSetOfMarkBadges(bmp, rect.Left, rect.Top, overlays);

                var (bytes, encW, encH) = EncodeJpegOnly(bmp, maxDim, 82L);
                return new WindowCaptureResult(bytes, rect.Left, rect.Top, w, h, encW, encH);
            }
        });
    }

    private static Bitmap? CaptureViaPrintWindow(IntPtr hwnd, int width, int height)
    {
        try
        {
            var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(bmp);
            IntPtr hdc = g.GetHdc();
            try
            {
                bool ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
                if (!ok)
                {
                    g.ReleaseHdc(hdc);
                    bmp.Dispose();
                    return null;
                }
            }
            finally
            {
                try { g.ReleaseHdc(hdc); } catch { }
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsMostlyBlank(Bitmap bmp)
    {
        try
        {
            int samples = 0, dark = 0;
            int stepX = Math.Max(1, bmp.Width / 8);
            int stepY = Math.Max(1, bmp.Height / 8);
            for (int y = stepY; y < bmp.Height - 2; y += stepY)
            {
                for (int x = stepX; x < bmp.Width - 2; x += stepX)
                {
                    var c = bmp.GetPixel(x, y);
                    samples++;
                    if (c.R < 3 && c.G < 3 && c.B < 3) dark++;
                }
            }
            return samples > 0 && dark == samples;
        }
        catch { return false; }
    }

    private static void DrawSetOfMarkBadges(Bitmap bmp, int originX, int originY, IReadOnlyList<ElementOverlayBox> overlays)
    {
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using var font = new Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Point);
            using var boxPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(150, 99, 102, 241), 1.5f);
            using var badgeBg = new SolidBrush(System.Drawing.Color.FromArgb(228, 17, 24, 39));
            using var badgeBorder = new System.Drawing.Pen(System.Drawing.Color.FromArgb(230, 167, 139, 250), 1f);
            using var textBrush = new SolidBrush(System.Drawing.Color.White);

            var placedBadges = new List<Rectangle>(overlays.Count);

            foreach (var item in overlays)
            {
                int rx = item.ScreenRect.Left - originX;
                int ry = item.ScreenRect.Top - originY;
                int rw = item.ScreenRect.Width;
                int rh = item.ScreenRect.Height;
                if (rx + rw < 0 || ry + rh < 0 || rx >= bmp.Width || ry >= bmp.Height) continue;

                int clampedX = Math.Clamp(rx, 0, Math.Max(0, bmp.Width - 2));
                int clampedY = Math.Clamp(ry, 0, Math.Max(0, bmp.Height - 2));
                int clampedW = Math.Clamp(rw, 4, bmp.Width - clampedX);
                int clampedH = Math.Clamp(rh, 4, bmp.Height - clampedY);
                g.DrawRectangle(boxPen, clampedX, clampedY, clampedW, clampedH);

                string label = item.Index.ToString();
                var sz = g.MeasureString(label, font);
                int bw = (int)Math.Ceiling(sz.Width) + 6;
                int bh = (int)Math.Ceiling(sz.Height);
                int bx = Math.Clamp(clampedX, 1, Math.Max(1, bmp.Width - bw - 1));
                int by = Math.Clamp(clampedY - bh / 2, 1, Math.Max(1, bmp.Height - bh - 1));

                var badgeRect = new Rectangle(bx, by, bw, bh);
                // Avoid stacking badges directly on top of each other
                bool overlaps = placedBadges.Any(p => p.IntersectsWith(badgeRect));
                if (overlaps)
                {
                    int altY = Math.Clamp(clampedY + 2, 1, Math.Max(1, bmp.Height - bh - 1));
                    badgeRect = new Rectangle(bx, altY, bw, bh);
                }
                placedBadges.Add(badgeRect);

                g.FillRectangle(badgeBg, badgeRect);
                g.DrawRectangle(badgeBorder, badgeRect);
                g.DrawString(label, font, textBrush, badgeRect.X + 3, badgeRect.Y);
            }
        }
        catch { }
    }

    private static (byte[] Bytes, int Width, int Height) EncodeJpegOnly(Bitmap source, int maxDim, long quality)
    {
        Bitmap toEncode = source;
        bool disposeEncoded = false;

        if (source.Width > maxDim || source.Height > maxDim)
        {
            double scale = Math.Min((double)maxDim / source.Width, (double)maxDim / source.Height);
            int nw = Math.Max(1, (int)Math.Round(source.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(source.Height * scale));
            toEncode = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(toEncode);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(source, 0, 0, nw, nh);
            disposeEncoded = true;
        }

        try
        {
            using var ms = new MemoryStream();
            var jpgCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);
            toEncode.Save(ms, jpgCodec, encParams);
            return (ms.ToArray(), toEncode.Width, toEncode.Height);
        }
        finally
        {
            if (disposeEncoded) toEncode.Dispose();
        }
    }

    public static async Task<CapturedScreen?> CaptureMonitorAsync(Window islandWindow)
    {
        var prevVis = islandWindow.Visibility;
        try
        {
            // Temporarily hide island for 1 frame so the AI sees the clean screen behind it
            islandWindow.Visibility = Visibility.Hidden;
            await Task.Delay(70);

            var screen = ResolveMonitorForWindow(islandWindow);
            var bounds = screen.Bounds;

            return await Task.Run(() => CaptureRectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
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

    public static async Task<CapturedScreen?> CaptureRegionAsync(Window islandWindow)
    {
        var prevVis = islandWindow.Visibility;
        try
        {
            islandWindow.Visibility = Visibility.Hidden;
            await Task.Delay(70);

            var screen = ResolveMonitorForWindow(islandWindow);
            var bounds = screen.Bounds;
            var fullBmp = CaptureRawBitmap(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            if (fullBmp == null) return null;

            using (fullBmp)
            {
                var selected = ShowRegionOverlay(fullBmp, bounds);
                if (selected == null || selected.Value.Width < 12 || selected.Value.Height < 12)
                    return null;

                var rect = selected.Value;
                using var cropped = fullBmp.Clone(rect, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                return EncodeJpegAndThumbnail(cropped);
            }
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

    private static WinForms.Screen ResolveMonitorForWindow(Window window)
    {
        try
        {
            var src = PresentationSource.FromVisual(window);
            double sx = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double sy = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            var pt = new System.Drawing.Point(
                (int)Math.Round((window.Left + window.Width * 0.5) * sx),
                (int)Math.Round((window.Top + 40) * sy));
            return WinForms.Screen.FromPoint(pt);
        }
        catch
        {
            return WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0];
        }
    }

    private static Bitmap? CaptureRawBitmap(int x, int y, int width, int height)
    {
        try
        {
            var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(width, height), CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch { return null; }
    }

    private static CapturedScreen? CaptureRectangle(int x, int y, int width, int height)
    {
        using var bmp = CaptureRawBitmap(x, y, width, height);
        return bmp != null ? EncodeJpegAndThumbnail(bmp) : null;
    }

    private static CapturedScreen EncodeJpegAndThumbnail(Bitmap source)
    {
        const int maxDim = 1536;
        Bitmap toEncode = source;
        bool disposeEncoded = false;

        if (source.Width > maxDim || source.Height > maxDim)
        {
            double scale = Math.Min((double)maxDim / source.Width, (double)maxDim / source.Height);
            int nw = Math.Max(1, (int)Math.Round(source.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(source.Height * scale));
            toEncode = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(toEncode);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(source, 0, 0, nw, nh);
            disposeEncoded = true;
        }

        try
        {
            using var ms = new MemoryStream();
            var jpgCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, 80L);
            toEncode.Save(ms, jpgCodec, encParams);
            byte[] bytes = ms.ToArray();

            var thumb = new BitmapImage();
            using (var thumbMs = new MemoryStream(bytes))
            {
                thumb.BeginInit();
                thumb.StreamSource = thumbMs;
                thumb.CacheOption = BitmapCacheOption.OnLoad;
                thumb.DecodePixelWidth = 180;
                thumb.EndInit();
                thumb.Freeze();
            }

            return new CapturedScreen(bytes, thumb, toEncode.Width, toEncode.Height);
        }
        finally
        {
            if (disposeEncoded) toEncode.Dispose();
        }
    }

    private static Rectangle? ShowRegionOverlay(Bitmap frozenScreen, Rectangle screenBounds)
    {
        Rectangle? result = null;
        BitmapImage bgImg;
        using (var ms = new MemoryStream())
        {
            frozenScreen.Save(ms, ImageFormat.Bmp);
            ms.Position = 0;
            bgImg = new BitmapImage();
            bgImg.BeginInit();
            bgImg.StreamSource = ms;
            bgImg.CacheOption = BitmapCacheOption.OnLoad;
            bgImg.EndInit();
            bgImg.Freeze();
        }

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
            double x = Math.Min(startPt.X, cur.X);
            double y = Math.Min(startPt.Y, cur.Y);
            Canvas.SetLeft(selRect, x);
            Canvas.SetTop(selRect, y);
            selRect.Width = Math.Abs(cur.X - startPt.X);
            selRect.Height = Math.Abs(cur.Y - startPt.Y);
        };
        overlay.MouseLeftButtonUp += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            overlay.ReleaseMouseCapture();

            var src = PresentationSource.FromVisual(overlay);
            double sx = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double sy = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            int rx = Math.Clamp((int)Math.Round(Canvas.GetLeft(selRect) * sx), 0, frozenScreen.Width - 1);
            int ry = Math.Clamp((int)Math.Round(Canvas.GetTop(selRect) * sy), 0, frozenScreen.Height - 1);
            int rw = Math.Clamp((int)Math.Round(selRect.Width * sx), 0, frozenScreen.Width - rx);
            int rh = Math.Clamp((int)Math.Round(selRect.Height * sy), 0, frozenScreen.Height - ry);
            result = new Rectangle(rx, ry, rw, rh);
            overlay.Close();
        };

        overlay.ShowDialog();
        return result;
    }
}
