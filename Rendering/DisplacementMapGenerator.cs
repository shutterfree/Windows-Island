using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.Rendering;

/// <summary>
/// Generates (or loads custom PNG overrides for) state-specific Liquid Glass displacement maps:
/// - PillMap: tuned for L1/L2 rounded capsule lens refraction.
/// - PanelMap: tuned for L3 expanded glass menu perimeter refraction.
/// R channel encodes horizontal displacement (128 = 0), G channel encodes vertical displacement (128 = 0).
/// </summary>
public static class DisplacementMapGenerator
{
    public static ImageBrush CreatePillMapBrush()
    {
        BitmapSource bmp = TryLoadCustomPng("pill_disp.png") ?? BuildRoundedRectLensMap(256, 64, cornerRatio: 0.49, bezelFraction: 0.42, power: 1.85);
        var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.Linear);
        brush.Freeze();
        return brush;
    }

    public static ImageBrush CreatePanelMapBrush()
    {
        BitmapSource bmp = TryLoadCustomPng("panel_disp.png") ?? BuildRoundedRectLensMap(256, 256, cornerRatio: 0.068, bezelFraction: 0.16, power: 2.0);
        var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.Linear);
        brush.Freeze();
        return brush;
    }

    private static BitmapSource? TryLoadCustomPng(string fileName)
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget", "maps", fileName);
            if (!File.Exists(path)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Computes a smooth convex-bezel normal field from a rounded-rectangle SDF.
    /// Interior stays calm (0.5, 0.5) so text/menu clarity is preserved, while the outer glass rim
    /// bends incoming light cleanly toward the center like thick curved liquid glass.
    /// </summary>
    public static WriteableBitmap BuildRoundedRectLensMap(int width, int height, double cornerRatio, double bezelFraction, double power)
    {
        var wb = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];

        double halfW = width * 0.5;
        double halfH = height * 0.5;
        double minDim = Math.Min(width, height);
        double radius = Math.Clamp(minDim * cornerRatio, 4.0, minDim * 0.5 - 1.0);
        double bezelWidth = Math.Max(4.0, minDim * bezelFraction);

        double innerHalfW = Math.Max(1.0, halfW - radius);
        double innerHalfH = Math.Max(1.0, halfH - radius);

        for (int y = 0; y < height; y++)
        {
            double py = (y + 0.5) - halfH;
            for (int x = 0; x < width; x++)
            {
                double px = (x + 0.5) - halfW;

                // Rounded rectangle SDF: negative inside, 0 on boundary.
                double qx = Math.Abs(px) - innerHalfW;
                double qy = Math.Abs(py) - innerHalfH;
                double outX = Math.Max(qx, 0.0);
                double outY = Math.Max(qy, 0.0);
                double outLen = Math.Sqrt(outX * outX + outY * outY);
                double inDist = Math.Min(Math.Max(qx, qy), 0.0);
                double sdf = outLen + inDist - radius;

                // Depth inside the shape from the border (0 at border, positive inward)
                double depth = Math.Max(0.0, -sdf);

                double dx = 0.0;
                double dy = 0.0;
                double edgeMask = 0.0;

                if (depth < bezelWidth)
                {
                    // Smooth bevel factor: 1.0 near border, 0.0 at bezel interior boundary
                    double t = 1.0 - (depth / bezelWidth);
                    double strength = Math.Pow(t, power);
                    edgeMask = strength;

                    // Compute smooth outward normal of the rounded rectangle SDF
                    double nx, ny;
                    if (qx > 0.0 || qy > 0.0)
                    {
                        double len = Math.Max(1e-5, outLen);
                        nx = Math.Sign(px) * (outX / len);
                        ny = Math.Sign(py) * (outY / len);
                    }
                    else if (qx > qy)
                    {
                        nx = Math.Sign(px);
                        ny = 0.0;
                    }
                    else
                    {
                        nx = 0.0;
                        ny = Math.Sign(py);
                    }

                    // Convex glass refracts background slightly inward along the normal
                    dx = -nx * strength;
                    dy = -ny * strength;
                }

                // Encode into BGRA32: R = dx, G = dy, B = edgeMask, A = 255
                byte r = (byte)Math.Clamp((int)Math.Round(127.5 + dx * 127.5), 0, 255);
                byte g = (byte)Math.Clamp((int)Math.Round(127.5 + dy * 127.5), 0, 255);
                byte b = (byte)Math.Clamp((int)Math.Round(edgeMask * 255.0), 0, 255);

                int idx = y * stride + x * 4;
                pixels[idx + 0] = b;
                pixels[idx + 1] = g;
                pixels[idx + 2] = r;
                pixels[idx + 3] = 255;
            }
        }

        wb.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }
}
