using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DrawingRect = System.Drawing.Rectangle;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;
using WpfPath = System.Windows.Shapes.Path;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace Island.Services.OpenSky;

/// <summary>
/// Full-screen click-through transparent WPF visual overlay (Opensky overlay.js equivalent).
/// Draws:
/// 1) Smooth blue virtual peak pointer (glides &amp; taps without stealing the user's real cursor)
/// 2) Highlight boxes, underlines, and floating callout labels ("Point to X" / "label ...")
/// 3) Subtle amber perimeter frame while Computer Use is actively running
/// Stays Visibility.Collapsed at rest for 0% idle CPU/GPU overhead.
/// </summary>
public sealed class DesktopOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private readonly Border _perimeterBorder = new()
    {
        BorderBrush = Freeze(new SolidColorBrush(MediaColor.FromArgb(205, 255, 159, 10))),
        BorderThickness = new Thickness(2.5),
        CornerRadius = new CornerRadius(10),
        Background = System.Windows.Media.Brushes.Transparent,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed
    };
    private readonly Canvas _annotationsLayer = new() { IsHitTestVisible = false };
    private readonly Canvas _pointerLayer = new() { IsHitTestVisible = false };
    private bool _computerUseFrameActive;
    private readonly DispatcherTimer _annotationClearTimer;
    private readonly DispatcherTimer _pointerHideTimer;

    private Grid? _pointerVisual;
    private TranslateTransform? _pointerTranslate;
    private ScaleTransform? _pointerScale;
    private Border? _pointerTagBorder;
    private TextBlock? _pointerTagText;
    private DrawingRect _monitorBoundsPx;
    private double _dpiX = 1.0;
    private double _dpiY = 1.0;

    private static readonly SolidColorBrush AccentBlue = Freeze(new SolidColorBrush(MediaColor.FromRgb(10, 132, 255)));
    private static readonly SolidColorBrush AccentIce = Freeze(new SolidColorBrush(MediaColor.FromRgb(88, 178, 255)));
    private static readonly SolidColorBrush BoxFill = Freeze(new SolidColorBrush(MediaColor.FromArgb(32, 10, 132, 255)));
    private static readonly SolidColorBrush CalloutBg = Freeze(new SolidColorBrush(MediaColor.FromArgb(238, 12, 16, 26)));
    private static readonly SolidColorBrush CalloutBorder = Freeze(new SolidColorBrush(MediaColor.FromArgb(140, 88, 178, 255)));
    private static readonly SolidColorBrush WhiteBrush = Freeze(new SolidColorBrush(MediaColor.FromRgb(248, 250, 252)));

    public DesktopOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        IsHitTestVisible = false;

        var root = new Grid { IsHitTestVisible = false };
        root.Children.Add(_perimeterBorder);
        root.Children.Add(_annotationsLayer);
        root.Children.Add(_pointerLayer);
        Content = root;

        _annotationClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5.5) };
        _annotationClearTimer.Tick += (_, _) =>
        {
            _annotationClearTimer.Stop();
            _annotationsLayer.Children.Clear();
            CollapseIfEmpty();
        };

        _pointerHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _pointerHideTimer.Tick += (_, _) =>
        {
            _pointerHideTimer.Stop();
            _pointerLayer.Children.Clear();
            _pointerVisual = null;
            _pointerTranslate = null;
            _pointerScale = null;
            _pointerTagBorder = null;
            _pointerTagText = null;
            CollapseIfEmpty();
        };

        SourceInitialized += (_, _) => ApplyClickThroughStyles();
    }

    private void ApplyClickThroughStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        // Exclude overlay frame & virtual cursor from BitBlt screenshots so AI always sees clean desktop pixels
        try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
    }

    public void AlignToMonitor(DrawingRect monitorBoundsPx, double dpiScaleX, double dpiScaleY)
    {
        _monitorBoundsPx = monitorBoundsPx;
        _dpiX = Math.Max(0.5, dpiScaleX);
        _dpiY = Math.Max(0.5, dpiScaleY);
        Left = monitorBoundsPx.Left / _dpiX;
        Top = monitorBoundsPx.Top / _dpiY;
        Width = monitorBoundsPx.Width / _dpiX;
        Height = monitorBoundsPx.Height / _dpiY;
    }

    private void EnsureVisible()
    {
        if (Visibility != Visibility.Visible)
        {
            Show();
            ApplyClickThroughStyles();
        }
    }

    public void SetComputerUseFrame(bool active)
    {
        _computerUseFrameActive = active;
        _perimeterBorder.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active) EnsureVisible();
        else CollapseIfEmpty();
    }

    private void CollapseIfEmpty()
    {
        if (!_computerUseFrameActive &&
            _annotationsLayer.Children.Count == 0 &&
            _pointerLayer.Children.Count == 0)
        {
            Hide();
        }
    }

    public void ClearAll()
    {
        _computerUseFrameActive = false;
        _perimeterBorder.Visibility = Visibility.Collapsed;
        _annotationClearTimer.Stop();
        _pointerHideTimer.Stop();
        _annotationsLayer.Children.Clear();
        _pointerLayer.Children.Clear();
        _pointerVisual = null;
        _pointerTranslate = null;
        _pointerScale = null;
        _pointerTagBorder = null;
        _pointerTagText = null;
        Hide();
    }

    /// <summary>
    /// Displays Opensky's gliding blue virtual pointer at normalized [0..1000] monitor coordinates,
    /// optionally paired with a sleek floating live action tag right beside the cursor.
    /// </summary>
    public void ShowPointer(double normX, double normY, bool tap = false, string? actionTag = null)
    {
        EnsureVisible();
        double lx = Math.Clamp(normX, 0, 1000) / 1000.0 * Math.Max(1, Width);
        double ly = Math.Clamp(normY, 0, 1000) / 1000.0 * Math.Max(1, Height);

        if (_pointerVisual == null || _pointerTranslate == null || _pointerScale == null)
        {
            _pointerTranslate = new TranslateTransform(lx + 24, ly + 36);
            _pointerScale = new ScaleTransform(1.0, 1.0);
            var group = new TransformGroup();
            group.Children.Add(_pointerScale);
            group.Children.Add(_pointerTranslate);

            // Crisp vector peak cursor whose apex (0,0) lands on the exact target coordinate
            var arrow = new WpfPath
            {
                Data = Geometry.Parse("M 0,0 L 18,16 L 10,16.5 L 13.5,24.5 L 10.2,26 L 6.8,18 L 1.5,23 Z"),
                Fill = AccentBlue,
                Stroke = WhiteBrush,
                StrokeThickness = 1.4,
                StrokeLineJoin = PenLineJoin.Round
            };
            var ring = new Ellipse
            {
                Width = 20,
                Height = 20,
                Stroke = AccentIce,
                StrokeThickness = 1.8,
                Fill = BoxFill,
                Margin = new Thickness(-10, -10, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Opacity = 0.85
            };

            _pointerTagText = new TextBlock
            {
                Text = "",
                Foreground = WhiteBrush,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                MaxWidth = 210,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _pointerTagBorder = new Border
            {
                Background = CalloutBg,
                BorderBrush = CalloutBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 3.5, 8, 3.5),
                Margin = new Thickness(20, 16, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Visibility = Visibility.Collapsed,
                Child = _pointerTagText
            };

            _pointerVisual = new Grid
            {
                RenderTransform = group,
                RenderTransformOrigin = new MediaPoint(0, 0),
                IsHitTestVisible = false
            };
            _pointerVisual.Children.Add(ring);
            _pointerVisual.Children.Add(arrow);
            _pointerVisual.Children.Add(_pointerTagBorder);
            _pointerLayer.Children.Add(_pointerVisual);
        }

        if (_pointerTagBorder != null && _pointerTagText != null)
        {
            if (!string.IsNullOrWhiteSpace(actionTag))
            {
                _pointerTagText.Text = actionTag.Trim();
                // Keep tag inside screen when clicking near right/bottom edges
                double tagLeft = lx > Width - 240 ? -Math.Min(190, Math.Max(90, actionTag.Length * 11)) : 20;
                double tagTop = ly > Height - 64 ? -32 : 16;
                _pointerTagBorder.Margin = new Thickness(tagLeft, tagTop, 0, 0);
                _pointerTagBorder.Visibility = Visibility.Visible;
            }
            else
            {
                _pointerTagBorder.Visibility = Visibility.Collapsed;
            }
        }

        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            _pointerTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(lx, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            _pointerTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(ly, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            if (tap)
            {
                var dip = new DoubleAnimation(1.0, 0.82, TimeSpan.FromMilliseconds(85)) { AutoReverse = true };
                _pointerScale.BeginAnimation(ScaleTransform.ScaleXProperty, dip);
                _pointerScale.BeginAnimation(ScaleTransform.ScaleYProperty, dip);
            }
        }
        else
        {
            _pointerTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            _pointerTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            _pointerTranslate.X = lx;
            _pointerTranslate.Y = ly;
        }

        _pointerHideTimer.Stop();
        _pointerHideTimer.Start();
    }

    public void ShowLabel(double normX, double normY, string text, double autoClearSec = 5.5)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        EnsureVisible();
        double lx = Math.Clamp(normX, 0, 1000) / 1000.0 * Math.Max(1, Width);
        double ly = Math.Clamp(normY, 0, 1000) / 1000.0 * Math.Max(1, Height);

        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = AccentBlue,
            Stroke = WhiteBrush,
            StrokeThickness = 1.5
        };
        Canvas.SetLeft(dot, Math.Clamp(lx - 5, 2, Math.Max(2, Width - 12)));
        Canvas.SetTop(dot, Math.Clamp(ly - 5, 2, Math.Max(2, Height - 12)));
        _annotationsLayer.Children.Add(dot);

        var pill = new Border
        {
            Background = CalloutBg,
            BorderBrush = CalloutBorder,
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(11, 5.5, 11, 5.5),
            Child = new TextBlock
            {
                Text = text.Trim(),
                Foreground = WhiteBrush,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                MaxWidth = 320,
                TextWrapping = TextWrapping.Wrap
            }
        };

        double pillX = Math.Clamp(lx + 12, 8, Math.Max(8, Width - 260));
        double pillY = Math.Clamp(ly - 34, 8, Math.Max(8, Height - 52));
        Canvas.SetLeft(pill, pillX);
        Canvas.SetTop(pill, pillY);
        _annotationsLayer.Children.Add(pill);

        RestartAnnotationTimer(autoClearSec);
    }

    public void ShowBox(double normX, double normY, double normW, double normH, string? caption = null, double autoClearSec = 5.5)
    {
        EnsureVisible();
        double lx = Math.Clamp(normX, 0, 1000) / 1000.0 * Math.Max(1, Width);
        double ly = Math.Clamp(normY, 0, 1000) / 1000.0 * Math.Max(1, Height);
        double lw = Math.Max(12, Math.Clamp(normW, 0, 1000) / 1000.0 * Math.Max(1, Width));
        double lh = Math.Max(12, Math.Clamp(normH, 0, 1000) / 1000.0 * Math.Max(1, Height));

        double pad = 6;
        double left = Math.Max(4, lx - pad);
        double top = Math.Max(4, ly - pad);
        double right = Math.Min(Width - 4, lx + lw + pad);
        double bottom = Math.Min(Height - 4, ly + lh + pad);

        var box = new Border
        {
            Width = Math.Max(12, right - left),
            Height = Math.Max(12, bottom - top),
            CornerRadius = new CornerRadius(8),
            Background = BoxFill,
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(2.2)
        };
        Canvas.SetLeft(box, left);
        Canvas.SetTop(box, top);
        _annotationsLayer.Children.Add(box);

        if (!string.IsNullOrWhiteSpace(caption))
        {
            var pill = new Border
            {
                Background = CalloutBg,
                BorderBrush = CalloutBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 4, 9, 4),
                Child = new TextBlock
                {
                    Text = caption.Trim(),
                    Foreground = WhiteBrush,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold
                }
            };
            Canvas.SetLeft(pill, Math.Clamp(left, 6, Math.Max(6, Width - 220)));
            Canvas.SetTop(pill, top > 36 ? top - 30 : Math.Min(Height - 36, bottom + 6));
            _annotationsLayer.Children.Add(pill);
        }

        RestartAnnotationTimer(autoClearSec);
    }

    public void ShowLine(double normX, double normY, double normW, double normH, string? caption = null, double autoClearSec = 5.5)
    {
        EnsureVisible();
        double lx = Math.Clamp(normX, 0, 1000) / 1000.0 * Math.Max(1, Width);
        double ly = Math.Clamp(normY, 0, 1000) / 1000.0 * Math.Max(1, Height);
        double lw = Math.Clamp(normW, 0, 1000) / 1000.0 * Math.Max(1, Width);
        double lh = Math.Clamp(normH, 0, 1000) / 1000.0 * Math.Max(1, Height);

        var line = new Line
        {
            X1 = lx,
            Y1 = ly,
            X2 = lx + lw,
            Y2 = ly + lh,
            Stroke = AccentBlue,
            StrokeThickness = 3.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        _annotationsLayer.Children.Add(line);

        if (!string.IsNullOrWhiteSpace(caption))
            ShowLabel(normX, normY, caption, autoClearSec);
        else
            RestartAnnotationTimer(autoClearSec);
    }

    private void RestartAnnotationTimer(double seconds)
    {
        _annotationClearTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(seconds, 1.5, 15.0));
        _annotationClearTimer.Stop();
        _annotationClearTimer.Start();
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }
}
