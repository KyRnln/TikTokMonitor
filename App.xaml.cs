using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using TikTokMonitor.Services;
using TikTokMonitor.Views;

namespace TikTokMonitor;

public partial class App : Application
{
    private static Mutex? s_singleInstanceMutex;
    private static DispatcherQueue? s_dispatcherQueue;

    private static FlyoutWindow? s_flyoutWindow;
    private static SettingsWindow? s_settingsWindow;
    private static TaskbarBarService? s_taskbarBar;
    private static ITrayService? s_tray;
    private static DispatcherTimer? s_refreshTimer;
    private static CancellationTokenSource? s_lifetime;
    private static bool s_refreshing;
    private static bool s_authorizing;

    public static McpTikTokDataService McpService { get; } = new();
    public static ITikTokDataService DataService => McpService;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => LogError("UnhandledException", e.Exception);
    }

    private static void LogError(string tag, Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TikTokMonitor");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"), $"[{DateTimeOffset.Now:O}] {tag}: {ex}\n\n");
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            OnLaunchedCore();
        }
        catch (Exception ex)
        {
            LogError("OnLaunched", ex);
            throw;
        }
    }

    private void OnLaunchedCore()
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        const string mutexName = @"Local\TikTokMonitorSingleInstance";
        s_singleInstanceMutex = new Mutex(true, mutexName, out bool createdNew);
        if (!createdNew)
        {
            Environment.Exit(0);
            return;
        }

        SynchronizeAutoStartPath();

        s_dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        s_lifetime = new CancellationTokenSource();

        s_taskbarBar = new TaskbarBarService();
        s_flyoutWindow = new FlyoutWindow(s_taskbarBar);

        s_taskbarBar.Clicked += () => s_dispatcherQueue?.TryEnqueue(() => s_flyoutWindow?.Toggle());
        s_taskbarBar.RightClicked += () => s_dispatcherQueue?.TryEnqueue(ShowSettingsWindow);

        s_tray = new TrayService(s_flyoutWindow.WindowHandle);
        s_tray.ShowRequested += () => s_dispatcherQueue?.TryEnqueue(() => s_flyoutWindow?.Toggle());
        s_tray.SettingsRequested += () => s_dispatcherQueue?.TryEnqueue(ShowSettingsWindow);
        s_tray.RefreshRequested += () => s_dispatcherQueue?.TryEnqueue(RequestRefresh);
        s_tray.AuthorizeRequested += () => s_dispatcherQueue?.TryEnqueue(() => _ = StartAuthorizeAsync());
        s_tray.ExitRequested += () => s_dispatcherQueue?.TryEnqueue(ExitApplication);
        s_tray.Start();

        AppSettings.Current.DataSettingsChanged += () => s_dispatcherQueue?.TryEnqueue(() =>
        {
            ApplyTimerSettings();
            RequestRefresh();
        });

        s_refreshTimer = new DispatcherTimer();
        s_refreshTimer.Tick += (_, _) => RequestRefresh();
        ApplyTimerSettings();
        RequestRefresh();
    }

    public static void ApplyTimerSettings()
    {
        if (s_refreshTimer == null) return;
        s_refreshTimer.Interval = TimeSpan.FromSeconds(AppSettings.Current.RefreshIntervalSeconds);
        if (AppSettings.Current.AutoRefreshEnabled)
        {
            if (!s_refreshTimer.IsEnabled) s_refreshTimer.Start();
        }
        else
        {
            s_refreshTimer.Stop();
        }
    }

    public static async Task<bool> StartAuthorizeAsync()
    {
        if (s_authorizing || s_lifetime == null || s_lifetime.IsCancellationRequested) return false;
        s_authorizing = true;
        s_taskbarBar?.UpdateStatus("等待授权…", isWarning: true);
        s_tray?.UpdateTooltip(null, "请在浏览器中完成 TikTok 授权…");
        s_flyoutWindow?.SetAuthorizing(true);

        try
        {
            bool ok = await DataService.AuthorizeInteractiveAsync(s_lifetime.Token);
            if (ok)
            {
                RequestRefresh();
            }
            else
            {
                s_taskbarBar?.UpdateStatus("未授权", isWarning: true);
            }
            return ok;
        }
        catch (Exception ex)
        {
            s_taskbarBar?.UpdateStatus("授权失败", isWarning: true);
            s_flyoutWindow?.SetError($"授权失败：{ex.Message}", authRequired: true);
            return false;
        }
        finally
        {
            s_authorizing = false;
            s_flyoutWindow?.SetAuthorizing(false);
        }
    }

    public static async void RequestRefresh()
    {
        if (s_refreshing || s_lifetime == null || s_lifetime.IsCancellationRequested) return;
        s_refreshing = true;
        s_flyoutWindow?.SetRefreshing(true);

        try
        {
            var metrics = await DataService.GetTodayAsync(s_lifetime.Token);
            if (s_lifetime.IsCancellationRequested) return;

            s_taskbarBar?.Update(metrics);
            s_tray?.UpdateTooltip(metrics);
            s_flyoutWindow?.SetMetrics(metrics);
        }
        catch (OperationCanceledException) { }
        catch (McpUnauthorizedException ex)
        {
            s_taskbarBar?.UpdateStatus("未授权", isWarning: true);
            s_tray?.UpdateTooltip(null, "未授权 · 请点击菜单授权 TikTok");
            s_flyoutWindow?.SetError(ex.Message, authRequired: true);
        }
        catch (Exception ex)
        {
            s_taskbarBar?.UpdateStatus("连接异常", isWarning: true);
            s_tray?.UpdateTooltip(null, $"异常: {ex.Message}");
            s_flyoutWindow?.SetError(ex.Message, authRequired: false);
        }
        finally
        {
            s_refreshing = false;
            s_flyoutWindow?.SetRefreshing(false);
        }
    }

    public static void ShowSettingsWindow()
    {
        s_dispatcherQueue?.TryEnqueue(() =>
        {
            if (s_settingsWindow == null)
            {
                s_settingsWindow = new SettingsWindow();
                s_settingsWindow.Closed += (_, _) => s_settingsWindow = null;
            }
            s_settingsWindow.Activate();
        });
    }

    private static void SynchronizeAutoStartPath()
    {
        const string runRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string appRunName = "TikTokMonitor";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runRegKey, true);
            if (key?.GetValue(appRunName) == null) return;
            string exePath = Environment.ProcessPath ?? "";
            if (!string.IsNullOrEmpty(exePath))
                key.SetValue(appRunName, $"\"{exePath}\"");
        }
        catch { }
    }

    public static void ExitApplication()
    {
        try
        {
            s_refreshTimer?.Stop();
            s_lifetime?.Cancel();
            s_tray?.Dispose();
            s_taskbarBar?.Dispose();
            McpService.Dispose();
            s_lifetime?.Dispose();
            s_singleInstanceMutex?.ReleaseMutex();
            s_singleInstanceMutex?.Dispose();
        }
        catch { }
        Environment.Exit(0);
    }
}
