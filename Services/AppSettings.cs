using System.Globalization;
using Microsoft.Win32;

namespace TikTokMonitor.Services;

public sealed class AppSettings
{
    private const string RegSubKey = @"Software\TikTokMonitor";
    public const string AllStoresId = "__ALL__";

    public static AppSettings Current { get; } = new();

    public event Action? AppearanceChanged;
    public event Action? DataSettingsChanged;
    public event Action? CardSortChanged;

    public bool ShowTaskbarBar
    {
        get => GetInt("ShowTaskbarBar", 1) != 0;
        set { SetInt("ShowTaskbarBar", value ? 1 : 0); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarPosition
    {
        get => Math.Clamp(GetInt("TaskbarBarPosition", 2), 0, 2);
        set { SetInt("TaskbarBarPosition", Math.Clamp(value, 0, 2)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarWidth
    {
        get => Math.Clamp(GetInt("TaskbarBarWidth", 220), 140, 360);
        set { SetInt("TaskbarBarWidth", Math.Clamp(value, 140, 360)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarHeight
    {
        get => Math.Clamp(GetInt("TaskbarBarHeight", 32), 24, 48);
        set { SetInt("TaskbarBarHeight", Math.Clamp(value, 24, 48)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarOffsetY
    {
        get => Math.Clamp(GetInt("TaskbarBarOffsetY", 0), -12, 12);
        set { SetInt("TaskbarBarOffsetY", Math.Clamp(value, -12, 12)); AppearanceChanged?.Invoke(); }
    }

    public bool ShowTaskbarBarIcon
    {
        get => GetInt("ShowTaskbarBarIcon", 1) != 0;
        set { SetInt("ShowTaskbarBarIcon", value ? 1 : 0); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarSpacing
    {
        get => Math.Clamp(GetInt("TaskbarBarSpacing", 2), 0, 8);
        set { SetInt("TaskbarBarSpacing", Math.Clamp(value, 0, 8)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarIconSize
    {
        get => Math.Clamp(GetInt("TaskbarBarIconSize", 18), 12, 28);
        set { SetInt("TaskbarBarIconSize", Math.Clamp(value, 12, 28)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarIconOffsetY
    {
        get => Math.Clamp(GetInt("TaskbarBarIconOffsetY", 0), -8, 8);
        set { SetInt("TaskbarBarIconOffsetY", Math.Clamp(value, -8, 8)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarFontSize
    {
        get => Math.Clamp(GetInt("TaskbarBarFontSize", 11), 9, 16);
        set { SetInt("TaskbarBarFontSize", Math.Clamp(value, 9, 16)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarIconColorMode
    {
        get => Math.Clamp(GetInt("TaskbarBarIconColor", 0), 0, 2);
        set { SetInt("TaskbarBarIconColor", Math.Clamp(value, 0, 2)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarIconAlign
    {
        get => Math.Clamp(GetInt("TaskbarBarIconAlign", 0), 0, 1);
        set { SetInt("TaskbarBarIconAlign", Math.Clamp(value, 0, 1)); AppearanceChanged?.Invoke(); }
    }

    public int TaskbarBarColorMode
    {
        get => Math.Clamp(GetInt("TaskbarBarColor", 0), 0, 2);
        set { SetInt("TaskbarBarColor", Math.Clamp(value, 0, 2)); AppearanceChanged?.Invoke(); }
    }

    /// <summary>0 = 消耗, 1 = GMV, 2 = ROI, 3 = 订单量, 4 = CPO</summary>
    public int TaskbarBarPrimaryMetric
    {
        get
        {
            if (TryGetInt("TaskbarBarPrimaryMetric", out int v))
                return Math.Clamp(v, 0, 4);
            return GetInt("TaskbarBarDisplayMode", 0) == 1 ? 1 : 0;
        }
        set { SetInt("TaskbarBarPrimaryMetric", Math.Clamp(value, 0, 4)); AppearanceChanged?.Invoke(); }
    }

    /// <summary>0 = 消耗, 1 = GMV, 2 = ROI, 3 = 订单量, 4 = CPO</summary>
    public int TaskbarBarSecondaryMetric
    {
        get
        {
            if (TryGetInt("TaskbarBarSecondaryMetric", out int v))
                return Math.Clamp(v, 0, 4);
            return GetInt("TaskbarBarDisplayMode", 0) == 2 ? 3 : 2;
        }
        set { SetInt("TaskbarBarSecondaryMetric", Math.Clamp(value, 0, 4)); AppearanceChanged?.Invoke(); }
    }

    /// <summary>0 = Orders, 1 = ROI, 2 = Spend, 3 = CPO</summary>
    public int CampaignSortField
    {
        get => Math.Clamp(GetInt("CampaignSortField", 2), 0, 3);
        set { SetInt("CampaignSortField", Math.Clamp(value, 0, 3)); CardSortChanged?.Invoke(); }
    }

    /// <summary>true = Descending, false = Ascending</summary>
    public bool CampaignSortDescending
    {
        get => GetInt("CampaignSortDescending", 1) != 0;
        set { SetInt("CampaignSortDescending", value ? 1 : 0); CardSortChanged?.Invoke(); }
    }

    public string SelectedAdvertiserId
    {
        get => GetString("SelectedAdvertiserId", "");
        set { SetString("SelectedAdvertiserId", value.Trim()); DataSettingsChanged?.Invoke(); }
    }

    public string SelectedStoreId
    {
        get => GetString("SelectedStoreId", "");
        set { SetString("SelectedStoreId", value.Trim()); DataSettingsChanged?.Invoke(); }
    }

    public string CustomDisplayName
    {
        get => GetString("CustomDisplayName", "");
        set { SetString("CustomDisplayName", value.Trim()); AppearanceChanged?.Invoke(); DataSettingsChanged?.Invoke(); }
    }

    public int RefreshIntervalSeconds
    {
        get => Math.Clamp(GetInt("RefreshIntervalSeconds", 30), 10, 600);
        set { SetInt("RefreshIntervalSeconds", Math.Clamp(value, 10, 600)); DataSettingsChanged?.Invoke(); }
    }

    public bool AutoRefreshEnabled
    {
        get => GetInt("AutoRefreshEnabled", 1) != 0;
        set { SetInt("AutoRefreshEnabled", value ? 1 : 0); DataSettingsChanged?.Invoke(); }
    }

    private static bool TryGetInt(string name, out int value)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegSubKey, false);
            if (key?.GetValue(name) is int v)
            {
                value = v;
                return true;
            }
        }
        catch { }
        value = 0;
        return false;
    }

    private static int GetInt(string name, int fallback) =>
        TryGetInt(name, out int v) ? v : fallback;

    private static void SetInt(string name, int value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegSubKey);
            key?.SetValue(name, value, RegistryValueKind.DWord);
        }
        catch { }
    }

    private static string GetString(string name, string fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegSubKey, false);
            if (key?.GetValue(name) is string s) return s;
        }
        catch { }
        return fallback;
    }

    private static void SetString(string name, string value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegSubKey);
            key?.SetValue(name, value, RegistryValueKind.String);
        }
        catch { }
    }
}
