using TikTokMonitor.Models;

namespace TikTokMonitor.Services;

public interface ITikTokDataService
{
    Task<TodayMetrics> GetTodayAsync(CancellationToken cancellationToken = default);
    Task<McpAuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken = default);
    Task<bool> AuthorizeInteractiveAsync(CancellationToken cancellationToken = default);
    Task LogoutAsync(CancellationToken cancellationToken = default);
    Task<(IReadOnlyList<AdvertiserSummary> Advertisers, IReadOnlyList<StoreSummary> Stores)> DiscoverAccountsAsync(
        string? advertiserId = null, bool forceRefresh = false, CancellationToken cancellationToken = default);
}
