using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using TikTokMonitor.Models;

namespace TikTokMonitor.Services;

/// <summary>
/// Layered GDI+ Win32 taskbar widget faithful to rapoo-tray-main/src/taskbar_bar.cpp:
/// - Transparent by default, blends seamlessly into Windows 11 taskbar with soft hover pill
/// - 3-position smart placement (Left / Center / Right), DPI-aware, Light/Dark theme & Accent reactive
/// - Fullscreen game/video auto-hide, TaskbarCreated recovery, and 1s heartbeat watchdog
/// </summary>
public sealed class TaskbarBarService : IDisposable
{
    private const int WsExToolwindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopmost = 0x00000008;
    private const int WsExLayered = 0x00080000;
    private const int WsPopup = unchecked((int)0x80000000);

    private const uint WmDestroy = 0x0002;
    private const uint WmPaint = 0x000F;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmSettingChange = 0x001A;
    private const uint WmSetCursor = 0x0020;
    private const uint WmTimer = 0x0113;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmMouseLeave = 0x02A3;
    private const uint WmDwmColorizationColorChanged = 0x0320;
    private const uint WmThemeChanged = 0x031A;

    private const uint TimerUpdatePos = 2001;
    private const int GwlHwndParent = -8;
    private const uint UlwAlpha = 2;
    private const uint TmeLeave = 2;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    private readonly WndProc _wndProc;
    private readonly uint _taskbarCreated;
    private readonly Microsoft.UI.Xaml.DispatcherTimer _watchdog = new() { Interval = TimeSpan.FromSeconds(1) };

    private nint _gdipToken;
    private nint _hwnd;
    private bool _classRegistered;
    private bool _disposed;
    private bool _isHover;
    private bool _inGameMode;

    private int _lastPosX = -9999;
    private int _lastPosY = -9999;
    private int _lastPillW;
    private int _lastPillH;
    private bool _lastDark = true;

    private TodayMetrics? _metrics;
    private string? _statusText;
    private bool _isWarningState;

    public event Action? Clicked;
    public event Action? RightClicked;

    public bool IsAvailable => _hwnd != 0 && IsWindow(_hwnd);

    public (int Left, int Top, int Right, int Bottom) Bounds
    {
        get
        {
            if (_hwnd != 0 && IsWindow(_hwnd) && GetWindowRect(_hwnd, out var r))
                return (r.Left, r.Top, r.Right, r.Bottom);
            return (0, 0, 0, 0);
        }
    }

    public TaskbarBarService()
    {
        _wndProc = WindowProc;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");

        var gdipInput = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref gdipInput, 0);

        AppSettings.Current.AppearanceChanged += OnAppearanceChanged;

        EnsureBarWindowCreated();
        if (AppSettings.Current.ShowTaskbarBar)
            RepaintBar();
        else if (_hwnd != 0)
            ShowWindow(_hwnd, SwHide);

        _watchdog.Tick += (_, _) => CheckAndEnsureVisible();
        _watchdog.Start();
    }

    private void OnAppearanceChanged()
    {
        if (_disposed) return;
        if (!AppSettings.Current.ShowTaskbarBar)
        {
            if (_hwnd != 0 && IsWindow(_hwnd)) ShowWindow(_hwnd, SwHide);
            return;
        }
        Invalidate();
    }

    public void Update(TodayMetrics metrics)
    {
        _metrics = metrics;
        _statusText = null;
        _isWarningState = false;
        if (AppSettings.Current.ShowTaskbarBar && !_inGameMode)
            RepaintBar();
    }

    public void UpdateStatus(string text, bool isWarning = false)
    {
        _statusText = text;
        _isWarningState = isWarning;
        if (AppSettings.Current.ShowTaskbarBar && !_inGameMode)
            RepaintBar();
    }

    public void Invalidate()
    {
        if (!AppSettings.Current.ShowTaskbarBar || _inGameMode) return;
        if (!IsAvailable) EnsureBarWindowCreated();
        _lastPosX = -9999;
        _lastPosY = -9999;
        RepaintBar();
    }

    private void EnsureBarWindowCreated()
    {
        if (_disposed) return;
        if (_hwnd != 0 && IsWindow(_hwnd)) return;

        nint hInst = GetModuleHandle(null);
        if (!_classRegistered)
        {
            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = _wndProc,
                hInstance = hInst,
                lpszClassName = "TikTokMonitor.TaskbarBar",
                hCursor = LoadCursor(0, (nint)32649) // IDC_HAND
            };
            RegisterClassEx(ref wc);
            _classRegistered = true;
        }

        nint taskbar = FindWindow("Shell_TrayWnd", null);
        _hwnd = CreateWindowEx(
            WsExTopmost | WsExToolwindow | WsExLayered | WsExNoActivate,
            "TikTokMonitor.TaskbarBar",
            "TikTokMonitor.TaskbarBar",
            WsPopup,
            0, 0, 215, 32,
            taskbar, 0, hInst, 0);

        if (_hwnd != 0)
        {
            _lastPosX = -9999;
            _lastPosY = -9999;
            _lastPillW = 0;
            _lastPillH = 0;
            SetTimer(_hwnd, TimerUpdatePos, 1000, 0);
        }
    }

    private void CheckAndEnsureVisible()
    {
        if (_disposed) return;
        if (!AppSettings.Current.ShowTaskbarBar)
        {
            if (_hwnd != 0 && IsWindow(_hwnd) && IsWindowVisible(_hwnd))
                ShowWindow(_hwnd, SwHide);
            return;
        }

        if (_hwnd == 0 || !IsWindow(_hwnd))
        {
            EnsureBarWindowCreated();
            if (_hwnd == 0) return;
        }

        bool inGame = IsFullscreenGameActive();
        if (inGame != _inGameMode)
        {
            _inGameMode = inGame;
            if (_inGameMode)
            {
                ShowWindow(_hwnd, SwHide);
                return;
            }
            RepaintBar();
            return;
        }
        if (_inGameMode) return;

        nint taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == 0 || !IsWindow(taskbar)) return;

        if (GetWindowLongPtr(_hwnd, GwlHwndParent) != taskbar)
            SetWindowLongPtr(_hwnd, GwlHwndParent, taskbar);

        int dpi = GetCurrentDpi(_hwnd);
        int pillW = ScaleDpi(AppSettings.Current.TaskbarBarWidth, dpi);
        int pillH = ScaleDpi(AppSettings.Current.TaskbarBarHeight, dpi);
        if (!CalculateTaskbarPosition(pillW, pillH, dpi, out int curX, out int curY))
            return;

        bool dark = IsSystemDarkTheme();
        bool needRepaint = curX != _lastPosX || curY != _lastPosY ||
                           pillW != _lastPillW || pillH != _lastPillH ||
                           dark != _lastDark || !IsWindowVisible(_hwnd);
        if (needRepaint)
            RepaintBar();
    }

    private void RepaintBar()
    {
        if (_disposed || _gdipToken == 0) return;
        if (!AppSettings.Current.ShowTaskbarBar || _inGameMode) return;
        if (_hwnd == 0 || !IsWindow(_hwnd)) EnsureBarWindowCreated();
        if (_hwnd == 0 || !IsWindow(_hwnd)) return;

        int dpi = GetCurrentDpi(_hwnd);
        int pillW = ScaleDpi(AppSettings.Current.TaskbarBarWidth, dpi);
        int pillH = ScaleDpi(AppSettings.Current.TaskbarBarHeight, dpi);

        if (!CalculateTaskbarPosition(pillW, pillH, dpi, out int posX, out int posY))
        {
            _lastPosX = -9999;
            _lastPosY = -9999;
            ShowWindow(_hwnd, SwHide);
            return;
        }

        nint hdcScreen = GetDC(0);
        nint memDC = CreateCompatibleDC(hdcScreen);
        var bmi = new BitmapInfo
        {
            bmiHeader = new BitmapInfoHeader
            {
                biSize = Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = pillW,
                biHeight = -pillH, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        nint hbm = CreateDIBSection(memDC, ref bmi, 0, out nint pvBits, 0, 0);
        if (hbm == 0 || pvBits == 0)
        {
            DeleteDC(memDC);
            ReleaseDC(0, hdcScreen);
            return;
        }

        nint oldBmp = SelectObject(memDC, hbm);
        bool isDark = IsSystemDarkTheme();
        uint accentArgb = GetSystemAccentArgb(isDark);

        DrawContent(memDC, pillW, pillH, dpi, isDark, accentArgb);

        var ptSrc = new Point { X = 0, Y = 0 };
        var sizeWnd = new Size { cx = pillW, cy = pillH };
        var bf = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        var ptDst = new Point { X = posX, Y = posY };

        UpdateLayeredWindow(_hwnd, hdcScreen, ref ptDst, ref sizeWnd, memDC, ref ptSrc, 0, ref bf, UlwAlpha);

        _lastPosX = posX;
        _lastPosY = posY;
        _lastPillW = pillW;
        _lastPillH = pillH;
        _lastDark = isDark;

        if (!IsWindowVisible(_hwnd))
            ShowWindow(_hwnd, SwShowNoActivate);

        SelectObject(memDC, oldBmp);
        DeleteObject(hbm);
        DeleteDC(memDC);
        ReleaseDC(0, hdcScreen);
    }

    private void DrawContent(nint memDC, int pillW, int pillH, int dpi, bool isDark, uint accentArgb)
    {
        if (GdipCreateFromHDC(memDC, out nint g) != 0) return;

        try
        {
            GdipSetSmoothingMode(g, 4); // AntiAlias
            GdipSetTextRenderingHint(g, 3); // AntiAliasGridFit
            GdipGraphicsClear(g, 0x00000000);

            int S(int v) => ScaleDpi(v, dpi);
            var cfg = AppSettings.Current;

            // 1. Soft hover pill background (transparent by default)
            if (_isHover)
            {
                uint hoverColor = isDark ? 0x18FFFFFFu : 0x10000000u;
                FillRoundRect(g, 0.5f, 0.5f, pillW - 1f, pillH - 1f, S(5), hoverColor);
            }

            // Colors matching rapoo-tray-main
            uint themePrimary = isDark ? 0xFFF0F4F8u : 0xFF1C2128u;
            uint barColor = cfg.TaskbarBarColorMode switch
            {
                1 => 0xFF000000u,
                2 => accentArgb,
                _ => themePrimary
            };
            uint iconColor = cfg.TaskbarBarIconColorMode switch
            {
                1 => 0xFF000000u,
                2 => accentArgb,
                _ => themePrimary
            };

            bool connected = _metrics != null && !_isWarningState;
            if (!connected)
            {
                barColor = (barColor & 0x00FFFFFFu) | 0x78000000u;
                iconColor = (iconColor & 0x00FFFFFFu) | 0x78000000u;
            }

            // 2. Icon layout (optional)
            int contentX, contentW;
            if (cfg.ShowTaskbarBarIcon)
            {
                int iconBox = S(cfg.TaskbarBarIconSize);
                float glyphPt = Math.Max(8f, S((int)(cfg.TaskbarBarIconSize * 0.82f + 0.5f)));
                int iconY = (pillH - iconBox) / 2 + S(cfg.TaskbarBarIconOffsetY);
                int iconX;

                if (cfg.TaskbarBarIconAlign == 1)
                {
                    contentX = S(6);
                    contentW = Math.Max(S(24), pillW - contentX - iconBox - S(8));
                    iconX = contentX + contentW + S(4);
                }
                else
                {
                    iconX = S(6);
                    contentX = iconX + iconBox + S(6);
                    contentW = Math.Max(S(24), pillW - contentX - S(6));
                }

                DrawCenteredGlyph(g, "\uE9D2", glyphPt, iconX, iconY, iconBox, iconBox, iconColor);
            }
            else
            {
                contentX = S(6);
                contentW = Math.Max(S(24), pillW - S(12));
            }

            // 3. Top text row + Bottom time-axis sparkline
            int topH = S((int)(cfg.TaskbarBarFontSize * 1.15f + 0.5f));
            int spacing = S(cfg.TaskbarBarSpacing);
            int chartH = Math.Max(S(7), pillH - topH - spacing - S(3));
            int totalContentH = topH + spacing + chartH;
            int topY = Math.Max(S(1), (pillH - totalContentH) / 2);

            float namePt = S(cfg.TaskbarBarFontSize);
            float rightPt = Math.Max(8f, S((int)(cfg.TaskbarBarFontSize * 0.95f + 0.5f)));

            string leftLabel;
            string rightLabel;
            IReadOnlyList<HourlyMetric>? series = null;

            if (_metrics == null)
            {
                leftLabel = "TikTok";
                rightLabel = string.IsNullOrWhiteSpace(_statusText) ? "连接中…" : _statusText;
            }
            else if (!string.IsNullOrWhiteSpace(_statusText) && _isWarningState)
            {
                leftLabel = !string.IsNullOrWhiteSpace(cfg.CustomDisplayName)
                    ? cfg.CustomDisplayName
                    : (!string.IsNullOrWhiteSpace(_metrics.StoreName) ? _metrics.StoreName : "TikTok");
                rightLabel = _statusText;
            }
            else
            {
                string prefix = !string.IsNullOrWhiteSpace(cfg.CustomDisplayName)
                    ? cfg.CustomDisplayName
                    : (!string.IsNullOrWhiteSpace(_metrics.StoreName) ? _metrics.StoreName : "TikTok");

                switch (cfg.TaskbarBarDisplayMode)
                {
                    case 1: // GMV + ROI
                        leftLabel = $"{prefix} ${FormatCompact(_metrics.Revenue)}";
                        rightLabel = $"ROI {_metrics.Roi:0.00}";
                        break;
                    case 2: // Spend + Orders
                        leftLabel = $"{prefix} ${FormatCompact(_metrics.Spend)}";
                        rightLabel = $"{_metrics.Orders}单";
                        break;
                    default: // Spend + ROI
                        leftLabel = $"{prefix} ${FormatCompact(_metrics.Spend)}";
                        rightLabel = $"ROI {_metrics.Roi:0.00}";
                        break;
                }

                series = _metrics.HourlyList;

                double target = Math.Max(0.5, cfg.TargetRoi);
                if (cfg.TaskbarBarColorMode == 0 && _metrics.Spend > 10m)
                {
                    if (_metrics.Roi < (decimal)(target * 0.5))
                        barColor = 0xFFE81123u; // Red
                    else if (_metrics.Roi < (decimal)(target * 0.85))
                        barColor = 0xFFFFB900u; // Amber
                }
            }

            DrawTopRow(g, contentX, topY, contentW, topH, S(2), S(4), S(24),
                leftLabel, rightLabel, namePt, rightPt, themePrimary, barColor);

            // 4. Bottom time-axis sparkline (00:00 -> current hour)
            int chartY = topY + topH + spacing;
            DrawSparkline(g, contentX, chartY, contentW, chartH, dpi, isDark, barColor, series, cfg.TaskbarBarDisplayMode);
        }
        finally
        {
            GdipDeleteGraphics(g);
        }
    }

    private static string FormatCompact(decimal val) =>
        val >= 10000m ? $"{val / 1000m:0.0}k" : $"{val:0.##}";

    private static void DrawSparkline(
        nint g, int x, int y, int w, int h, int dpi, bool isDark,
        uint lineArgb, IReadOnlyList<HourlyMetric>? series, int displayMode)
    {
        if (w <= 4 || h <= 3) return;

        // Subtle time-axis baseline
        uint axisColor = isDark ? 0x28FFFFFFu : 0x18000000u;
        float axisY = y + h - 0.5f;
        if (GdipCreatePen1(axisColor, Math.Max(1f, dpi / 96f), 2, out nint axisPen) == 0)
        {
            GdipDrawLine(g, axisPen, x, axisY, x + w, axisY);
            GdipDeletePen(axisPen);
        }

        if (series == null || series.Count == 0) return;

        var values = new double[series.Count];
        double min = double.MaxValue, max = double.MinValue;
        for (int i = 0; i < series.Count; i++)
        {
            double v = displayMode switch
            {
                1 => (double)series[i].Revenue,
                2 => series[i].Orders,
                _ => (double)series[i].Roi
            };
            values[i] = v;
            if (v < min) min = v;
            if (v > max) max = v;
        }

        if (max <= 0) return;
        double floor = 0;
        double span = Math.Max(0.01, max - floor);

        float padY = Math.Max(1.5f, dpi / 96f * 1.5f);
        float usableH = Math.Max(2f, h - padY * 2f);
        int count = values.Length;

        var pts = new (float X, float Y)[count];
        for (int i = 0; i < count; i++)
        {
            float px = count == 1 ? x + w * 0.5f : x + (float)i / (count - 1) * (w - 2f) + 1f;
            float norm = (float)((values[i] - floor) / span);
            float py = y + padY + usableH * (1f - Math.Clamp(norm, 0f, 1f));
            pts[i] = (px, py);
        }

        if (count >= 2)
        {
            // Area fill under polyline
            uint fillArgb = (lineArgb & 0x00FFFFFFu) | 0x38000000u;
            if (GdipCreatePath(0, out nint areaPath) == 0)
            {
                GdipAddPathLine(areaPath, pts[0].X, y + h - 1f, pts[0].X, pts[0].Y);
                for (int i = 1; i < count; i++)
                    GdipAddPathLine(areaPath, pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y);
                GdipAddPathLine(areaPath, pts[^1].X, pts[^1].Y, pts[^1].X, y + h - 1f);
                GdipClosePathFigure(areaPath);
                if (GdipCreateSolidFill(fillArgb, out nint fillBrush) == 0)
                {
                    GdipFillPath(g, fillBrush, areaPath);
                    GdipDeleteBrush(fillBrush);
                }
                GdipDeletePath(areaPath);
            }

            // Crisp anti-aliased polyline
            if (GdipCreatePath(0, out nint linePath) == 0)
            {
                for (int i = 1; i < count; i++)
                    GdipAddPathLine(linePath, pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y);
                if (GdipCreatePen1(lineArgb, Math.Max(1.4f, 1.4f * dpi / 96f), 2, out nint pen) == 0)
                {
                    GdipSetPenLineJoin(pen, 2); // LineJoinRound
                    GdipSetPenStartCap(pen, 2); // LineCapRound
                    GdipSetPenEndCap(pen, 2);
                    GdipDrawPath(g, pen, linePath);
                    GdipDeletePen(pen);
                }
                GdipDeletePath(linePath);
            }
        }

        // Latest hour indicator dot
        float dotR = Math.Max(1.6f, 1.6f * dpi / 96f);
        if (GdipCreateSolidFill(lineArgb, out nint dotBrush) == 0)
        {
            GdipFillEllipse(g, dotBrush, pts[^1].X - dotR, pts[^1].Y - dotR, dotR * 2f, dotR * 2f);
            GdipDeleteBrush(dotBrush);
        }
    }

    private static void DrawCenteredGlyph(nint g, string glyph, float sizePx, float x, float y, float w, float h, uint argb)
    {
        nint family = CreateFontFamilyWithFallback("Segoe Fluent Icons", "Segoe MDL2 Assets", "Segoe UI");
        if (family == 0) return;

        nint font = 0, sf = 0, brush = 0;
        try
        {
            GdipCreateFont(family, sizePx, 0, 2, out font);
            GdipCreateStringFormat(0, 0, out sf);
            GdipSetStringFormatAlign(sf, 1);
            GdipSetStringFormatLineAlign(sf, 1);
            GdipCreateSolidFill(argb, out brush);
            var rc = new RectF { X = x, Y = y, Width = w, Height = h };
            GdipDrawString(g, glyph, glyph.Length, font, ref rc, sf, brush);
        }
        finally
        {
            if (brush != 0) GdipDeleteBrush(brush);
            if (sf != 0) GdipDeleteStringFormat(sf);
            if (font != 0) GdipDeleteFont(font);
            GdipDeleteFontFamily(family);
        }
    }

    private static void DrawTopRow(
        nint g, int contentX, int topY, int contentW, int topH,
        int padRight, int gap, int minNameW,
        string leftLabel, string rightLabel,
        float namePt, float rightPt, uint nameArgb, uint rightArgb)
    {
        nint family = CreateFontFamilyWithFallback("Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI");
        if (family == 0) return;

        nint nameFont = 0, rightFont = 0, sfLeft = 0, sfRight = 0, nameBrush = 0, rightBrush = 0;
        try
        {
            GdipCreateFont(family, namePt, 0, 2, out nameFont);
            GdipCreateFont(family, rightPt, 1, 2, out rightFont); // Bold
            GdipCreateStringFormat(0, 0, out sfLeft);
            GdipSetStringFormatAlign(sfLeft, 0);
            GdipSetStringFormatLineAlign(sfLeft, 1);
            GdipSetStringFormatTrimming(sfLeft, 3); // EllipsisCharacter
            GdipSetStringFormatFlags(sfLeft, 0x1000); // NoWrap

            GdipCreateStringFormat(0, 0, out sfRight);
            GdipSetStringFormatAlign(sfRight, 2);
            GdipSetStringFormatLineAlign(sfRight, 1);
            GdipSetStringFormatFlags(sfRight, 0x1000);

            var measureRc = new RectF { X = 0, Y = 0, Width = 1000, Height = topH };
            GdipMeasureString(g, rightLabel, rightLabel.Length, rightFont, ref measureRc, sfRight, out var rightBound, out _, out _);
            float rightW = rightBound.Width + padRight;
            float nameW = Math.Max(minNameW, contentW - rightW - gap);

            GdipCreateSolidFill(nameArgb, out nameBrush);
            var nameRc = new RectF { X = contentX, Y = topY, Width = nameW, Height = topH };
            GdipDrawString(g, leftLabel, leftLabel.Length, nameFont, ref nameRc, sfLeft, nameBrush);

            GdipCreateSolidFill(rightArgb, out rightBrush);
            var rightRc = new RectF { X = contentX + contentW - rightW, Y = topY, Width = rightW, Height = topH };
            GdipDrawString(g, rightLabel, rightLabel.Length, rightFont, ref rightRc, sfRight, rightBrush);
        }
        finally
        {
            if (rightBrush != 0) GdipDeleteBrush(rightBrush);
            if (nameBrush != 0) GdipDeleteBrush(nameBrush);
            if (sfRight != 0) GdipDeleteStringFormat(sfRight);
            if (sfLeft != 0) GdipDeleteStringFormat(sfLeft);
            if (rightFont != 0) GdipDeleteFont(rightFont);
            if (nameFont != 0) GdipDeleteFont(nameFont);
            GdipDeleteFontFamily(family);
        }
    }

    private static void FillRoundRect(nint g, float x, float y, float w, float h, float r, uint argb)
    {
        if (w <= 0 || h <= 0) return;
        float d = Math.Min(r * 2f, Math.Min(w, h));
        if (GdipCreatePath(0, out nint path) != 0) return;
        nint brush = 0;
        try
        {
            GdipAddPathArc(path, x, y, d, d, 180f, 90f);
            GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
            GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
            GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
            GdipClosePathFigure(path);
            GdipCreateSolidFill(argb, out brush);
            GdipFillPath(g, brush, path);
        }
        finally
        {
            if (brush != 0) GdipDeleteBrush(brush);
            GdipDeletePath(path);
        }
    }

    private static nint CreateFontFamilyWithFallback(params string[] names)
    {
        foreach (var n in names)
        {
            if (GdipCreateFontFamilyFromName(n, 0, out nint fam) == 0 && fam != 0)
                return fam;
        }
        return 0;
    }

    private static bool CalculateTaskbarPosition(int pillW, int pillH, int dpi, out int outX, out int outY)
    {
        outX = 0;
        outY = 0;
        int S(int v) => ScaleDpi(v, dpi);

        nint taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == 0 || !IsWindow(taskbar) || !IsWindowVisible(taskbar)) return false;

        GetWindowRect(taskbar, out var rcTaskbar);
        if (rcTaskbar.Right <= rcTaskbar.Left || rcTaskbar.Bottom <= rcTaskbar.Top) return false;

        Rect rcTray = default, rcStart = default, rcTasks = default;
        nint tray = FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        if (tray != 0 && IsWindow(tray)) GetWindowRect(tray, out rcTray);

        nint start = FindWindowEx(taskbar, 0, "Start", null);
        if (start != 0 && IsWindow(start)) GetWindowRect(start, out rcStart);

        nint rebar = FindWindowEx(taskbar, 0, "ReBarWindow32", null);
        if (rebar != 0 && IsWindow(rebar)) GetWindowRect(rebar, out rcTasks);
        else
        {
            nint taskSw = FindWindowEx(taskbar, 0, "MSTaskSwWClass", null);
            if (taskSw != 0 && IsWindow(taskSw)) GetWindowRect(taskSw, out rcTasks);
        }

        int taskbarW = rcTaskbar.Right - rcTaskbar.Left;
        int taskbarH = rcTaskbar.Bottom - rcTaskbar.Top;
        int pos = AppSettings.Current.TaskbarBarPosition;
        int posX, posY;

        if (taskbarW >= taskbarH)
        {
            posY = rcTaskbar.Top + (taskbarH - pillH) / 2 + S(AppSettings.Current.TaskbarBarOffsetY);

            int clusterLeft = rcTaskbar.Right;
            int clusterRight = rcTaskbar.Left;
            bool hasCluster = false;

            if (rcStart.Right > rcStart.Left)
            {
                clusterLeft = Math.Min(clusterLeft, rcStart.Left);
                clusterRight = Math.Max(clusterRight, rcStart.Right);
                hasCluster = true;
            }
            if (rcTasks.Right > rcTasks.Left)
            {
                clusterLeft = Math.Min(clusterLeft, rcTasks.Left);
                clusterRight = Math.Max(clusterRight, rcTasks.Right);
                hasCluster = true;
            }

            int trayLeft = rcTaskbar.Right - S(160);
            if (rcTray.Right > rcTray.Left && rcTray.Left > rcTaskbar.Left && rcTray.Left < rcTaskbar.Right)
                trayLeft = rcTray.Left;

            int leftBoundary = rcTaskbar.Left + S(12);
            int rightBoundary = trayLeft - S(6);

            if (pos == 0) // Left
            {
                if (hasCluster && clusterLeft < rcTaskbar.Left + S(80))
                    posX = clusterRight + S(8);
                else
                {
                    posX = leftBoundary;
                    if (hasCluster && posX + pillW > clusterLeft - S(8))
                        posX = clusterLeft - pillW - S(8);
                }
                if (posX < leftBoundary) posX = leftBoundary;
            }
            else if (pos == 1) // Center
            {
                if (hasCluster && clusterLeft > rcTaskbar.Left + S(200))
                {
                    int leftFreeW = (clusterLeft - S(8)) - leftBoundary;
                    if (leftFreeW >= pillW)
                        posX = leftBoundary + (leftFreeW - pillW) / 2;
                    else
                    {
                        int rightFreeW = rightBoundary - (clusterRight + S(8));
                        posX = clusterRight + S(8) + Math.Max(0, (rightFreeW - pillW) / 2);
                    }
                }
                else
                {
                    int deadCenter = rcTaskbar.Left + (taskbarW - pillW) / 2;
                    if (hasCluster && deadCenter < clusterRight + S(8)) deadCenter = clusterRight + S(8);
                    if (deadCenter + pillW > rightBoundary) deadCenter = rightBoundary - pillW;
                    posX = deadCenter;
                }
            }
            else // Right (default)
            {
                posX = rightBoundary - pillW;
                if (hasCluster && posX < clusterRight + S(8))
                    posX = clusterRight + S(8);
            }

            if (posX + pillW > rcTaskbar.Right - S(6)) posX = rcTaskbar.Right - pillW - S(6);
            if (posX < rcTaskbar.Left + S(6)) posX = rcTaskbar.Left + S(6);
        }
        else
        {
            posX = rcTaskbar.Left + (taskbarW - pillW) / 2;
            if (pos == 0) posY = rcTaskbar.Top + S(8);
            else if (pos == 1) posY = rcTaskbar.Top + (taskbarH - pillH) / 2;
            else
            {
                int trayTop = rcTray.Top > rcTaskbar.Top && rcTray.Top < rcTaskbar.Bottom ? rcTray.Top : rcTaskbar.Bottom - S(160);
                posY = Math.Max(rcTaskbar.Top + S(8), trayTop - pillH - S(4));
            }
        }

        outX = posX;
        outY = posY;
        return true;
    }

    private bool IsFullscreenGameActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out int quns) == 0 && quns == 3) // QUNS_RUNNING_D3D_FULL_SCREEN
                return true;

            nint hFore = GetForegroundWindow();
            nint hTaskbar = FindWindow("Shell_TrayWnd", null);
            if (hFore == 0 || hFore == GetDesktopWindow() || hFore == GetShellWindow() || hFore == _hwnd || hFore == hTaskbar)
                return false;

            var sb = new System.Text.StringBuilder(128);
            GetClassName(hFore, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("MultitaskingViewFrame", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("ForegroundStaging", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase))
                return false;

            GetWindowThreadProcessId(hFore, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId) return false;

            try
            {
                using var proc = Process.GetProcessById((int)pid);
                string exe = proc.ProcessName;
                if (exe.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                    exe.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                    exe.Equals("SearchApp", StringComparison.OrdinalIgnoreCase) ||
                    exe.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    exe.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    exe.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
                    exe.Equals("Taskmgr", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch { }

            if (GetWindowRect(hFore, out var rcApp))
            {
                nint hMon = MonitorFromWindow(hFore, 1);
                var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    if (rcApp.Left <= mi.rcMonitor.Left && rcApp.Top <= mi.rcMonitor.Top &&
                        rcApp.Right >= mi.rcMonitor.Right && rcApp.Bottom >= mi.rcMonitor.Bottom)
                    {
                        if (hTaskbar != 0 && IsWindow(hTaskbar) && IsWindowVisible(hTaskbar) && GetWindowRect(hTaskbar, out var rcTb))
                        {
                            if (rcApp.Left > rcTb.Left || rcApp.Top > rcTb.Top || rcApp.Right < rcTb.Right || rcApp.Bottom < rcTb.Bottom)
                                return false;
                        }
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == _taskbarCreated)
        {
            Invalidate();
            return 0;
        }
        switch (msg)
        {
            case WmEraseBkgnd:
                return 1;
            case WmPaint:
                BeginPaint(hwnd, out var ps);
                EndPaint(hwnd, ref ps);
                return 0;
            case WmTimer when wParam == TimerUpdatePos:
                CheckAndEnsureVisible();
                return 0;
            case WmMouseMove:
                if (!_isHover)
                {
                    _isHover = true;
                    RepaintBar();
                    var tme = new TrackMouseEventStruct { cbSize = (uint)Marshal.SizeOf<TrackMouseEventStruct>(), dwFlags = TmeLeave, hwndTrack = hwnd };
                    TrackMouseEvent(ref tme);
                }
                return 0;
            case WmMouseLeave:
                if (_isHover)
                {
                    _isHover = false;
                    RepaintBar();
                }
                return 0;
            case WmSetCursor:
                SetCursor(LoadCursor(0, (nint)32649));
                return 1;
            case WmLButtonUp:
                Clicked?.Invoke();
                return 0;
            case WmRButtonUp:
                RightClicked?.Invoke();
                return 0;
            case WmDwmColorizationColorChanged:
            case WmSettingChange:
            case WmThemeChanged:
                RepaintBar();
                return 0;
            case WmDestroy:
                KillTimer(hwnd, TimerUpdatePos);
                _hwnd = 0;
                return 0;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            if (key?.GetValue("SystemUsesLightTheme") is int sys) return sys == 0;
            if (key?.GetValue("AppsUseLightTheme") is int app) return app == 0;
        }
        catch { }
        return true;
    }

    private static uint GetSystemAccentArgb(bool isDark)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", false);
            if (key?.GetValue("AccentPalette") is byte[] pal && pal.Length >= 28)
            {
                int idx = isDark ? 2 : 3;
                return 0xFF000000u | ((uint)pal[idx * 4 + 0] << 16) | ((uint)pal[idx * 4 + 1] << 8) | pal[idx * 4 + 2];
            }
        }
        catch { }
        return isDark ? 0xFF60CDFFu : 0xFF0078D7u;
    }

    private static int GetCurrentDpi(nint hwnd)
    {
        uint d = hwnd != 0 ? GetDpiForWindow(hwnd) : 96;
        return d > 0 ? (int)d : 96;
    }

    private static int ScaleDpi(int val, int dpi) => (int)Math.Round(val * dpi / 96.0);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppSettings.Current.AppearanceChanged -= OnAppearanceChanged;
        _watchdog.Stop();
        if (_hwnd != 0 && IsWindow(_hwnd))
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        if (_gdipToken != 0)
        {
            GdiplusShutdown(_gdipToken);
            _gdipToken = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx { public uint cbSize, style; public WndProc lpfnWndProc; public int cbClsExtra, cbWndExtra; public nint hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public nint hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Size { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct Paint { public nint hdc; public int fErase; public Rect rcPaint; public int fRestore, fIncUpdate; public nint r1, r2, r3, r4; }
    [StructLayout(LayoutKind.Sequential)] private struct TrackMouseEventStruct { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int cbSize; public Rect rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public BitmapInfoHeader bmiHeader; public uint bmiColors; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint GdiplusVersion; public nint DebugEventCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }
    [StructLayout(LayoutKind.Sequential)] private struct RectF { public float X, Y, Width, Height; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WndClassEx c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint child, string cls, string? name);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint ms, nint callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect r);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wp, nint lp);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint hwnd, out Paint ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint hwnd, ref Paint ps);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref Point pptDst, ref Size psize, nint hdcSrc, ref Point pptSrc, uint crKey, ref BlendFunction pblend, uint dwFlags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TrackMouseEventStruct lpEventTrack);
    [DllImport("user32.dll")] private static extern nint LoadCursor(nint hInstance, nint lpCursorName);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint hCursor);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, System.Text.StringBuilder buf, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfo lpmi);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int pquns);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);

    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BitmapInfo pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);

    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(nint token);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFromHDC(nint hdc, out nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetTextRenderingHint(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipGraphicsClear(nint graphics, uint color);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int brushMode, out nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(nint path, float x, float y, float w, float h, float startAngle, float sweepAngle);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathLine(nint path, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(nint graphics, nint brush, nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillEllipse(nint graphics, nint brush, float x, float y, float width, float height);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint color, float width, int unit, out nint pen);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(nint pen);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenLineJoin(nint pen, int lineJoin);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenStartCap(nint pen, int cap);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPenEndCap(nint pen, int cap);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawLine(nint graphics, nint pen, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(nint graphics, nint pen, nint path);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, nint fontCollection, out nint fontFamily);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(nint fontFamily);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFont(nint fontFamily, float emSize, int style, int unit, out nint font);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFont(nint font);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateStringFormat(int formatAttributes, int language, out nint format);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteStringFormat(nint format);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatAlign(nint format, int align);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatLineAlign(nint format, int align);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatTrimming(nint format, int trimming);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatFlags(nint format, int flags);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(nint graphics, string text, int length, nint font, ref RectF layoutRect, nint stringFormat, nint brush);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipMeasureString(nint graphics, string text, int length, nint font, ref RectF layoutRect, nint stringFormat, out RectF boundingBox, out int codepointsFitted, out int linesFilled);
}
