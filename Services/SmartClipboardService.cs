using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.Services;

public enum SmartClipboardKind
{
    None,
    ErrorTrace,
    EnglishText,
    HexColor,
    Url
}

public sealed record SmartClipboardSuggestion(
    SmartClipboardKind Kind,
    string Title,
    string Subtitle,
    string ActionLabel,
    string RawText,
    Color AccentColor,
    string Glyph,
    string? AltCopyText = null);

/// <summary>
/// Context-aware Smart Clipboard analyzer (zero polling; driven by WM_CLIPBOARDUPDATE)
/// + Zero-dependency ISO/IEC 18004 Byte-mode QR Code renderer for instant mobile scanning of URLs.
/// </summary>
public static class SmartClipboardService
{
    private static readonly Regex UrlRegex = new(@"^https?://[^\s<>""']{4,500}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HexColorRegex = new(@"^#?([0-9A-Fa-f]{6})$", RegexOptions.Compiled);
    private static readonly Regex RgbColorRegex = new(@"^rgb\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})\s*\)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ErrorCueRegex = new(
        @"(\b(?:Unhandled\s+)?[A-Z][A-Za-z0-9]*Exception\b|\bTraceback\s*\(most\s+recent|\berror\s+CS\d{4}\b|\bTS\d{4}:|\bERR_[A-Z0-9_]+|\bTypeError:|\bReferenceError:|\bSyntaxError:|\bNullReferenceException|\bSegmentation\s+fault|failed\s+with\s+exit\s+code\s+[1-9]|^\s*at\s+[\w\.<>]+\(.*:\d+\))",
        RegexOptions.Compiled | RegexOptions.Multiline);

    public static SmartClipboardSuggestion? Analyze(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Length < 4 || trimmed.Length > 3000) return null;

        // 1. Hex or RGB color swatch
        var hexM = HexColorRegex.Match(trimmed);
        if (hexM.Success && trimmed.StartsWith('#'))
        {
            string hex = hexM.Groups[1].Value.ToUpperInvariant();
            byte r = Convert.ToByte(hex[..2], 16);
            byte g = Convert.ToByte(hex[2..4], 16);
            byte b = Convert.ToByte(hex[4..6], 16);
            string rgb = $"rgb({r}, {g}, {b})";
            return new SmartClipboardSuggestion(
                SmartClipboardKind.HexColor,
                $"#{hex}",
                rgb,
                "复制 RGB",
                trimmed,
                Color.FromRgb(r, g, b),
                "\uE790",
                AltCopyText: rgb);
        }

        var rgbM = RgbColorRegex.Match(trimmed);
        if (rgbM.Success &&
            int.TryParse(rgbM.Groups[1].Value, out int rr) && rr <= 255 &&
            int.TryParse(rgbM.Groups[2].Value, out int gg) && gg <= 255 &&
            int.TryParse(rgbM.Groups[3].Value, out int bb) && bb <= 255)
        {
            string hex = $"#{rr:X2}{gg:X2}{bb:X2}";
            return new SmartClipboardSuggestion(
                SmartClipboardKind.HexColor,
                hex,
                trimmed,
                "复制 HEX",
                trimmed,
                Color.FromRgb((byte)rr, (byte)gg, (byte)bb),
                "\uE790",
                AltCopyText: hex);
        }

        // 2. Single-line HTTP/HTTPS URL -> QR scan or Open
        if (!trimmed.Contains('\n') && UrlRegex.IsMatch(trimmed) && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            string host = uri.Host;
            return new SmartClipboardSuggestion(
                SmartClipboardKind.Url,
                "检测到链接",
                host + (uri.AbsolutePath.Length > 1 ? uri.AbsolutePath[..Math.Min(24, uri.AbsolutePath.Length)] : ""),
                "扫码",
                trimmed,
                Color.FromRgb(10, 132, 255),
                "\uE71B");
        }

        // 3. Stack trace / compiler error -> Ask AI to debug
        if (trimmed.Length >= 20 && ErrorCueRegex.IsMatch(trimmed))
        {
            string firstLine = trimmed.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "代码报错";
            if (firstLine.Length > 34) firstLine = firstLine[..34] + "…";
            return new SmartClipboardSuggestion(
                SmartClipboardKind.ErrorTrace,
                "检测到代码报错",
                firstLine,
                "问 AI 排错",
                trimmed,
                Color.FromRgb(255, 69, 58),
                "\uEBE8");
        }

        // 4. Natural English sentence/phrase -> Quick Translate
        if (trimmed.Length is >= 18 and <= 420 && !trimmed.Contains(":\\") && !trimmed.StartsWith('{') && !trimmed.StartsWith('<'))
        {
            int asciiLetters = 0, cjk = 0, codePunct = 0;
            foreach (char ch in trimmed)
            {
                if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) asciiLetters++;
                else if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
                else if (ch is '{' or '}' or ';' or '=' or '<' or '>' or '\\') codePunct++;
            }
            int wordCount = trimmed.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
            double letterRatio = asciiLetters / (double)trimmed.Length;
            if (cjk == 0 && codePunct <= 2 && wordCount >= 3 && letterRatio >= 0.62)
            {
                string preview = trimmed.Replace('\n', ' ');
                if (preview.Length > 34) preview = preview[..34] + "…";
                return new SmartClipboardSuggestion(
                    SmartClipboardKind.EnglishText,
                    "英文剪贴板",
                    preview,
                    "翻译",
                    trimmed,
                    Color.FromRgb(48, 209, 88),
                    "\uE774");
            }
        }

        return null;
    }

    // ==================== Minimal ISO/IEC 18004 Byte-Mode ECC-L QR Code Renderer (Versions 1..10) ====================
    private static readonly (int Ver, int Size, int DataCw, int EcPerBlock, int Blocks, int[] Align)[] QrVersions =
    {
        (1, 21, 19, 7, 1, Array.Empty<int>()),
        (2, 25, 34, 10, 1, new[] { 6, 18 }),
        (3, 29, 55, 15, 1, new[] { 6, 22 }),
        (4, 33, 80, 20, 1, new[] { 6, 26 }),
        (5, 37, 108, 26, 1, new[] { 6, 30 }),
        (6, 41, 136, 18, 2, new[] { 6, 34 }),
        (7, 45, 156, 20, 2, new[] { 6, 22, 38 }),
        (8, 49, 194, 24, 2, new[] { 6, 24, 42 }),
        (9, 53, 232, 30, 2, new[] { 6, 26, 46 }),
        (10, 57, 274, 18, 4, new[] { 6, 28, 50 })
    };

    public static BitmapSource? RenderQrBitmap(string text, int pixelSize = 180)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length == 0 || utf8.Length > 268) return null;

        var spec = QrVersions.FirstOrDefault(v =>
        {
            int countBits = v.Ver <= 9 ? 8 : 16;
            int neededBytes = (4 + countBits + utf8.Length * 8 + 7) / 8;
            return neededBytes <= v.DataCw;
        });
        if (spec.Ver == 0) return null;

        // 1. Encode Byte-mode bitstream + pad codewords
        var bits = new List<bool>(spec.DataCw * 8);
        void AppendBits(int val, int len)
        {
            for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0);
        }
        AppendBits(0b0100, 4); // Byte mode
        AppendBits(utf8.Length, spec.Ver <= 9 ? 8 : 16);
        foreach (byte b in utf8) AppendBits(b, 8);
        int maxBits = spec.DataCw * 8;
        for (int i = 0; i < 4 && bits.Count < maxBits; i++) bits.Add(false);
        while (bits.Count % 8 != 0) bits.Add(false);

        var dataBytes = new List<byte>(spec.DataCw);
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte b = 0;
            for (int j = 0; j < 8; j++) b = (byte)((b << 1) | (bits[i + j] ? 1 : 0));
            dataBytes.Add(b);
        }
        byte[] pads = { 0xEC, 0x11 };
        int padIdx = 0;
        while (dataBytes.Count < spec.DataCw) dataBytes.Add(pads[padIdx++ & 1]);

        // 2. Split into RS blocks (handling V10 asymmetric blocks cleanly if needed: V10-L has 2x68 + 2x69)
        int numBlocks = spec.Blocks;
        int shortLen = spec.DataCw / numBlocks;
        int longBlocks = spec.DataCw % numBlocks;
        int shortBlocks = numBlocks - longBlocks;

        var dataBlocks = new List<byte[]>(numBlocks);
        var ecBlocks = new List<byte[]>(numBlocks);
        byte[] genPoly = BuildRsGenerator(spec.EcPerBlock);
        int offset = 0;
        for (int b = 0; b < numBlocks; b++)
        {
            int len = b < shortBlocks ? shortLen : shortLen + 1;
            byte[] blk = dataBytes.GetRange(offset, len).ToArray();
            offset += len;
            dataBlocks.Add(blk);
            ecBlocks.Add(ComputeRsRemainder(blk, genPoly));
        }

        // Interleave data then EC
        var finalCw = new List<byte>(spec.DataCw + numBlocks * spec.EcPerBlock);
        int maxDataLen = shortLen + (longBlocks > 0 ? 1 : 0);
        for (int i = 0; i < maxDataLen; i++)
            for (int b = 0; b < numBlocks; b++)
                if (i < dataBlocks[b].Length) finalCw.Add(dataBlocks[b][i]);
        for (int i = 0; i < spec.EcPerBlock; i++)
            for (int b = 0; b < numBlocks; b++)
                finalCw.Add(ecBlocks[b][i]);

        // 3. Draw function patterns
        int n = spec.Size;
        bool[,] dark = new bool[n, n];
        bool[,] func = new bool[n, n];

        void SetFunc(int r, int c, bool isDark)
        {
            if (r < 0 || r >= n || c < 0 || c >= n) return;
            dark[r, c] = isDark;
            func[r, c] = true;
        }

        void DrawFinder(int tr, int tc)
        {
            for (int dr = -1; dr <= 7; dr++)
                for (int dc = -1; dc <= 7; dc++)
                {
                    int dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                    SetFunc(tr + dr, tc + dc, dist != 2 && dist != 4);
                }
        }
        DrawFinder(0, 0);
        DrawFinder(0, n - 7);
        DrawFinder(n - 7, 0);

        // Timing patterns
        for (int i = 8; i < n - 8; i++)
        {
            SetFunc(6, i, (i & 1) == 0);
            SetFunc(i, 6, (i & 1) == 0);
        }

        // Alignment patterns
        foreach (int ar in spec.Align)
        {
            foreach (int ac in spec.Align)
            {
                if (func[ar, ac]) continue;
                for (int dr = -2; dr <= 2; dr++)
                    for (int dc = -2; dc <= 2; dc++)
                        SetFunc(ar + dr, ac + dc, Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1);
            }
        }

        // Format info reservation + dark module (ECC-L + Mask 0 => 0x77C4)
        const int formatBits = 0x77C4;
        for (int i = 0; i <= 5; i++) SetFunc(8, i, ((formatBits >> (14 - i)) & 1) != 0);
        SetFunc(8, 7, ((formatBits >> 8) & 1) != 0);
        SetFunc(8, 8, ((formatBits >> 7) & 1) != 0);
        SetFunc(7, 8, ((formatBits >> 6) & 1) != 0);
        for (int i = 9; i < 15; i++) SetFunc(14 - i, 8, ((formatBits >> (14 - i)) & 1) != 0);
        for (int i = 0; i < 8; i++) SetFunc(8, n - 1 - i, ((formatBits >> i) & 1) != 0);
        for (int i = 8; i < 15; i++) SetFunc(n - 15 + i, 8, ((formatBits >> i) & 1) != 0);
        SetFunc(n - 8, 8, true);

        // Version info (Ver >= 7)
        if (spec.Ver >= 7)
        {
            int vBits = ComputeVersionBits(spec.Ver);
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((vBits >> i) & 1) != 0;
                int a = n - 11 + (i % 3);
                int b = i / 3;
                SetFunc(a, b, bit);
                SetFunc(b, a, bit);
            }
        }

        // 4. Zigzag place codewords + apply Mask 0 ((r + c) % 2 == 0)
        int bitIdx = 0;
        int totalBits = finalCw.Count * 8;
        bool upward = true;
        for (int right = n - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < n; vert++)
            {
                int r = upward ? n - 1 - vert : vert;
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j;
                    if (func[r, c]) continue;
                    bool bit = bitIdx < totalBits && (((finalCw[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0);
                    bitIdx++;
                    if (((r + c) & 1) == 0) bit = !bit; // Mask 0
                    dark[r, c] = bit;
                }
            }
            upward = !upward;
        }

        // 5. Render crisp sharp-edged BGRA bitmap with 2-module quiet zone
        const int quiet = 2;
        int totalMods = n + quiet * 2;
        int scale = Math.Max(2, pixelSize / totalMods);
        int imgPx = totalMods * scale;
        byte[] pixels = new byte[imgPx * imgPx * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 248; pixels[i + 1] = 248; pixels[i + 2] = 250; pixels[i + 3] = 255; // Soft Apple white
        }
        for (int r = 0; r < n; r++)
        {
            for (int c = 0; c < n; c++)
            {
                if (!dark[r, c]) continue;
                int y0 = (r + quiet) * scale;
                int x0 = (c + quiet) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int rowOff = (y0 + dy) * imgPx * 4;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        int p = rowOff + (x0 + dx) * 4;
                        pixels[p] = 14; pixels[p + 1] = 14; pixels[p + 2] = 16; pixels[p + 3] = 255;
                    }
                }
            }
        }

        var wb = BitmapSource.Create(imgPx, imgPx, 96, 96, PixelFormats.Bgra32, null, pixels, imgPx * 4);
        wb.Freeze();
        return wb;
    }

    private static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static byte[] BuildRsGenerator(int degree)
    {
        byte[] result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMul(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return result;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] gen)
    {
        byte[] rem = new byte[gen.Length];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, rem.Length - 1);
            rem[^1] = 0;
            for (int i = 0; i < gen.Length; i++)
                rem[i] ^= GfMul(gen[i], factor);
        }
        return rem;
    }

    private static int ComputeVersionBits(int ver)
    {
        int rem = ver;
        for (int i = 0; i < 12; i++)
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        return (ver << 12) | rem;
    }
}
