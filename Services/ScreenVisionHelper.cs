using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinForms = System.Windows.Forms;

namespace Island.Services;

public sealed record CapturedScreen(byte[] JpegBytes, BitmapImage Thumbnail, int Width, int Height);

/// <summary>
/// Fast screen capture helper for AI Vision ("看屏幕"):
/// - Left-click: 1-step full active monitor capture (resized to <= 1536px JPEG for fast upload)
/// - Right-click: crisp translucent region selection overlay to crop an exact area
/// </summary>
public static class ScreenVisionHelper
{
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
