using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using TikTokMonitor.Models;
using TikTokMonitor.Services;
using Windows.Graphics;
using WinRT;

namespace TikTokMonitor.Views;

internal class WindowsSystemDispatcherQueueHelper
{
    private object? _dispatcherQueueController;

    public void EnsureWindowsSystemDispatcherQueueController()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() != null)
            return;

        if (_dispatcherQueueController == null)
        {
            var options = new DispatcherQueueOptions
            {
                dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                threadType = 2,
                apartmentType = 2
            };
            CreateDispatcherQueueController(options, ref _dispatcherQueueController);
        }
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        [In] DispatcherQueueOptions options,
        [In, Out, MarshalAs(UnmanagedType.IUnknown)] ref object? dispatcherQueueController);

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        internal int dwSize;
        internal int threadType;
        internal int apartmentType;
    }
}

public sealed partial class FlyoutWindow : Window
{
    private readonly AppWindow _appWindow;
    private readonly nint _hWnd;
    private readonly TaskbarBarService _taskbarBar;
    private bool _isShowing;
    private bool _isClosing;
    private long _lastBarDismissTicks;

    private bool _isAnimRunning;
    private readonly System.Diagnostics.Stopwatch _animStopwatch = new();
    private double _animDurationMs = 240.0;
    private int _animStartX;
    private int _animStartY;
    private int _animTargetX;
    private int _animTargetY;
    private bool _animIsEntering = true;
    private double _dpiScale = 1.0;
    private int _targetX;
    private int _targetY;
    private double _animStartOpacity = 1.0;
    private nint _hTaskbar;

    private enum ChartMetric { Roi, Spend, Revenue, Orders }

    private TodayMetrics? _latestMetrics;
    private string? _latestError;
    private bool _authRequired;
    private bool _isAuthorizing;
    private bool _isStorePickerOpen;
    private readonly HashSet<ChartMetric> _visibleChartMetrics = new()
    {
        ChartMetric.Roi,
        ChartMetric.Spend,
        ChartMetric.Revenue,
        ChartMetric.Orders
    };

    private static readonly CubicEase s_enterEase = new() { EasingMode = EasingMode.EaseOut };
    private static readonly CubicEase s_exitEase = new() { EasingMode = EasingMode.EaseInOut };

    private WindowsSystemDispatcherQueueHelper? _wsdqHelper;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _configurationSource;

    private nint _mouseHook;
    private LowLevelMouseProc? _mouseProc;

    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_NCRBUTTONDOWN = 0x00A4;
    private const int WM_NCMBUTTONDOWN = 0x00A7;

    private const int GWL_STYLE = -16;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_BORDER = 0x00800000;
    private const int WS_DLGFRAME = 0x00400000;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int WS_SYSMENU = 0x00080000;

    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_TRANSIENTWINDOW = 3;

    public FlyoutWindow(TaskbarBarService taskbarBar)
    {
        _taskbarBar = taskbarBar;
        InitializeComponent();

        _hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hWnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
        }

        int backdropType = DWMSBT_TRANSIENTWINDOW;
        DwmSetWindowAttribute(_hWnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType, sizeof(int));

        ApplyBorderlessStyles();
        TrySetCustomAcrylic();

        AppSettings.Current.CardSortChanged += OnCardSortChanged;

        Activated += OnWindowActivated;
        Closed += (_, _) =>
        {
            AppSettings.Current.CardSortChanged -= OnCardSortChanged;
            UninstallMouseHook();
            StopSlideAnimation();
            _acrylicController?.Dispose();
            _acrylicController = null;
        };

        UpdateCards();
    }

    private void OnCardSortChanged() => DispatcherQueue.TryEnqueue(UpdateCards);

    public nint WindowHandle => _hWnd;

    private static Brush GetBrush(string key, Windows.UI.Color fallback)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var val) && val is Brush b)
                return b;
            string theme = Application.Current.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light";
            if (Application.Current.Resources.ThemeDictionaries.TryGetValue(theme, out var dictObj) && dictObj is ResourceDictionary rd)
            {
                if (rd.TryGetValue(key, out var val2) && val2 is Brush b2)
                    return b2;
            }
        }
        catch { }
        return new SolidColorBrush(fallback);
    }

    private void ApplyBorderlessStyles()
    {
        int style = GetWindowLong(_hWnd, GWL_STYLE);
        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_BORDER | WS_DLGFRAME);
        style |= WS_POPUP;
        SetWindowLong(_hWnd, GWL_STYLE, style);

        int exStyle = GetWindowLong(_hWnd, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW;
        exStyle &= ~WS_EX_APPWINDOW;
        SetWindowLong(_hWnd, GWL_EXSTYLE, exStyle);

        int cornerPref = DWMWCP_ROUND;
        DwmSetWindowAttribute(_hWnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        int borderColor = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(_hWnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

        SetWindowPos(_hWnd, 0, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
    }

    private bool TrySetCustomAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported())
            return false;

        _wsdqHelper = new WindowsSystemDispatcherQueueHelper();
        _wsdqHelper.EnsureWindowsSystemDispatcherQueueController();

        _configurationSource = new SystemBackdropConfiguration { IsInputActive = true };
        bool isDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        _configurationSource.Theme = isDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;

        _acrylicController = new DesktopAcrylicController
        {
            TintColor = isDark ? Windows.UI.Color.FromArgb(255, 24, 24, 24) : Windows.UI.Color.FromArgb(255, 245, 245, 250),
            TintOpacity = isDark ? 0.45f : 0.30f,
            LuminosityOpacity = 0.60f,
            FallbackColor = isDark ? Windows.UI.Color.FromArgb(255, 30, 30, 30) : Windows.UI.Color.FromArgb(255, 242, 242, 242)
        };

        var target = this.As<ICompositionSupportsSystemBackdrop>();
        _acrylicController.AddSystemBackdropTarget(target);
        _acrylicController.SetSystemBackdropConfiguration(_configurationSource);
        return true;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && _isShowing && !_isClosing)
        {
            if (Environment.TickCount64 - _lastBarDismissTicks >= 450)
                HideFlyout();
        }
        if (_configurationSource != null)
            _configurationSource.IsInputActive = true;
    }

    public void Toggle()
    {
        if (Environment.TickCount64 - _lastBarDismissTicks < 450)
            return;

        if (_isShowing || _isClosing)
            HideFlyout();
        else
            ShowAtTaskbar();
    }

    public void SetMetrics(TodayMetrics metrics)
    {
        _latestMetrics = metrics;
        _latestError = null;
        _authRequired = false;
        UpdateCards();
    }

    public void SetError(string message, bool authRequired)
    {
        _latestError = message;
        _authRequired = authRequired;
        UpdateCards();
    }

    public void SetAuthorizing(bool authorizing)
    {
        _isAuthorizing = authorizing;
        UpdateCards();
    }

    public void SetRefreshing(bool refreshing)
    {
        RefreshButton.IsEnabled = !refreshing;
        if (refreshing && _latestMetrics == null && string.IsNullOrEmpty(_latestError))
        {
            FooterStatusText.Text = "正在连接 TikTok 官方 MCP…";
        }
    }

    public void ShowAtTaskbar()
    {
        StopSlideAnimation();
        _isClosing = false;
        UpdateCards();

        GetCursorPos(out var mousePt);
        nint hMonitor = MonitorFromPoint(mousePt, 2);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(hMonitor, ref mi);

        double scale = 1.0;
        if (GetDpiForMonitor(hMonitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            scale = dpiX / 96.0;
        else
        {
            uint winDpi = GetDpiForWindow(_hWnd);
            scale = (winDpi > 0 ? winDpi : 96) / 96.0;
        }

        int logicalWidth = 384;
        int campCount = _latestMetrics?.CampaignList.Count ?? 0;
        int storeSelectorH = (_latestMetrics?.StoreList.Count ?? 0) > 0 ? 52 : 0;
        int maxWorkDip = Math.Max(480, (int)Math.Floor((mi.rcWork.Bottom - mi.rcWork.Top) / scale) - 24);
        int maxFlyoutDip = Math.Min(760, maxWorkDip);
        int logicalHeight = _latestMetrics == null
            ? 300
            : Math.Clamp(358 + storeSelectorH + (campCount > 0 ? 28 + Math.Min(campCount, 4) * 124 : 0), 420, maxFlyoutDip);

        int physicalWidth = (int)Math.Round(logicalWidth * scale);
        int physicalHeight = (int)Math.Round(logicalHeight * scale);

        int targetX;
        var bar = _taskbarBar.Bounds;
        if (bar.Right > bar.Left && bar.Bottom > bar.Top)
            targetX = (bar.Left + bar.Right) / 2 - physicalWidth / 2;
        else
            targetX = mi.rcWork.Right - physicalWidth - (int)Math.Round(12 * scale);

        int targetY = mi.rcWork.Bottom - physicalHeight - (int)Math.Round(8 * scale);

        int margin = (int)Math.Round(8 * scale);
        if (targetX + physicalWidth > mi.rcWork.Right - margin) targetX = mi.rcWork.Right - physicalWidth - margin;
        if (targetX < mi.rcWork.Left + margin) targetX = mi.rcWork.Left + margin;
        if (targetY < mi.rcWork.Top + margin) targetY = mi.rcWork.Top + margin;

        _targetX = targetX;
        _targetY = targetY;
        _dpiScale = scale;

        int slideDistance = (int)Math.Round(Math.Min(physicalHeight * 0.45, 80 * scale));
        int startY = targetY + slideDistance;

        _appWindow.MoveAndResize(new RectInt32(targetX, startY, physicalWidth, physicalHeight));

        if (_configurationSource != null)
            _configurationSource.IsInputActive = true;

        _animStartOpacity = 0.0;
        RootBorder.Opacity = 0.0;

        ApplyBorderlessStyles();
        Activate();
        ApplyBorderlessStyles();
        _isShowing = true;

        _hTaskbar = GetTaskbarWindow(hMonitor);
        if (_hTaskbar != 0 && IsWindow(_hTaskbar))
            SetWindowPos(_hWnd, _hTaskbar, targetX, startY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);

        StartSlideAnimation(true, targetX, startY, targetX, targetY, 260.0);
        InstallMouseHook();
    }

    public void HideFlyout()
    {
        if (!_isShowing && !_isClosing) return;
        if (_isClosing) return;

        _isClosing = true;
        _isShowing = false;
        _isStorePickerOpen = false;
        UninstallMouseHook();

        _hTaskbar = GetTaskbarWindow();
        if (_hTaskbar != 0 && IsWindow(_hTaskbar))
            SetWindowPos(_hWnd, _hTaskbar, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

        _animStartOpacity = Math.Clamp(RootBorder.Opacity, 0.0, 1.0);
        if (_animStartOpacity < 0.05) _animStartOpacity = 1.0;

        int curX = _targetX;
        int curY = _targetY;
        int curHeight = 320;
        if (GetWindowRect(_hWnd, out var curRect))
        {
            curX = curRect.Left;
            curY = curRect.Top;
            curHeight = curRect.Bottom - curRect.Top;
        }

        int fullExitDistance = curHeight + (int)Math.Round(16 * _dpiScale);
        StartSlideAnimation(false, curX, curY, curX, _targetY + fullExitDistance, 300.0);
    }

    private void StartSlideAnimation(bool isEntering, int startX, int startY, int targetX, int targetY, double durationMs)
    {
        _animIsEntering = isEntering;
        _animStartX = startX;
        _animStartY = startY;
        _animTargetX = targetX;
        _animTargetY = targetY;
        _animDurationMs = durationMs;

        _animStopwatch.Restart();
        if (!_isAnimRunning)
        {
            _isAnimRunning = true;
            CompositionTarget.Rendering += OnCompositionRendering;
        }
    }

    private void StopSlideAnimation()
    {
        if (_isAnimRunning)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _isAnimRunning = false;
            _animStopwatch.Stop();
        }
    }

    private void OnCompositionRendering(object? sender, object e)
    {
        if (!_isAnimRunning) return;
        double t = _animStopwatch.Elapsed.TotalMilliseconds / _animDurationMs;

        if (t >= 1.0)
        {
            StopSlideAnimation();
            if (_hTaskbar != 0 && IsWindow(_hTaskbar))
                SetWindowPos(_hWnd, _hTaskbar, _animTargetX, _animTargetY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
            else
                SetWindowPos(_hWnd, 0, _animTargetX, _animTargetY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

            if (_animIsEntering)
            {
                _isShowing = true;
                _isClosing = false;
                RootBorder.Opacity = 1.0;
            }
            else
            {
                _isShowing = false;
                _isClosing = false;
                RootBorder.Opacity = 0.0;
                _appWindow.Hide();
            }
            return;
        }

        double eased = _animIsEntering ? s_enterEase.Ease(t) : s_exitEase.Ease(t);
        int curX = (int)Math.Round(_animStartX + (_animTargetX - _animStartX) * eased);
        int curY = (int)Math.Round(_animStartY + (_animTargetY - _animStartY) * eased);

        if (_hTaskbar != 0 && IsWindow(_hTaskbar))
            SetWindowPos(_hWnd, _hTaskbar, curX, curY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        else
            SetWindowPos(_hWnd, 0, curX, curY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

        if (_animIsEntering)
        {
            double opProgress = Math.Clamp(t / 0.70, 0.0, 1.0);
            RootBorder.Opacity = _animStartOpacity + (1.0 - _animStartOpacity) * s_enterEase.Ease(opProgress);
        }
        else
        {
            double op = t < 0.45 ? 1.0 : Math.Clamp(1.0 - (t - 0.45) / 0.55, 0.0, 1.0);
            RootBorder.Opacity = _animStartOpacity * op;
        }
    }

    private nint GetTaskbarWindow(nint hMonitor = 0)
    {
        try
        {
            nint hTargetMonitor = hMonitor != 0 ? hMonitor : MonitorFromWindow(_hWnd, 2);
            nint hPrimary = FindWindow("Shell_TrayWnd", null);
            if (hPrimary != 0 && (hTargetMonitor == 0 || MonitorFromWindow(hPrimary, 2) == hTargetMonitor))
                return hPrimary;

            nint hSec = 0;
            while ((hSec = FindWindowEx(0, hSec, "Shell_SecondaryTrayWnd", null)) != 0)
            {
                if (hTargetMonitor == 0 || MonitorFromWindow(hSec, 2) == hTargetMonitor)
                    return hSec;
            }
            if (hPrimary != 0) return hPrimary;
        }
        catch { }
        return 0;
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _isShowing && !_isClosing)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN ||
                msg == WM_NCLBUTTONDOWN || msg == WM_NCRBUTTONDOWN || msg == WM_NCMBUTTONDOWN)
            {
                try
                {
                    var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    var pt = hookStruct.pt;
                    if (GetWindowRect(_hWnd, out var flyoutRect))
                    {
                        bool inFlyout = pt.X >= flyoutRect.Left && pt.X <= flyoutRect.Right &&
                                        pt.Y >= flyoutRect.Top && pt.Y <= flyoutRect.Bottom;
                        if (!inFlyout)
                        {
                            var bar = _taskbarBar.Bounds;
                            bool inBar = bar.Right > bar.Left &&
                                         pt.X >= bar.Left && pt.X <= bar.Right &&
                                         pt.Y >= bar.Top && pt.Y <= bar.Bottom;
                            if (inBar) _lastBarDismissTicks = Environment.TickCount64;
                            DispatcherQueue.TryEnqueue(HideFlyout);
                        }
                    }
                }
                catch { }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void InstallMouseHook()
    {
        if (_mouseHook != 0) return;
        _mouseProc = MouseHookCallback;
        using var curProcess = System.Diagnostics.Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(curModule?.ModuleName), 0);
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook != 0)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
            _mouseProc = null;
        }
    }

    private static void AnimateBrushColor(SolidColorBrush brush, Windows.UI.Color targetColor, double durationMs)
    {
        var anim = new ColorAnimation
        {
            To = targetColor,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var sb = new Storyboard();
        sb.Children.Add(anim);
        Storyboard.SetTarget(anim, brush);
        Storyboard.SetTargetProperty(anim, "Color");
        sb.Begin();
    }

    private void UpdateCards()
    {
        CardsPanel.Children.Clear();

        bool isDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var fontDisplay = new FontFamily("Segoe UI Variable Display, Segoe UI Variable Text, Segoe UI");
        var fontText = new FontFamily("Segoe UI Variable Text, Segoe UI");

        if (_latestMetrics != null && string.IsNullOrEmpty(_latestError))
        {
            StatusBadge.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 16, 185, 129));
            StatusBadgeText.Foreground = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(255, 52, 211, 153) : Windows.UI.Color.FromArgb(255, 5, 150, 105));
            StatusBadgeText.Text = "官方 MCP";
        }
        else if (_authRequired)
        {
            StatusBadge.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 245, 158, 11));
            StatusBadgeText.Foreground = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(255, 251, 191, 36) : Windows.UI.Color.FromArgb(255, 180, 83, 9));
            StatusBadgeText.Text = "未授权";
        }
        else
        {
            StatusBadge.Background = GetBrush("SubtleFillColorSecondaryBrush", Windows.UI.Color.FromArgb(24, 128, 128, 128));
            StatusBadgeText.Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128));
            StatusBadgeText.Text = "MCP";
        }

        if (!string.IsNullOrWhiteSpace(_latestError))
        {
            CardsPanel.Children.Add(CreateErrorCard(_latestError!, _authRequired, fontText));
        }

        if (_latestMetrics == null)
        {
            if (string.IsNullOrWhiteSpace(_latestError))
            {
                var loadingCard = CreateHoverCard();
                loadingCard.Padding = new Thickness(18);
                loadingCard.Child = new TextBlock
                {
                    Text = "正在直连 TikTok Business 官方 MCP 获取今日投放数据…",
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    FontFamily = fontText,
                    Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
                };
                CardsPanel.Children.Add(loadingCard);
            }
            return;
        }

        var m = _latestMetrics;

        // Store switcher card when advertiser has bound stores
        if (m.StoreList.Count > 0)
        {
            CardsPanel.Children.Add(CreateStoreSelectorCard(m, fontText));
        }

        CardsPanel.Children.Add(CreateOverviewCard(m, fontDisplay, fontText));

        bool isAllStores = m.StoreId == AppSettings.AllStoresId;
        if (m.CampaignList.Count > 0)
        {
            var sortField = AppSettings.Current.CampaignSortField;
            bool sortDesc = AppSettings.Current.CampaignSortDescending;
            string sortFieldLabel = sortField switch { 0 => "订单量", 1 => "ROI", 3 => "CPO", _ => "消耗" };
            string sortDirLabel = sortDesc ? "倒序" : "正序";

            CardsPanel.Children.Add(new TextBlock
            {
                Text = isAllStores
                    ? $"各店铺投放汇总 ({m.CampaignList.Count} 家 · 按{sortFieldLabel}{sortDirLabel})"
                    : $"重点投放计划 ({m.CampaignList.Count} · 按{sortFieldLabel}{sortDirLabel})",
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontFamily = fontText,
                Margin = new Thickness(4, 4, 0, 0),
                Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
            });

            IEnumerable<CampaignMetric> sorted = (sortField, sortDesc) switch
            {
                (0, true) => m.CampaignList.OrderByDescending(c => c.Orders).ThenByDescending(c => c.Spend),
                (0, false) => m.CampaignList.OrderBy(c => c.Orders).ThenBy(c => c.Spend),
                (1, true) => m.CampaignList.OrderByDescending(c => c.Roi).ThenByDescending(c => c.Spend),
                (1, false) => m.CampaignList.OrderBy(c => c.Roi).ThenBy(c => c.Spend),
                (3, true) => m.CampaignList.OrderByDescending(c => c.CostPerOrder).ThenByDescending(c => c.Spend),
                (3, false) => m.CampaignList.OrderBy(c => c.Orders > 0 ? 0 : 1).ThenBy(c => c.CostPerOrder).ThenBy(c => c.Spend),
                (_, true) => m.CampaignList.OrderByDescending(c => c.Spend).ThenByDescending(c => c.Revenue),
                _ => m.CampaignList.OrderBy(c => c.Spend).ThenBy(c => c.Revenue)
            };

            foreach (var c in sorted.Take(isAllStores ? 50 : 12))
            {
                CardsPanel.Children.Add(CreateCampaignCard(c, sortField, isAllStores, fontDisplay, fontText));
            }
        }

        string refreshLabel = AppSettings.Current.AutoRefreshEnabled
            ? $"每 {AppSettings.Current.RefreshIntervalSeconds} 秒刷新"
            : "自动刷新已暂停";
        FooterStatusText.Text = $"上次更新时间 {m.UpdatedAt:HH:mm:ss} · {refreshLabel}";
    }

    private Border CreateStoreSelectorCard(TodayMetrics m, FontFamily fontText)
    {
        bool isDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var card = CreateHoverCard();
        card.Padding = new Thickness(12, 8, 12, 8);

        var options = new List<(string Id, string Display)>();
        var gmvMaxCount = m.StoreList.Count(s => s.IsGmvMaxAvailable);
        if (gmvMaxCount > 1)
        {
            options.Add((AppSettings.AllStoresId, $"全部店铺汇总 ({gmvMaxCount}家)"));
        }
        foreach (var s in m.StoreList)
        {
            string reg = s.Regions.Count > 0 ? $" [{string.Join(",", s.Regions)}]" : "";
            string avail = s.IsGmvMaxAvailable ? "" : " (未开通 GMV Max)";
            options.Add((s.StoreId, $"{s.StoreName}{reg}{avail}"));
        }

        int selectedIdx = 0;
        for (int i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i].Id, m.StoreId, StringComparison.Ordinal))
            {
                selectedIdx = i;
                break;
            }
        }
        string selectedDisplay = options.Count > 0 ? options[selectedIdx].Display : "暂无店铺";

        var rootStack = new StackPanel { Spacing = 0 };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelText = new TextBlock
        {
            Text = "当前店铺",
            FontSize = 11,
            FontFamily = fontText,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 10, 0),
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
        };
        headerGrid.Children.Add(labelText);

        var selectedText = new TextBlock
        {
            Text = selectedDisplay,
            FontSize = 12,
            FontFamily = fontText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var chevronIcon = new FontIcon
        {
            Glyph = _isStorePickerOpen ? "\uE70E" : "\uE70D",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
        };

        var toggleContent = new Grid();
        toggleContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toggleContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toggleContent.Children.Add(selectedText);
        Grid.SetColumn(chevronIcon, 1);
        toggleContent.Children.Add(chevronIcon);

        var toggleBtn = new Button
        {
            Content = toggleContent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(5),
            Background = GetBrush("ControlFillColorDefaultBrush",
                isDark ? Windows.UI.Color.FromArgb(18, 255, 255, 255) : Windows.UI.Color.FromArgb(180, 255, 255, 255)),
            BorderBrush = GetBrush("ControlStrokeColorDefaultBrush",
                isDark ? Windows.UI.Color.FromArgb(24, 255, 255, 255) : Windows.UI.Color.FromArgb(24, 0, 0, 0)),
            BorderThickness = new Thickness(1)
        };
        Grid.SetColumn(toggleBtn, 1);
        headerGrid.Children.Add(toggleBtn);
        rootStack.Children.Add(headerGrid);

        // Keep store options strictly inside the flyout window (no external Popup HWND)
        var listPanel = new StackPanel { Spacing = 2 };
        var listScroll = new ScrollViewer
        {
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = listPanel
        };
        var optionsContainer = new Border
        {
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(110, 22, 22, 22) : Windows.UI.Color.FromArgb(170, 245, 245, 248)),
            BorderBrush = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(24, 255, 255, 255) : Windows.UI.Color.FromArgb(20, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Visibility = _isStorePickerOpen ? Visibility.Visible : Visibility.Collapsed,
            Child = listScroll
        };

        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            bool isSelected = i == selectedIdx;

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            rowGrid.Children.Add(new TextBlock
            {
                Text = opt.Display,
                FontSize = 12,
                FontFamily = fontText,
                FontWeight = isSelected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (isSelected)
            {
                var checkIcon = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 11,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = GetBrush("AccentTextFillColorPrimaryBrush", Windows.UI.Color.FromArgb(255, 0, 120, 215))
                };
                Grid.SetColumn(checkIcon, 1);
                rowGrid.Children.Add(checkIcon);
            }

            var itemBtn = new Button
            {
                Content = rowGrid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(0),
                Background = isSelected
                    ? GetBrush("SubtleFillColorSecondaryBrush",
                        isDark ? Windows.UI.Color.FromArgb(28, 255, 255, 255) : Windows.UI.Color.FromArgb(18, 0, 0, 0))
                    : new SolidColorBrush(Colors.Transparent)
            };

            itemBtn.Click += (_, _) =>
            {
                _isStorePickerOpen = false;
                optionsContainer.Visibility = Visibility.Collapsed;
                chevronIcon.Glyph = "\uE70D";
                selectedText.Text = opt.Display;

                if (!string.Equals(AppSettings.Current.SelectedStoreId, opt.Id, StringComparison.Ordinal))
                {
                    AppSettings.Current.SelectedStoreId = opt.Id;
                }
                else
                {
                    UpdateCards();
                }
            };

            listPanel.Children.Add(itemBtn);
        }

        toggleBtn.Click += (_, _) =>
        {
            _isStorePickerOpen = !_isStorePickerOpen;
            optionsContainer.Visibility = _isStorePickerOpen ? Visibility.Visible : Visibility.Collapsed;
            chevronIcon.Glyph = _isStorePickerOpen ? "\uE70E" : "\uE70D";
        };

        rootStack.Children.Add(optionsContainer);
        card.Child = rootStack;
        return card;
    }

    private Border CreateHoverCard()
    {
        bool isDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var normalBgColor = isDark ? Windows.UI.Color.FromArgb(170, 36, 36, 36) : Windows.UI.Color.FromArgb(215, 255, 255, 255);
        var hoverBgColor = isDark ? Windows.UI.Color.FromArgb(225, 48, 48, 48) : Windows.UI.Color.FromArgb(245, 255, 255, 255);

        var normalBorderColor = isDark ? Windows.UI.Color.FromArgb(20, 255, 255, 255) : Windows.UI.Color.FromArgb(20, 0, 0, 0);
        var hoverBorderColor = isDark ? Windows.UI.Color.FromArgb(45, 255, 255, 255) : Windows.UI.Color.FromArgb(40, 0, 0, 0);

        var bgBrush = new SolidColorBrush(normalBgColor);
        var borderBrush = new SolidColorBrush(normalBorderColor);

        var border = new Border
        {
            Background = bgBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 11, 14, 11)
        };

        border.PointerEntered += (_, _) =>
        {
            AnimateBrushColor(bgBrush, hoverBgColor, 140);
            AnimateBrushColor(borderBrush, hoverBorderColor, 140);
        };
        border.PointerExited += (_, _) =>
        {
            AnimateBrushColor(bgBrush, normalBgColor, 180);
            AnimateBrushColor(borderBrush, normalBorderColor, 180);
        };

        return border;
    }

    private Border CreateErrorCard(string errorMsg, bool authRequired, FontFamily fontText)
    {
        var card = CreateHoverCard();
        var stack = new StackPanel { Spacing = 8 };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 15,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 185, 0))
        });
        header.Children.Add(new TextBlock
        {
            Text = authRequired ? "需要授权 TikTok 广告账户" : "MCP 数据获取提示",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontFamily = fontText
        });
        stack.Children.Add(header);

        stack.Children.Add(new TextBlock
        {
            Text = _isAuthorizing ? "已打开浏览器，请在 TikTok 官方页面批准授权…" : errorMsg,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = fontText,
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (authRequired)
        {
            var authBtn = new Button
            {
                Content = _isAuthorizing ? "等待授权中…" : "授权 TikTok",
                IsEnabled = !_isAuthorizing,
                FontSize = 11,
                Padding = new Thickness(10, 4, 10, 4)
            };
            authBtn.Click += async (_, _) => await App.StartAuthorizeAsync();
            actions.Children.Add(authBtn);
        }

        var retryBtn = new Button { Content = "刷新重试", FontSize = 11, Padding = new Thickness(10, 4, 10, 4) };
        retryBtn.Click += (_, _) => App.RequestRefresh();
        actions.Children.Add(retryBtn);

        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private Border CreateOverviewCard(TodayMetrics m, FontFamily fontDisplay, FontFamily fontText)
    {
        var card = CreateHoverCard();
        var root = new StackPanel { Spacing = 10 };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string title = !string.IsNullOrWhiteSpace(AppSettings.Current.CustomDisplayName)
            ? AppSettings.Current.CustomDisplayName
            : (!string.IsNullOrWhiteSpace(m.StoreName) ? m.StoreName : "TikTok Ads");
        string subtitle = string.IsNullOrWhiteSpace(m.AdvertiserName)
            ? $"{m.Date:yyyy-MM-dd} · {m.Timezone}"
            : $"{m.AdvertiserName} · {m.Date:MM-dd}";

        var titlePanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titlePanel.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13,
            FontFamily = fontDisplay,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        titlePanel.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            FontFamily = fontText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(120, 128, 128, 128))
        });
        Grid.SetColumn(titlePanel, 0);
        headerGrid.Children.Add(titlePanel);

        var roiPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        roiPanel.Children.Add(new TextBlock
        {
            Text = $"ROI {m.Roi:0.00}",
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontFamily = fontDisplay
        });
        Grid.SetColumn(roiPanel, 1);
        headerGrid.Children.Add(roiPanel);
        root.Children.Add(headerGrid);

        root.Children.Add(BuildOverviewLineChart(m.HourlyList, m.Currency, fontText));

        var kpiGrid = new Grid { RowSpacing = 10, ColumnSpacing = 14 };
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        AddKpiCell(kpiGrid, 0, 0, $"消耗 ({m.Currency})", $"${m.Spend:N2}", fontDisplay, fontText);
        AddKpiCell(kpiGrid, 0, 1, $"GMV ({m.Currency})", $"${m.Revenue:N2}", fontDisplay, fontText,
            GetBrush("AccentTextFillColorPrimaryBrush", Windows.UI.Color.FromArgb(255, 0, 120, 215)));
        AddKpiCell(kpiGrid, 0, 2, "订单量", $"{m.Orders:N0}", fontDisplay, fontText);

        AddKpiCell(kpiGrid, 1, 0, "净消耗", $"${m.NetCost:N2}", fontDisplay, fontText);
        AddKpiCell(kpiGrid, 1, 1, "CPO", $"${m.CostPerOrder:N2}", fontDisplay, fontText);
        AddKpiCell(kpiGrid, 1, 2,
            m.Balance.HasValue ? "账户余额" : "商品点击",
            m.Balance.HasValue ? $"${m.Balance.Value:N0}" : $"{m.ProductClicks:N0}",
            fontDisplay, fontText);

        root.Children.Add(kpiGrid);

        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        badges.Children.Add(CreateBadge(m.Timezone));
        if (!string.IsNullOrEmpty(m.StoreId) && m.StoreId != AppSettings.AllStoresId)
            badges.Children.Add(CreateBadge($"Shop {m.StoreId[^Math.Min(6, m.StoreId.Length)..]}"));
        root.Children.Add(badges);

        card.Child = root;
        return card;
    }

    private static void AddKpiCell(Grid grid, int row, int col, string label, string value,
        FontFamily fontDisplay, FontFamily fontText, Brush? valueBrush = null)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10,
            FontFamily = fontText,
            Foreground = GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(140, 128, 128, 128))
        });
        var valTb = new TextBlock
        {
            Text = value,
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontFamily = fontDisplay
        };
        if (valueBrush != null) valTb.Foreground = valueBrush;
        panel.Children.Add(valTb);
        Grid.SetRow(panel, row);
        Grid.SetColumn(panel, col);
        grid.Children.Add(panel);
    }

    private Border CreateCampaignCard(CampaignMetric c, int sortField, bool isStoreGroup, FontFamily fontDisplay, FontFamily fontText)
    {
        var card = CreateHoverCard();
        var root = new StackPanel { Spacing = 7 };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var namePanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        namePanel.Children.Add(new TextBlock
        {
            Text = c.CampaignName,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontFamily = fontDisplay,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        string statusLabel = c.OperationStatus == "ENABLE" ? "投放中" : "已暂停";
        string budgetInfo = c.TargetRoiBudget > 0 ? $" · 日限 ${c.TargetRoiBudget:0}" : "";
        string subtitleText;
        if (isStoreGroup)
        {
            string campSummary = c.CampaignCount > 0
                ? $" · {c.CampaignCount} 个计划 ({c.ActiveCampaignCount} 投放中)"
                : " · 今日暂无计划数据";
            subtitleText = $"{statusLabel}{campSummary}{budgetInfo}";
        }
        else
        {
            string bidInfo = c.RoasBid > 0 ? $" · 出价 ROI {c.RoasBid:0.##}" : "";
            subtitleText = $"{statusLabel}{bidInfo}{budgetInfo}";
        }

        namePanel.Children.Add(new TextBlock
        {
            Text = subtitleText,
            FontSize = 10,
            FontFamily = fontText,
            Foreground = GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(140, 128, 128, 128))
        });
        headerGrid.Children.Add(namePanel);

        // Display the currently selected sort metric next to campaign/store name
        string primaryMetricText = sortField switch
        {
            0 => $"{c.Orders:N0} 单",
            1 => $"ROI {c.Roi:0.00}",
            3 => c.Orders > 0 ? $"CPO ${c.CostPerOrder:N2}" : "CPO --",
            _ => $"消耗 ${c.Spend:N2}"
        };

        var primaryText = new TextBlock
        {
            Text = primaryMetricText,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontFamily = fontDisplay,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(primaryText, 1);
        headerGrid.Children.Add(primaryText);
        root.Children.Add(headerGrid);

        root.Children.Add(BuildMiniTimeChart(c.HourlyList, sortField, fontText));

        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (sortField != 2) badges.Children.Add(CreateBadge($"消耗 ${c.Spend:N2}"));
        badges.Children.Add(CreateBadge($"GMV ${c.Revenue:N2}"));
        if (sortField != 1) badges.Children.Add(CreateBadge($"ROI {c.Roi:0.00}"));
        if (sortField != 0) badges.Children.Add(CreateBadge($"{c.Orders} 单"));
        if (sortField != 3 && c.Orders > 0) badges.Children.Add(CreateBadge($"CPO ${c.CostPerOrder:N2}"));
        root.Children.Add(badges);

        card.Child = root;
        return card;
    }

    private sealed record OverviewSeriesSpec(
        ChartMetric Metric,
        string Label,
        Windows.UI.Color Color,
        Func<HourlyMetric, double> Selector,
        Func<double, string> Formatter);

    private UIElement BuildOverviewLineChart(
        IReadOnlyList<HourlyMetric> series, string currency, FontFamily fontText)
    {
        bool isDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var container = new StackPanel { Spacing = 6 };

        var specs = new OverviewSeriesSpec[]
        {
            new(ChartMetric.Roi, "ROI",
                isDark ? Windows.UI.Color.FromArgb(255, 251, 191, 36) : Windows.UI.Color.FromArgb(255, 217, 119, 6),
                h => (double)h.Roi, v => $"{v:0.00}"),
            new(ChartMetric.Spend, "消耗",
                isDark ? Windows.UI.Color.FromArgb(255, 251, 113, 133) : Windows.UI.Color.FromArgb(255, 225, 29, 72),
                h => (double)h.Spend, v => $"${v:0.##}"),
            new(ChartMetric.Revenue, "GMV",
                isDark ? Windows.UI.Color.FromArgb(255, 96, 205, 255) : Windows.UI.Color.FromArgb(255, 0, 120, 212),
                h => (double)h.Revenue, v => $"${v:0.##}"),
            new(ChartMetric.Orders, "订单",
                isDark ? Windows.UI.Color.FromArgb(255, 52, 211, 153) : Windows.UI.Color.FromArgb(255, 5, 150, 105),
                h => h.Orders, v => $"{v:0}单")
        };

        // Legend pills (all metrics plotted together; click to toggle individual visibility) + scale/hover hint
        var topBar = new Grid();
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var legendPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var spec in specs)
        {
            bool visible = _visibleChartMetrics.Contains(spec.Metric);
            double peak = series.Count > 0 ? series.Max(spec.Selector) : 0;

            var swatch = new Border
            {
                Width = 10,
                Height = 2.5,
                CornerRadius = new CornerRadius(1.25),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(visible
                    ? spec.Color
                    : Windows.UI.Color.FromArgb(90, spec.Color.R, spec.Color.G, spec.Color.B))
            };
            var textBlock = new TextBlock
            {
                Text = spec.Label,
                FontSize = 10,
                FontFamily = fontText,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = visible
                    ? GetBrush("TextFillColorPrimaryBrush", isDark ? Colors.White : Colors.Black)
                    : GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(120, 128, 128, 128))
            };
            var pillContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { swatch, textBlock }
            };

            var pillBtn = new Button
            {
                Content = pillContent,
                Padding = new Thickness(6, 2, 6, 2),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(visible
                    ? Windows.UI.Color.FromArgb((byte)(isDark ? 72 : 64), spec.Color.R, spec.Color.G, spec.Color.B)
                    : Colors.Transparent),
                Background = visible
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 32 : 20), spec.Color.R, spec.Color.G, spec.Color.B))
                    : GetBrush("SubtleFillColorSecondaryBrush", Windows.UI.Color.FromArgb(16, 128, 128, 128))
            };

            string peakTip = series.Count > 0 ? $" · 今日峰值 {spec.Formatter(peak)}" : "";
            ToolTipService.SetToolTip(pillBtn, $"点击显示/隐藏 {spec.Label} 曲线{peakTip}");

            var capturedMetric = spec.Metric;
            pillBtn.Click += (_, _) =>
            {
                if (_visibleChartMetrics.Contains(capturedMetric))
                {
                    if (_visibleChartMetrics.Count > 1)
                        _visibleChartMetrics.Remove(capturedMetric);
                }
                else
                {
                    _visibleChartMetrics.Add(capturedMetric);
                }
                UpdateCards();
            };

            legendPanel.Children.Add(pillBtn);
        }
        topBar.Children.Add(legendPanel);

        string defaultStatus = series.Count > 0 ? "各线独立刻度" : "暂无分时数据";
        var statusText = new TextBlock
        {
            Text = defaultStatus,
            FontSize = 10,
            FontFamily = fontText,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(140, 128, 128, 128))
        };
        Grid.SetColumn(statusText, 1);
        topBar.Children.Add(statusText);
        container.Children.Add(topBar);

        const double chartW = 324;
        const double chartH = 82;
        const double padTop = 7;
        const double padBottom = 5;
        double plotH = chartH - padTop - padBottom;

        var canvas = new Canvas
        {
            Width = chartW,
            Height = chartH,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        var gridColor = isDark ? Windows.UI.Color.FromArgb(26, 255, 255, 255) : Windows.UI.Color.FromArgb(22, 0, 0, 0);
        var gridBrush = new SolidColorBrush(gridColor);

        for (int g = 0; g <= 2; g++)
        {
            double gy = padTop + plotH * (g / 2.0);
            canvas.Children.Add(new Line
            {
                X1 = 0, Y1 = gy, X2 = chartW, Y2 = gy,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }

        if (series.Count > 0)
        {
            int n = series.Count;
            var xs = new double[n];
            for (int i = 0; i < n; i++)
            {
                xs[i] = n == 1 ? chartW / 2.0 : 4.0 + (double)i / (n - 1) * (chartW - 8.0);
            }

            var guideLine = new Line
            {
                X1 = 0,
                X2 = 0,
                Y1 = padTop - 2,
                Y2 = padTop + plotH + 2,
                Stroke = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(75, 255, 255, 255) : Windows.UI.Color.FromArgb(65, 0, 0, 0)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 2, 2 },
                Visibility = Visibility.Collapsed
            };
            canvas.Children.Add(guideLine);

            var activeSpecs = specs.Where(s => _visibleChartMetrics.Contains(s.Metric)).ToList();
            var seriesYs = new List<(OverviewSeriesSpec Spec, double[] Ys, Ellipse HoverDot)>(activeSpecs.Count);
            var dotStroke = new SolidColorBrush(isDark ? Colors.Black : Colors.White);

            foreach (var spec in activeSpecs)
            {
                double maxVal = series.Max(spec.Selector);
                if (maxVal <= 0) maxVal = 1.0;

                var ys = new double[n];
                var pts = new PointCollection();
                for (int i = 0; i < n; i++)
                {
                    double norm = Math.Clamp(spec.Selector(series[i]) / maxVal, 0.0, 1.0);
                    double py = padTop + plotH * (1.0 - norm);
                    ys[i] = py;
                    pts.Add(new Windows.Foundation.Point(xs[i], py));
                }

                var strokeBrush = new SolidColorBrush(spec.Color);
                if (n >= 2)
                {
                    canvas.Children.Add(new Polyline
                    {
                        Points = pts,
                        Stroke = strokeBrush,
                        StrokeThickness = 1.8,
                        StrokeLineJoin = PenLineJoin.Round,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    });
                }

                // Latest data point marker
                const double endDotSize = 5.0;
                var endDot = new Ellipse
                {
                    Width = endDotSize,
                    Height = endDotSize,
                    Fill = strokeBrush,
                    Stroke = dotStroke,
                    StrokeThickness = 1.0
                };
                Canvas.SetLeft(endDot, xs[^1] - endDotSize / 2.0);
                Canvas.SetTop(endDot, ys[^1] - endDotSize / 2.0);
                canvas.Children.Add(endDot);

                const double hoverDotSize = 6.5;
                var hoverDot = new Ellipse
                {
                    Width = hoverDotSize,
                    Height = hoverDotSize,
                    Fill = strokeBrush,
                    Stroke = dotStroke,
                    StrokeThickness = 1.2,
                    Visibility = Visibility.Collapsed
                };
                canvas.Children.Add(hoverDot);

                seriesYs.Add((spec, ys, hoverDot));
            }

            double colW = n > 1 ? chartW / n : chartW;
            for (int i = 0; i < n; i++)
            {
                int idx = i;
                var h = series[idx];
                var hit = new Border
                {
                    Width = Math.Max(8, colW),
                    Height = chartH,
                    Background = new SolidColorBrush(Colors.Transparent)
                };
                ToolTipService.SetToolTip(hit,
                    $"{h.HourLabel} ({currency})\nROI {h.Roi:0.00} · 消耗 ${h.Spend:N2}\nGMV ${h.Revenue:N2} · {h.Orders} 单");

                hit.PointerEntered += (_, _) =>
                {
                    guideLine.X1 = xs[idx];
                    guideLine.X2 = xs[idx];
                    guideLine.Visibility = Visibility.Visible;
                    foreach (var (_, ys, hoverDot) in seriesYs)
                    {
                        Canvas.SetLeft(hoverDot, xs[idx] - hoverDot.Width / 2.0);
                        Canvas.SetTop(hoverDot, ys[idx] - hoverDot.Height / 2.0);
                        hoverDot.Visibility = Visibility.Visible;
                    }
                    statusText.Text = $"{h.HourLabel} 详情";
                };

                Canvas.SetLeft(hit, Math.Clamp(xs[idx] - colW / 2.0, 0, chartW - colW));
                Canvas.SetTop(hit, 0);
                canvas.Children.Add(hit);
            }

            canvas.PointerExited += (_, _) =>
            {
                guideLine.Visibility = Visibility.Collapsed;
                foreach (var (_, _, hoverDot) in seriesYs)
                    hoverDot.Visibility = Visibility.Collapsed;
                statusText.Text = defaultStatus;
            };
        }

        container.Children.Add(canvas);

        // X-axis time labels
        var xAxis = new Grid();
        xAxis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        xAxis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        xAxis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        xAxis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        string[] tickLabels;
        if (series.Count >= 4)
        {
            tickLabels = new[]
            {
                series[0].HourLabel,
                series[series.Count / 3].HourLabel,
                series[(series.Count * 2) / 3].HourLabel,
                series[^1].HourLabel
            };
        }
        else if (series.Count > 0)
        {
            tickLabels = new[] { series[0].HourLabel, "", "", series[^1].HourLabel };
        }
        else
        {
            tickLabels = new[] { "00:00", "08:00", "16:00", "23:00" };
        }

        var tickBrush = GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(140, 128, 128, 128));
        for (int i = 0; i < 4; i++)
        {
            var tb = new TextBlock
            {
                Text = tickLabels[i],
                FontSize = 9.5,
                FontFamily = fontText,
                Foreground = tickBrush,
                HorizontalAlignment = i == 0 ? HorizontalAlignment.Left : (i == 3 ? HorizontalAlignment.Right : HorizontalAlignment.Center)
            };
            Grid.SetColumn(tb, i);
            xAxis.Children.Add(tb);
        }
        container.Children.Add(xAxis);

        return container;
    }

    private UIElement BuildMiniTimeChart(IReadOnlyList<HourlyMetric> series, int sortField, FontFamily fontText)
    {
        bool isDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var container = new StackPanel { Spacing = 2 };

        const double w = 324;
        const double h = 28;
        const double padY = 3;
        double plotH = h - padY * 2;

        var canvas = new Canvas { Width = w, Height = h };
        var baseBrush = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(26, 255, 255, 255) : Windows.UI.Color.FromArgb(20, 0, 0, 0));
        canvas.Children.Add(new Line { X1 = 0, Y1 = h - padY, X2 = w, Y2 = h - padY, Stroke = baseBrush, StrokeThickness = 1 });

        var lineColor = isDark
            ? Windows.UI.Color.FromArgb(255, 96, 205, 255)
            : Windows.UI.Color.FromArgb(255, 0, 120, 215);

        if (series.Count > 0)
        {
            double GetMetricVal(HourlyMetric hm) => sortField switch
            {
                0 => hm.Orders,
                1 => (double)hm.Roi,
                3 => (double)hm.CostPerOrder,
                _ => (double)hm.Spend
            };

            double maxV = series.Max(GetMetricVal);
            bool useRevenue = maxV <= 0;
            if (useRevenue) maxV = series.Max(s => (double)s.Revenue);
            if (maxV <= 0) maxV = 1.0;

            var pts = new PointCollection();
            var areaPts = new PointCollection();
            int n = series.Count;
            double firstX = n == 1 ? w / 2.0 : 2.0;
            double lastX = n == 1 ? w / 2.0 : w - 2.0;

            for (int i = 0; i < n; i++)
            {
                double val = useRevenue ? (double)series[i].Revenue : GetMetricVal(series[i]);
                double px = n == 1 ? w / 2.0 : 2.0 + (double)i / (n - 1) * (w - 4.0);
                double py = padY + plotH * (1.0 - Math.Clamp(val / maxV, 0.0, 1.0));
                pts.Add(new Windows.Foundation.Point(px, py));
                areaPts.Add(new Windows.Foundation.Point(px, py));
            }

            if (n >= 2)
            {
                areaPts.Add(new Windows.Foundation.Point(lastX, h - padY));
                areaPts.Add(new Windows.Foundation.Point(firstX, h - padY));
                canvas.Children.Add(new Polygon
                {
                    Points = areaPts,
                    Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(36, lineColor.R, lineColor.G, lineColor.B))
                });
                canvas.Children.Add(new Polyline
                {
                    Points = pts,
                    Stroke = new SolidColorBrush(lineColor),
                    StrokeThickness = 1.5,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
            }

            double colW = n > 1 ? w / n : w;
            for (int i = 0; i < n; i++)
            {
                var pt = pts[i];
                if (i == n - 1)
                {
                    var dot = new Ellipse { Width = 4.5, Height = 4.5, Fill = new SolidColorBrush(lineColor) };
                    Canvas.SetLeft(dot, pt.X - 2.25);
                    Canvas.SetTop(dot, pt.Y - 2.25);
                    canvas.Children.Add(dot);
                }
                var hm = series[i];
                var hit = new Border { Width = Math.Max(8, colW), Height = h, Background = new SolidColorBrush(Colors.Transparent) };
                ToolTipService.SetToolTip(hit, $"{hm.HourLabel} · 消耗 ${hm.Spend:N2} · GMV ${hm.Revenue:N2} · ROI {hm.Roi:0.00} · {hm.Orders}单");
                Canvas.SetLeft(hit, Math.Clamp(pt.X - colW / 2.0, 0, w - colW));
                Canvas.SetTop(hit, 0);
                canvas.Children.Add(hit);
            }
        }

        container.Children.Add(canvas);

        if (series.Count > 0)
        {
            var xRow = new Grid();
            xRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            xRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var brush = GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(130, 128, 128, 128));
            xRow.Children.Add(new TextBlock { Text = series[0].HourLabel, FontSize = 9, FontFamily = fontText, Foreground = brush });
            var endTb = new TextBlock { Text = series[^1].HourLabel, FontSize = 9, FontFamily = fontText, Foreground = brush };
            Grid.SetColumn(endTb, 1);
            xRow.Children.Add(endTb);
            container.Children.Add(xRow);
        }

        return container;
    }

    private static Border CreateBadge(string text) => new()
    {
        Background = GetBrush("SubtleFillColorSecondaryBrush", Windows.UI.Color.FromArgb(20, 128, 128, 128)),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2, 6, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
        }
    };

    private void OnRefreshClicked(object sender, RoutedEventArgs e) => App.RequestRefresh();

    private void OnOpenSettingsClicked(object sender, RoutedEventArgs e)
    {
        HideFlyout();
        App.ShowSettingsWindow();
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public nint dwExtraInfo; }
    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern nint FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern nint FindWindowEx(nint parent, nint child, string? cls, string? name);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hWnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
}
