using TikTokMonitor.Models;

namespace TikTokMonitor.Services;

/// <summary>Tray commands are raised on the owning window's UI thread.</summary>
public interface ITrayService : IDisposable
{
    event Action? ShowRequested;
    event Action? SettingsRequested;
    event Action? RefreshRequested;
    event Action? AuthorizeRequested;
    event Action? ExitRequested;
    bool IsAvailable { get; }
    bool Start();
    void UpdateTooltip(TodayMetrics? metrics, string? statusOverride = null);
}
