using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using TikTokMonitor.Models;
using TikTokMonitor.Services;
using Windows.Graphics;

namespace TikTokMonitor.Views;

public sealed partial class SettingsWindow : Window
{
    private readonly AppWindow _appWindow;
    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunName = "TikTokMonitor";

    public SettingsWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };

        nint hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        uint dpi = GetDpiForWindow(hWnd);
        if (dpi == 0) dpi = 96;
        double scale = dpi / 96.0;

        int winW = (int)Math.Round(960 * scale);
        int winH = (int)Math.Round(680 * scale);

        GetCursorPos(out var pt);
        nint hMon = MonitorFromPoint(pt, 2);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(hMon, ref mi);

        int posX = mi.rcWork.Left + (mi.rcWork.Right - mi.rcWork.Left - winW) / 2;
        int posY = mi.rcWork.Top + (mi.rcWork.Bottom - mi.rcWork.Top - winH) / 2;
        _appWindow.MoveAndResize(new RectInt32(posX, posY, winW, winH));
        Title = "TikTok Monitor 设置";

        NavView.SelectedItem = NavView.MenuItems[0];
        LoadPersonalizationPage();
    }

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

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item)
        {
            switch (item.Tag?.ToString())
            {
                case "Personalization": LoadPersonalizationPage(); break;
                case "DataSource": LoadDataSourcePage(); break;
                case "General": LoadGeneralPage(); break;
                case "About": LoadAboutPage(); break;
            }
        }
    }

    private void LoadPersonalizationPage()
    {
        ContentArea.Children.Clear();
        AddHeader("个性化设置", "自定义任务栏常驻数据条的外观、尺寸、位置与显示指标");

        var cfg = AppSettings.Current;

        var toggleBar = CreateCompactToggle(cfg.ShowTaskbarBar);
        toggleBar.Toggled += (_, _) => cfg.ShowTaskbarBar = toggleBar.IsOn;
        ContentArea.Children.Add(CreateSettingCard("显示任务栏常驻数据条", "在 Windows 11 任务栏上常驻显示今日 TikTok 投放数据与分时折线图", toggleBar));

        // 任务栏展示指标：左侧主指标 + 右侧强调指标（折线图同步右侧指标）
        string[] metricLabels = { "消耗", "GMV", "ROI", "订单量", "CPO" };
        var primaryMetricCombo = new ComboBox { Width = 116 };
        var secondaryMetricCombo = new ComboBox { Width = 116 };
        foreach (var label in metricLabels)
        {
            primaryMetricCombo.Items.Add(label);
            secondaryMetricCombo.Items.Add(label);
        }
        primaryMetricCombo.SelectedIndex = cfg.TaskbarBarPrimaryMetric;
        primaryMetricCombo.SelectionChanged += (_, _) => cfg.TaskbarBarPrimaryMetric = primaryMetricCombo.SelectedIndex;

        secondaryMetricCombo.SelectedIndex = cfg.TaskbarBarSecondaryMetric;
        secondaryMetricCombo.SelectionChanged += (_, _) => cfg.TaskbarBarSecondaryMetric = secondaryMetricCombo.SelectedIndex;

        var metricPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        metricPanel.Children.Add(primaryMetricCombo);
        metricPanel.Children.Add(secondaryMetricCombo);
        ContentArea.Children.Add(CreateSettingCard("任务栏展示指标", "分别选择任务栏常驻数据条左侧与右侧显示的指标（折线图同步右侧指标）", metricPanel));

        var posCombo = new ComboBox { Width = 240 };
        posCombo.Items.Add("靠左侧 (小组件)");
        posCombo.Items.Add("居中空白区域");
        posCombo.Items.Add("靠右侧 (系统托盘)");
        posCombo.SelectedIndex = cfg.TaskbarBarPosition;
        posCombo.SelectionChanged += (_, _) => cfg.TaskbarBarPosition = posCombo.SelectedIndex;
        ContentArea.Children.Add(CreateSettingCard("常驻数据条位置", "设置常驻数据条在 Windows 11 任务栏中的停靠位置", posCombo));

        ContentArea.Children.Add(CreateSliderCard(
            "数据条宽度调节", "调整任务栏常驻数据条的总宽度 (140 ~ 360 像素)",
            140, 360, 5, cfg.TaskbarBarWidth, "px",
            val => cfg.TaskbarBarWidth = val));

        ContentArea.Children.Add(CreateSliderCard(
            "数据条上下高度", "调整任务栏常驻数据条与折线图区域的总高度 (24 ~ 48 像素)",
            24, 48, 1, cfg.TaskbarBarHeight, "px",
            val => cfg.TaskbarBarHeight = val));

        ContentArea.Children.Add(CreateSliderCard(
            "数据条上下偏移", "微调任务栏常驻数据条在任务栏中的垂直位置 (-12 ~ +12 像素)",
            -12, 12, 1, cfg.TaskbarBarOffsetY, "px",
            val => cfg.TaskbarBarOffsetY = val));

        var alignCombo = new ComboBox { Width = 240 };
        alignCombo.Items.Add("左侧 (默认)");
        alignCombo.Items.Add("右侧");
        alignCombo.SelectedIndex = cfg.TaskbarBarIconAlign;
        alignCombo.SelectionChanged += (_, _) => cfg.TaskbarBarIconAlign = alignCombo.SelectedIndex;
        ContentArea.Children.Add(CreateSettingCard("图标对齐位置", "选择任务栏指标图标显示在文字左侧或右侧", alignCombo));

        // 图标大小滑块 + 最右侧图标显示开关
        var iconSizeSlider = new Slider { Minimum = 12, Maximum = 28, StepFrequency = 1, Value = cfg.TaskbarBarIconSize, Width = 160, IsEnabled = cfg.ShowTaskbarBarIcon };
        var iconSizeText = new TextBlock { Text = $"{cfg.TaskbarBarIconSize} px", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 12, 0), MinWidth = 44, Opacity = cfg.ShowTaskbarBarIcon ? 1.0 : 0.4 };
        var showIconToggle = CreateCompactToggle(cfg.ShowTaskbarBarIcon);
        iconSizeSlider.ValueChanged += (_, e) =>
        {
            int val = (int)Math.Round(e.NewValue);
            iconSizeText.Text = $"{val} px";
            cfg.TaskbarBarIconSize = val;
        };

        var iconOffsetSlider = new Slider { Minimum = -8, Maximum = 8, StepFrequency = 1, Value = cfg.TaskbarBarIconOffsetY, Width = 200, IsEnabled = cfg.ShowTaskbarBarIcon };
        var iconOffsetText = new TextBlock { Text = $"{cfg.TaskbarBarIconOffsetY} px", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), MinWidth = 52, Opacity = cfg.ShowTaskbarBarIcon ? 1.0 : 0.4 };
        iconOffsetSlider.ValueChanged += (_, e) =>
        {
            int val = (int)Math.Round(e.NewValue);
            iconOffsetText.Text = $"{val} px";
            cfg.TaskbarBarIconOffsetY = val;
        };
        var iconOffsetPanel = new StackPanel { Orientation = Orientation.Horizontal };
        iconOffsetPanel.Children.Add(iconOffsetSlider);
        iconOffsetPanel.Children.Add(iconOffsetText);

        showIconToggle.Toggled += (_, _) =>
        {
            bool enabled = showIconToggle.IsOn;
            cfg.ShowTaskbarBarIcon = enabled;
            iconSizeSlider.IsEnabled = enabled;
            iconSizeText.Opacity = enabled ? 1.0 : 0.4;
            iconOffsetSlider.IsEnabled = enabled;
            iconOffsetText.Opacity = enabled ? 1.0 : 0.4;
        };

        var iconSizePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        iconSizePanel.Children.Add(iconSizeSlider);
        iconSizePanel.Children.Add(iconSizeText);
        iconSizePanel.Children.Add(showIconToggle);
        ContentArea.Children.Add(CreateSettingCard("图标显示与大小", "可调整任务栏指标图标尺寸 (12 ~ 28 像素)，并在右侧开关显示或隐藏", iconSizePanel));

        ContentArea.Children.Add(CreateSettingCard("图标上下偏移", "微调图标的垂直居中位置 (-8 ~ +8 像素)", iconOffsetPanel));

        ContentArea.Children.Add(CreateSliderCard(
            "字体文本大小", "调整数据条上方名称与数值文本的字号 (9 ~ 16 磅)",
            9, 16, 1, cfg.TaskbarBarFontSize, "pt",
            val => cfg.TaskbarBarFontSize = val));

        ContentArea.Children.Add(CreateSliderCard(
            "折线图高度", "调整文字行与下方分时折线图的高度空间 (0 ~ 8 像素)",
            0, 8, 1, cfg.TaskbarBarSpacing, "px",
            val => cfg.TaskbarBarSpacing = val));

        var iconColorCombo = new ComboBox { Width = 240 };
        iconColorCombo.Items.Add("跟随系统主题 (默认)");
        iconColorCombo.Items.Add("纯黑色");
        iconColorCombo.Items.Add("系统强调色");
        iconColorCombo.SelectedIndex = cfg.TaskbarBarIconColorMode;
        iconColorCombo.SelectionChanged += (_, _) => cfg.TaskbarBarIconColorMode = iconColorCombo.SelectedIndex;
        ContentArea.Children.Add(CreateSettingCard("图标颜色模式", "设置任务栏数据条图标的色彩样式", iconColorCombo));

        var barColorCombo = new ComboBox { Width = 240 };
        barColorCombo.Items.Add("跟随系统主题 (默认)");
        barColorCombo.Items.Add("纯黑色");
        barColorCombo.Items.Add("系统强调色");
        barColorCombo.SelectedIndex = cfg.TaskbarBarColorMode;
        barColorCombo.SelectionChanged += (_, _) => cfg.TaskbarBarColorMode = barColorCombo.SelectedIndex;
        ContentArea.Children.Add(CreateSettingCard("折线与强调色", "设置分时折线图及右侧指标的色彩模式", barColorCombo));

        // 卡片排序方式：参数一（订单量 / ROI / 消耗 / CPO），参数二（正序 / 倒序）
        var sortFieldCombo = new ComboBox { Width = 120 };
        sortFieldCombo.Items.Add("订单量");
        sortFieldCombo.Items.Add("ROI");
        sortFieldCombo.Items.Add("消耗");
        sortFieldCombo.Items.Add("CPO");
        sortFieldCombo.SelectedIndex = cfg.CampaignSortField;
        sortFieldCombo.SelectionChanged += (_, _) => cfg.CampaignSortField = sortFieldCombo.SelectedIndex;

        var sortDirCombo = new ComboBox { Width = 112 };
        sortDirCombo.Items.Add("正序");
        sortDirCombo.Items.Add("倒序");
        sortDirCombo.SelectedIndex = cfg.CampaignSortDescending ? 1 : 0;
        sortDirCombo.SelectionChanged += (_, _) => cfg.CampaignSortDescending = sortDirCombo.SelectedIndex == 1;

        var sortPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sortPanel.Children.Add(sortFieldCombo);
        sortPanel.Children.Add(sortDirCombo);
        ContentArea.Children.Add(CreateSettingCard("卡片排序方式", "设置悬浮概览中计划卡片的排序指标与升降序方向", sortPanel));
    }

    private async void LoadDataSourcePage()
    {
        ContentArea.Children.Clear();
        AddHeader("账户与店铺管理", "内置 TikTok for Business 官方 MCP OAuth 2.1 + PKCE 授权，支持单广告户多店铺切换");

        var cfg = AppSettings.Current;

        // 1. Built-in MCP authorization card
        var statusTitle = new TextBlock { Text = "正在检查内置 MCP 授权状态…", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var statusSub = new TextBlock
        {
            Text = McpTikTokDataService.OfficialMcpEndpoint,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
        };
        var statusInfoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3, Margin = new Thickness(0, 0, 12, 0) };
        statusInfoPanel.Children.Add(statusTitle);
        statusInfoPanel.Children.Add(statusSub);

        var authBtn = new Button { Content = "授权 TikTok" };
        var logoutBtn = new Button { Content = "注销凭据" };
        var reloadBtn = new Button { Content = "刷新列表" };
        var statusBtnPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        statusBtnPanel.Children.Add(authBtn);
        statusBtnPanel.Children.Add(logoutBtn);
        statusBtnPanel.Children.Add(reloadBtn);

        var statusCardGrid = new Grid();
        statusCardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusCardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusCardGrid.Children.Add(statusInfoPanel);
        Grid.SetColumn(statusBtnPanel, 1);
        statusCardGrid.Children.Add(statusBtnPanel);
        ContentArea.Children.Add(CreateCardBorder(statusCardGrid));

        // 2. Advertiser & Multi-Store Selector Card
        var advCombo = new ComboBox { Width = 420, PlaceholderText = "请先完成 TikTok 授权" };
        var storeCombo = new ComboBox { Width = 420, PlaceholderText = "选择要监控的 TikTok Shop" };
        var storeHint = new TextBlock
        {
            Text = "切换广告账户后会自动加载该账户绑定的所有店铺；支持单店铺监控或多店铺汇总。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
        };

        var aliasBox = new TextBox
        {
            Text = cfg.CustomDisplayName,
            Header = "自定义显示名称 (留空则显示店铺名)",
            Width = 420,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var saveAcctBtn = new Button { Content = "保存设置", HorizontalAlignment = HorizontalAlignment.Left };

        var acctStack = new StackPanel { Spacing = 10 };
        acctStack.Children.Add(new TextBlock { Text = "广告账户与绑定店铺", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        acctStack.Children.Add(new TextBlock { Text = "广告账户 (Advertiser)", FontSize = 11, Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128)) });
        acctStack.Children.Add(advCombo);
        acctStack.Children.Add(new TextBlock { Text = "绑定店铺 (TikTok Shop)", FontSize = 11, Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128)) });
        acctStack.Children.Add(storeCombo);
        acctStack.Children.Add(storeHint);
        acctStack.Children.Add(aliasBox);
        acctStack.Children.Add(saveAcctBtn);
        ContentArea.Children.Add(CreateCardBorder(acctStack));

        List<AdvertiserSummary> discoveredAdvs = new();
        List<(string Id, string Label)> storeOptions = new();
        bool suppressEvents = false;

        void PopulateStores(IReadOnlyList<StoreSummary> stores)
        {
            suppressEvents = true;
            try
            {
                storeCombo.Items.Clear();
                storeOptions.Clear();

                var gmvMaxStores = stores.Where(s => s.IsGmvMaxAvailable).ToList();
                if (gmvMaxStores.Count > 1)
                {
                    storeOptions.Add((AppSettings.AllStoresId, $"全部 GMV Max 店铺汇总 ({gmvMaxStores.Count} 家)"));
                }
                foreach (var s in stores)
                {
                    string reg = s.Regions.Count > 0 ? $" [{string.Join(",", s.Regions)}]" : "";
                    string tag = s.IsGmvMaxAvailable ? "GMV Max 可用" : "未开通 GMV Max";
                    storeOptions.Add((s.StoreId, $"{s.StoreName}{reg} ({s.StoreId}) · {tag}"));
                }

                int selIdx = -1;
                for (int i = 0; i < storeOptions.Count; i++)
                {
                    storeCombo.Items.Add(storeOptions[i].Label);
                    if (string.Equals(storeOptions[i].Id, cfg.SelectedStoreId, StringComparison.Ordinal))
                        selIdx = i;
                }
                if (selIdx >= 0) storeCombo.SelectedIndex = selIdx;
                else if (storeOptions.Count > 0) storeCombo.SelectedIndex = 0;

                storeHint.Text = stores.Count == 0
                    ? "当前广告账户未绑定可用的 TikTok Shop（将尝试读取标准竞价广告数据）。"
                    : $"已检测到 {stores.Count} 个绑定店铺（其中 {gmvMaxStores.Count} 个支持 GMV Max 报表）。";
            }
            finally
            {
                suppressEvents = false;
            }
        }

        async Task RefreshStatusAndAccountsAsync(bool forceRefresh = false)
        {
            var mcp = App.McpService;
            var st = await mcp.GetAuthStatusAsync();
            if (st.IsAuthorized)
            {
                statusTitle.Text = "TikTok 官方 MCP 已授权";
                statusSub.Text = $"Access Token 剩余约 {Math.Max(1, st.ExpiresInSeconds / 60)} 分钟（自动续期 · 凭据已加密保存）\n{st.OfficialEndpoint}";
                authBtn.Content = "重新授权";
                logoutBtn.IsEnabled = true;
            }
            else
            {
                statusTitle.Text = "尚未授权 TikTok 广告账户";
                statusSub.Text = $"{st.ErrorMessage ?? "请点击授权按钮完成 OAuth 2.1 + PKCE 登录"}\n{st.OfficialEndpoint}";
                authBtn.Content = "授权 TikTok";
                logoutBtn.IsEnabled = st.HasRefreshToken;
            }

            if (st.IsAuthorized)
            {
                try
                {
                    var (advs, stores) = await mcp.DiscoverAccountsAsync(null, forceRefresh);
                    suppressEvents = true;
                    try
                    {
                        discoveredAdvs = advs.ToList();
                        advCombo.Items.Clear();
                        int selAdvIdx = -1;
                        for (int i = 0; i < discoveredAdvs.Count; i++)
                        {
                            var a = discoveredAdvs[i];
                            advCombo.Items.Add($"{a.Name} ({a.AdvertiserId}) · {a.Currency} · 余额 ${a.Balance:N2}");
                            if (a.AdvertiserId == cfg.SelectedAdvertiserId) selAdvIdx = i;
                        }
                        if (selAdvIdx >= 0) advCombo.SelectedIndex = selAdvIdx;
                        else if (discoveredAdvs.Count > 0) advCombo.SelectedIndex = 0;
                    }
                    finally { suppressEvents = false; }

                    PopulateStores(stores);
                }
                catch (Exception ex)
                {
                    storeHint.Text = $"加载账户/店铺失败：{ex.Message}";
                }
            }
            else
            {
                advCombo.Items.Clear();
                storeCombo.Items.Clear();
            }
        }

        advCombo.SelectionChanged += async (_, _) =>
        {
            if (suppressEvents) return;
            if (advCombo.SelectedIndex < 0 || advCombo.SelectedIndex >= discoveredAdvs.Count) return;
            string advId = discoveredAdvs[advCombo.SelectedIndex].AdvertiserId;
            cfg.SelectedAdvertiserId = advId;
            cfg.SelectedStoreId = "";
            try
            {
                var (_, stores) = await App.McpService.DiscoverAccountsAsync(advId, forceRefresh: false);
                PopulateStores(stores);
                if (storeOptions.Count > 0)
                    cfg.SelectedStoreId = storeOptions[0].Id;
            }
            catch (Exception ex)
            {
                storeHint.Text = $"加载该账户店铺失败：{ex.Message}";
            }
        };

        storeCombo.SelectionChanged += (_, _) =>
        {
            if (suppressEvents) return;
            if (storeCombo.SelectedIndex >= 0 && storeCombo.SelectedIndex < storeOptions.Count)
            {
                cfg.SelectedStoreId = storeOptions[storeCombo.SelectedIndex].Id;
            }
        };

        authBtn.Click += async (_, _) =>
        {
            authBtn.IsEnabled = false;
            authBtn.Content = "等待浏览器授权…";
            await App.StartAuthorizeAsync();
            authBtn.IsEnabled = true;
            await RefreshStatusAndAccountsAsync(forceRefresh: true);
        };

        logoutBtn.Click += async (_, _) =>
        {
            await App.McpService.LogoutAsync();
            await RefreshStatusAndAccountsAsync();
            App.RequestRefresh();
        };

        reloadBtn.Click += async (_, _) =>
        {
            await RefreshStatusAndAccountsAsync(forceRefresh: true);
            App.RequestRefresh();
        };

        saveAcctBtn.Click += (_, _) =>
        {
            if (advCombo.SelectedIndex >= 0 && advCombo.SelectedIndex < discoveredAdvs.Count)
                cfg.SelectedAdvertiserId = discoveredAdvs[advCombo.SelectedIndex].AdvertiserId;
            if (storeCombo.SelectedIndex >= 0 && storeCombo.SelectedIndex < storeOptions.Count)
                cfg.SelectedStoreId = storeOptions[storeCombo.SelectedIndex].Id;
            cfg.CustomDisplayName = aliasBox.Text;
            App.RequestRefresh();
        };

        await RefreshStatusAndAccountsAsync();
    }

    private void LoadGeneralPage()
    {
        ContentArea.Children.Clear();
        AddHeader("常规与自启", "管理刷新周期、系统启动集成与程序生命周期");

        var cfg = AppSettings.Current;

        var autoRefreshToggle = CreateCompactToggle(cfg.AutoRefreshEnabled);
        autoRefreshToggle.Toggled += (_, _) =>
        {
            cfg.AutoRefreshEnabled = autoRefreshToggle.IsOn;
            App.ApplyTimerSettings();
        };
        ContentArea.Children.Add(CreateSettingCard("定时自动刷新", "按设定周期自动从 TikTok 官方 MCP 拉取最新投放数据", autoRefreshToggle));

        int[] intervals = { 15, 30, 60, 120, 300 };
        var intervalCombo = new ComboBox { Width = 240 };
        intervalCombo.Items.Add("每 15 秒");
        intervalCombo.Items.Add("每 30 秒 (默认)");
        intervalCombo.Items.Add("每 1 分钟");
        intervalCombo.Items.Add("每 2 分钟");
        intervalCombo.Items.Add("每 5 分钟");
        int idx = Array.IndexOf(intervals, cfg.RefreshIntervalSeconds);
        intervalCombo.SelectedIndex = idx >= 0 ? idx : 1;
        intervalCombo.SelectionChanged += (_, _) =>
        {
            if (intervalCombo.SelectedIndex >= 0 && intervalCombo.SelectedIndex < intervals.Length)
            {
                cfg.RefreshIntervalSeconds = intervals[intervalCombo.SelectedIndex];
                App.ApplyTimerSettings();
            }
        };
        ContentArea.Children.Add(CreateSettingCard("数据刷新周期", "设置后台轮询 TikTok Business MCP 报表的频率", intervalCombo));

        var autoStartToggle = CreateCompactToggle(CheckAutoStart());
        autoStartToggle.Toggled += (_, _) => SetAutoStart(autoStartToggle.IsOn);
        ContentArea.Children.Add(CreateSettingCard("开机自动启动", "登录 Windows 时自动在后台启动 TikTok Monitor 任务栏监控", autoStartToggle));

        var exitBtn = new Button { Content = "退出程序" };
        exitBtn.Click += (_, _) => App.ExitApplication();
        ContentArea.Children.Add(CreateSettingCard("退出 TikTok Monitor", "完全退出任务栏常驻监控与托盘服务", exitBtn));
    }

    private void LoadAboutPage()
    {
        ContentArea.Children.Clear();
        AddHeader("关于 TikTok Monitor", "适用于 Windows 11 的现代化 TikTok 广告数据任务栏监控工具");

        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(new TextBlock
        {
            Text = "TikTok Monitor 广告投放实时监控",
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        stack.Children.Add(new TextBlock
        {
            Text = "版本: 2.2.2 (内置 TikTok Business MCP + WinUI 3 Mica/Acrylic 版)\n开发架构: Windows App SDK (WinUI 3) + .NET 8 + GDI+ Layered Taskbar + 内置 OAuth 2.1/PKCE MCP 客户端",
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128)),
            FontSize = 13,
            LineHeight = 20
        });
        stack.Children.Add(new TextBlock
        {
            Text = "特性亮点:\n• 与 rapoo-tray-main 一致的 Windows 11 云母 (Mica) 设置窗与亚克力 (Acrylic) 滑出概览卡片\n• 透明无边框 GDI+ 任务栏常驻数据条，自适应深色/浅色主题与系统强调色\n• 内置 TikTok Business MCP 与 OAuth 2.1 + PKCE 授权（DPAPI 加密持久化），无需 Node.js 或外部代理\n• 支持单广告账户绑定多店铺切换与多店铺汇总监控，实时展示 GMV Max 消耗、GMV、ROI、订单与计划明细",
            Foreground = GetBrush("TextFillColorTertiaryBrush", Windows.UI.Color.FromArgb(140, 128, 128, 128)),
            FontSize = 12,
            LineHeight = 18
        });

        var card = CreateCardBorder(stack);
        card.CornerRadius = new CornerRadius(8);
        card.Padding = new Thickness(24);
        ContentArea.Children.Add(card);
    }

    private void AddHeader(string title, string subtitle)
    {
        var stack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        stack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 13,
            Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
        });
        ContentArea.Children.Add(stack);
    }

    private static ToggleSwitch CreateCompactToggle(bool isOn) => new()
    {
        IsOn = isOn,
        OnContent = "",
        OffContent = "",
        MinWidth = 0,
        Width = 42,
        Padding = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center
    };

    private Border CreateSliderCard(string title, string description, int min, int max, int step, int current, string unit, Action<int> onChanged)
    {
        var slider = new Slider { Minimum = min, Maximum = max, StepFrequency = step, Value = current, Width = 200 };
        var valueText = new TextBlock { Text = $"{current} {unit}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), MinWidth = 52 };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(slider);
        panel.Children.Add(valueText);

        slider.ValueChanged += (_, e) =>
        {
            int val = (int)Math.Round(e.NewValue);
            valueText.Text = $"{val} {unit}";
            onChanged(val);
        };
        return CreateSettingCard(title, description, panel);
    }

    private static Border CreateCardBorder(UIElement child) => new()
    {
        Background = GetBrush("CardBackgroundFillColorDefaultBrush", Windows.UI.Color.FromArgb(20, 128, 128, 128)),
        BorderBrush = GetBrush("CardStrokeColorDefaultBrush", Windows.UI.Color.FromArgb(30, 128, 128, 128)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(16, 12, 16, 12),
        Child = child
    };

    private static Border CreateSettingCard(string title, string description, FrameworkElement actionControl)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Margin = new Thickness(0, 0, 16, 0) };
        textPanel.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Medium });
        if (!string.IsNullOrEmpty(description))
        {
            textPanel.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(180, 128, 128, 128))
            });
        }

        Grid.SetColumn(textPanel, 0);
        grid.Children.Add(textPanel);
        Grid.SetColumn(actionControl, 1);
        grid.Children.Add(actionControl);

        return CreateCardBorder(grid);
    }

    private static bool CheckAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, false);
            return key?.GetValue(AppRunName) != null;
        }
        catch { return false; }
    }

    private static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, true);
            if (key == null) return;
            if (enable)
            {
                string exePath = Environment.ProcessPath ?? "";
                if (!string.IsNullOrEmpty(exePath))
                    key.SetValue(AppRunName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(AppRunName, false);
            }
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);
}
