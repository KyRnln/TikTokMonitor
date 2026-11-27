using System.Runtime.InteropServices;
using TikTokMonitor.Models;

namespace TikTokMonitor.Services;

/// <summary>
/// Native Shell_NotifyIcon tray integration with custom GDI+ icon and TaskbarCreated recovery.
/// </summary>
public sealed class TrayService : ITrayService
{
    private const uint CallbackMessage = 0x8001;
    private readonly nint _hwnd;
    private readonly SubclassProc _callback;
    private readonly uint _taskbarCreated;
    private nint _customIcon;
    private bool _subclassed;
    private bool _disposed;
    private string _currentTip = "TikTokMonitor · TikTok 广告实时监控";

    public bool IsAvailable { get; private set; }
    public event Action? ShowRequested;
    public event Action? SettingsRequested;
    public event Action? RefreshRequested;
    public event Action? AuthorizeRequested;
    public event Action? ExitRequested;

    public TrayService(nint hwnd)
    {
        _hwnd = hwnd;
        _callback = WindowProc;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _customIcon = CreateTrayIcon();
    }

    public bool Start()
    {
        if (_disposed) return false;
        if (!_subclassed)
            _subclassed = SetWindowSubclass(_hwnd, _callback, 1, 0);
        if (!_subclassed) return false;
        var data = CreateData(_currentTip);
        IsAvailable = Shell_NotifyIcon(0, ref data); // NIM_ADD
        return IsAvailable;
    }

    public void UpdateTooltip(TodayMetrics? metrics, string? statusOverride = null)
    {
        if (_disposed || !IsAvailable) return;
        string tip;
        if (!string.IsNullOrWhiteSpace(statusOverride))
        {
            tip = $"TikTokMonitor\n{statusOverride}";
        }
        else if (metrics == null)
        {
            tip = "TikTokMonitor · 准备连接 MCP...";
        }
        else
        {
            string label = !string.IsNullOrWhiteSpace(AppSettings.Current.CustomDisplayName)
                ? AppSettings.Current.CustomDisplayName
                : (!string.IsNullOrWhiteSpace(metrics.StoreName) ? metrics.StoreName : "TikTok Ads");
            tip = $"{label}\n消耗 ${metrics.Spend:N2} · GMV ${metrics.Revenue:N2}\nROI {metrics.Roi:N2} · 订单 {metrics.Orders:N0}";
        }

        if (tip.Length > 120) tip = tip[..120];
        _currentTip = tip;
        var data = CreateData(_currentTip);
        Shell_NotifyIcon(1, ref data); // NIM_MODIFY
    }

    private NotifyIconData CreateData(string tip) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _hwnd,
        Id = 1,
        Flags = 1 | 2 | 4, // NIF_MESSAGE | NIF_ICON | NIF_TIP
        Callback = CallbackMessage,
        Icon = _customIcon != 0 ? _customIcon : LoadIcon(0, (nint)32512),
        Tip = tip,
        Info = "",
        InfoTitle = ""
    };

    private nint WindowProc(nint hwnd, uint message, nuint wParam, nint lParam,
        nuint subclassId, nuint referenceData)
    {
        if (message == _taskbarCreated)
        {
            Start();
        }
        else if (message == CallbackMessage)
        {
            uint notification = unchecked((uint)lParam.ToInt64());
            if (notification == 0x0202 || notification == 0x0203) // WM_LBUTTONUP / WM_LBUTTONDBLCLK
            {
                ShowRequested?.Invoke();
            }
            else if (notification == 0x0205) // WM_RBUTTONUP
            {
                ShowMenu();
            }
            return 0;
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        uint command = 0;
        try
        {
            AppendMenu(menu, 0, 1, "显示投放概览");
            AppendMenu(menu, 0, 2, "立即刷新数据");
            AppendMenu(menu, 0, 3, "打开设置");
            AppendMenu(menu, 0, 4, "授权 TikTok MCP");
            AppendMenu(menu, 0x0800, 0, null);
            AppendMenu(menu, 0, 5, "退出 TikTokMonitor");
            GetCursorPos(out var point);
            SetForegroundWindow(_hwnd);
            command = TrackPopupMenu(menu, 0x0100 | 0x0002, point.X, point.Y, 0, _hwnd, 0);
            PostMessage(_hwnd, 0, 0, 0);
        }
        finally { DestroyMenu(menu); }

        switch (command)
        {
            case 1: ShowRequested?.Invoke(); break;
            case 2: RefreshRequested?.Invoke(); break;
            case 3: SettingsRequested?.Invoke(); break;
            case 4: AuthorizeRequested?.Invoke(); break;
            case 5: ExitRequested?.Invoke(); break;
        }
    }

    private static nint CreateTrayIcon()
    {
        nint gdipToken = 0;
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        if (GdiplusStartup(out gdipToken, ref input, 0) != 0) return 0;

        nint bitmap = 0, graphics = 0, bgBrush = 0, cyanBrush = 0, pinkBrush = 0, whiteBrush = 0, path = 0, hIcon = 0;
        try
        {
            if (GdipCreateBitmapFromScan0(32, 32, 0, 0x26200A, 0, out bitmap) != 0) return 0;
            if (GdipGetImageGraphicsContext(bitmap, out graphics) != 0) return 0;
            GdipSetSmoothingMode(graphics, 4);

            // Dark rounded square badge with TikTok cyan & pink accents
            GdipCreatePath(0, out path);
            AddRoundRect(path, 1, 1, 30, 30, 7);
            GdipCreateSolidFill(0xFF141824, out bgBrush);
            GdipFillPath(graphics, bgBrush, path);

            // Minimalist bar chart / signal bars in TikTok colors
            GdipCreateSolidFill(0xFF25F4EE, out cyanBrush);
            GdipCreateSolidFill(0xFFFE2C55, out pinkBrush);
            GdipCreateSolidFill(0xFFFFFFFF, out whiteBrush);

            GdipFillRectangle(graphics, cyanBrush, 7f, 17f, 4.5f, 8f);
            GdipFillRectangle(graphics, whiteBrush, 13.75f, 11f, 4.5f, 14f);
            GdipFillRectangle(graphics, pinkBrush, 20.5f, 7f, 4.5f, 18f);

            GdipCreateHICONFromBitmap(bitmap, out hIcon);
            return hIcon;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (path != 0) GdipDeletePath(path);
            if (bgBrush != 0) GdipDeleteBrush(bgBrush);
            if (cyanBrush != 0) GdipDeleteBrush(cyanBrush);
            if (pinkBrush != 0) GdipDeleteBrush(pinkBrush);
            if (whiteBrush != 0) GdipDeleteBrush(whiteBrush);
            if (graphics != 0) GdipDeleteGraphics(graphics);
            if (bitmap != 0) GdipDisposeImage(bitmap);
            if (gdipToken != 0) GdiplusShutdown(gdipToken);
        }
    }

    private static void AddRoundRect(nint path, float x, float y, float w, float h, float r)
    {
        float d = r * 2f;
        GdipAddPathArc(path, x, y, d, d, 180f, 90f);
        GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
        GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
        GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
        GdipClosePathFigure(path);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var data = CreateData("");
        Shell_NotifyIcon(2, ref data); // NIM_DELETE
        IsAvailable = false;
        if (_subclassed) RemoveWindowSubclass(_hwnd, _callback, 1);
        _subclassed = false;
        if (_customIcon != 0) { DestroyIcon(_customIcon); _customIcon = 0; }
        GC.KeepAlive(_callback);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput { public uint GdiplusVersion; public nint DebugEventCallback; public int SuppressBackgroundThread; public int SuppressExternalCodecs; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(nint token);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromScan0(int w, int h, int stride, int format, nint scan0, out nint bitmap);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateHICONFromBitmap(nint bitmap, out nint hbmReturn);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int brushMode, out nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(nint path, float x, float y, float w, float h, float startAngle, float sweepAngle);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(nint graphics, nint brush, nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillRectangle(nint graphics, nint brush, float x, float y, float w, float h);
}
