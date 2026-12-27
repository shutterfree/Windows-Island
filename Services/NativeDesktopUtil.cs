using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.Services;

public sealed record MonitorDescriptor(
    IntPtr Handle,
    string DeviceName,
    Rectangle Bounds,
    Rectangle WorkingArea,
    bool IsPrimary);

public sealed record NativePowerStatus(
    bool IsAcOnline,
    bool HasBattery,
    int BatteryPercent);

/// <summary>
/// Zero-WinForms / Zero-WMI Win32 desktop primitives:
/// - Display monitor enumeration (replaces System.Windows.Forms.Screen)
/// - System power/battery query (replaces System.Windows.Forms.SystemInformation.PowerStatus)
/// - Native LCD IOCTL + DDC/CI brightness control (replaces System.Management WMI)
/// - Native GDI BitBlt + WPF WIC JPEG encoder (replaces System.Drawing.Common Bitmap/Graphics)
/// - Native Win32 Shell_NotifyIconW + TrackPopupMenuEx tray icon (replaces System.Windows.Forms.NotifyIcon)
/// Eliminates ~21 MB of System.Windows.Forms* assemblies and WMI runtime overhead.
/// </summary>
public static class NativeDesktopUtil
{
    private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const int SRCCOPY = 0x00CC0020;

    // LCD Display Brightness IOCTLs (native Win32 kernel interface, 0 WMI overhead)
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS = 0x00230498;
    private const uint IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS = 0x0023049C;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAY_BRIGHTNESS
    {
        public byte ucDisplayPolicy; // 1=AC, 2=DC, 3=Both
        public byte ucACBrightness;
        public byte ucDCBrightness;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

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

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    public static IReadOnlyList<MonitorDescriptor> GetAllMonitors()
    {
        var list = new List<MonitorDescriptor>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var info = ReadMonitorInfo(hMon);
                if (info != null) list.Add(info);
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        if (list.Count == 0)
        {
            int w = Math.Max(800, (int)SystemParameters.PrimaryScreenWidth);
            int h = Math.Max(600, (int)SystemParameters.PrimaryScreenHeight);
            list.Add(new MonitorDescriptor(IntPtr.Zero, "DISPLAY1", new Rectangle(0, 0, w, h), new Rectangle(0, 0, w, h), true));
        }
        return list;
    }

    public static MonitorDescriptor GetPrimaryMonitor()
    {
        var all = GetAllMonitors();
        return all.FirstOrDefault(m => m.IsPrimary) ?? all[0];
    }

    public static MonitorDescriptor GetMonitorFromPoint(int x, int y)
    {
        try
        {
            IntPtr hMon = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero)
            {
                var info = ReadMonitorInfo(hMon);
                if (info != null) return info;
            }
        }
        catch { }
        return GetPrimaryMonitor();
    }

    private static MonitorDescriptor? ReadMonitorInfo(IntPtr hMon)
    {
        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfo(hMon, ref mi)) return null;
        var b = Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
        var w = Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        return new MonitorDescriptor(hMon, mi.szDevice ?? "", b, w, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0);
    }

    public static NativePowerStatus GetPowerStatus()
    {
        try
        {
            if (GetSystemPowerStatus(out var st))
            {
                bool hasBat = (st.BatteryFlag & 128) == 0 && st.BatteryLifePercent <= 100;
                int pct = hasBat ? Math.Clamp((int)st.BatteryLifePercent, 0, 100) : -1;
                return new NativePowerStatus(st.ACLineStatus == 1, hasBat, pct);
            }
        }
        catch { }
        return new NativePowerStatus(true, false, -1);
    }

    public static int GetMonitorBrightness()
    {
        // Tier 1: Native laptop built-in LCD IOCTL (<1ms, zero WMI/System.Management!)
        IntPtr hLcd = CreateFile(@"\\.\LCD", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (hLcd != IntPtr.Zero && hLcd != new IntPtr(-1))
        {
            try
            {
                int sz = Marshal.SizeOf<DISPLAY_BRIGHTNESS>();
                IntPtr ptr = Marshal.AllocHGlobal(sz);
                try
                {
                    if (DeviceIoControl(hLcd, IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS, IntPtr.Zero, 0, ptr, sz, out _, IntPtr.Zero))
                    {
                        var db = Marshal.PtrToStructure<DISPLAY_BRIGHTNESS>(ptr);
                        var pwr = GetPowerStatus();
                        byte val = pwr.IsAcOnline ? db.ucACBrightness : db.ucDCBrightness;
                        return Math.Clamp((int)val, 0, 100);
                    }
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
            finally { CloseHandle(hLcd); }
        }

        // Tier 2: DDC/CI via dxva2.dll for external desktop monitors
        try
        {
            IntPtr hMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
            if (hMon != IntPtr.Zero && GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
            {
                var arr = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
                {
                    try
                    {
                        if (GetMonitorBrightness(arr[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                            return Math.Clamp((int)Math.Round((cur - min) * 100.0 / (max - min)), 0, 100);
                    }
                    finally { DestroyPhysicalMonitors(count, arr); }
                }
            }
        }
        catch { }

        return -1;
    }

    public static bool SetMonitorBrightness(int percent)
    {
        byte clamped = (byte)Math.Clamp(percent, 0, 100);

        IntPtr hLcd = CreateFile(@"\\.\LCD", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (hLcd != IntPtr.Zero && hLcd != new IntPtr(-1))
        {
            try
            {
                var db = new DISPLAY_BRIGHTNESS { ucDisplayPolicy = 3, ucACBrightness = clamped, ucDCBrightness = clamped };
                int sz = Marshal.SizeOf<DISPLAY_BRIGHTNESS>();
                IntPtr ptr = Marshal.AllocHGlobal(sz);
                try
                {
                    Marshal.StructureToPtr(db, ptr, false);
                    if (DeviceIoControl(hLcd, IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS, ptr, sz, IntPtr.Zero, 0, out _, IntPtr.Zero))
                        return true;
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
            finally { CloseHandle(hLcd); }
        }

        try
        {
            IntPtr hMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
            if (hMon != IntPtr.Zero && GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
            {
                var arr = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
                {
                    try
                    {
                        if (GetMonitorBrightness(arr[0].hPhysicalMonitor, out uint min, out _, out uint max) && max > min)
                        {
                            uint target = min + (uint)Math.Round((max - min) * (clamped / 100.0));
                            return SetMonitorBrightness(arr[0].hPhysicalMonitor, target);
                        }
                    }
                    finally { DestroyPhysicalMonitors(count, arr); }
                }
            }
        }
        catch { }

        return false;
    }

    public static byte[]? CaptureScreenBgra32(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB matching WPF BitmapSource row order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            hBitmap = CreateDIBSection(memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero) return null;

            oldObj = SelectObject(memDc, hBitmap);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY))
                return null;

            byte[] pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static (byte[] JpegBytes, int Width, int Height) EncodeBgraToJpeg(
        byte[] bgraPixels, int width, int height, int maxDim = 1536, int quality = 80)
    {
        BitmapSource src = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bgraPixels, width * 4);
        if (width > maxDim || height > maxDim)
        {
            double scale = Math.Min((double)maxDim / width, (double)maxDim / height);
            src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
        }
        src.Freeze();

        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 50, 95) };
        encoder.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return (ms.ToArray(), src.PixelWidth, src.PixelHeight);
    }
}

/// <summary>
/// Lightweight zero-WinForms Windows tray icon backed directly by Shell_NotifyIconW + TrackPopupMenuEx.
/// Hooks into the existing WPF window WndProc via WM_TRAYICON so zero hidden message windows are needed.
/// </summary>
public sealed class NativeTrayIcon : IDisposable
{
    public const int WmTrayIcon = 0x8000 + 0x41; // WM_APP + 0x41

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_SMALLICON = 0x000000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativeDesktopUtil.POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    private readonly IntPtr _hwnd;
    private readonly uint _id;
    private readonly List<(string? Label, Action? Handler)> _menuItems = new();
    private IntPtr _ownedIcon;
    private bool _added;
    private bool _disposed;

    public event Action? LeftClick;
    public event Action? DoubleClick;

    public NativeTrayIcon(IntPtr hostHwnd, string tooltip, uint iconId = 1)
    {
        _hwnd = hostHwnd;
        _id = iconId;

        IntPtr hIcon = IntPtr.Zero;
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                SHGetFileInfo(exe, 0, out var shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_SMALLICON);
                if (shfi.hIcon != IntPtr.Zero)
                {
                    hIcon = shfi.hIcon;
                    _ownedIcon = shfi.hIcon;
                }
            }
        }
        catch { }

        if (hIcon == IntPtr.Zero)
            hIcon = LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION

        var nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = _id,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WmTrayIcon,
            hIcon = hIcon,
            szTip = tooltip.Length > 120 ? tooltip[..120] : tooltip
        };
        _added = Shell_NotifyIcon(NIM_ADD, ref nid);
    }

    public void AddMenuItem(string label, Action handler) => _menuItems.Add((label, handler));
    public void AddSeparator() => _menuItems.Add((null, null));

    public bool HandleWindowMessage(int msg, IntPtr lParam)
    {
        if (msg != WmTrayIcon || _disposed) return false;
        int ev = lParam.ToInt32() & 0xFFFF;
        if (ev == WM_LBUTTONUP) { LeftClick?.Invoke(); return true; }
        if (ev == WM_LBUTTONDBLCLK) { DoubleClick?.Invoke(); return true; }
        if (ev == WM_RBUTTONUP) { ShowContextMenu(); return true; }
        return false;
    }

    private void ShowContextMenu()
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;
        try
        {
            for (int i = 0; i < _menuItems.Count; i++)
            {
                var (label, _) = _menuItems[i];
                if (label == null)
                    AppendMenu(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                else
                    AppendMenu(hMenu, MF_STRING, new UIntPtr((uint)(i + 1)), label);
            }

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            if (cmd >= 1 && cmd <= _menuItems.Count)
                _menuItems[(int)cmd - 1].Handler?.Invoke();
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_added)
        {
            var nid = new NOTIFYICONDATA { cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = _hwnd, uID = _id };
            try { Shell_NotifyIcon(NIM_DELETE, ref nid); } catch { }
            _added = false;
        }
        if (_ownedIcon != IntPtr.Zero)
        {
            try { DestroyIcon(_ownedIcon); } catch { }
            _ownedIcon = IntPtr.Zero;
        }
    }
}
