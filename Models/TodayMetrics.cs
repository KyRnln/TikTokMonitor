namespace TikTokMonitor.Models;

public sealed record HourlyMetric(
    int Hour,
    decimal Spend,
    decimal NetCost,
    decimal Revenue,
    decimal Roi,
    int Orders,
    decimal CostPerOrder)
{
    public string HourLabel => $"{Hour:00}:00";
}

public sealed record CampaignMetric(
    string CampaignId,
    string CampaignName,
    string OperationStatus,
    decimal Spend,
    decimal NetCost,
    decimal Revenue,
    decimal Roi,
    int Orders,
    decimal CostPerOrder,
    decimal RoasBid,
    decimal TargetRoiBudget,
    decimal MaxDeliveryBudget,
    string StoreName = "",
    IReadOnlyList<HourlyMetric>? HourlySeries = null,
    int CampaignCount = 0,
    int ActiveCampaignCount = 0)
{
    public IReadOnlyList<HourlyMetric> HourlyList => HourlySeries ?? Array.Empty<HourlyMetric>();
}

public sealed record AdvertiserSummary(
    string AdvertiserId,
    string Name,
    string Currency,
    string Timezone,
    decimal Balance,
    string Status);

public sealed record StoreSummary(
    string StoreId,
    string StoreName,
    string StoreCode,
    bool IsGmvMaxAvailable,
    IReadOnlyList<string> Regions);

public sealed record McpAuthStatus(
    bool IsAuthorized,
    int ExpiresInSeconds,
    bool HasRefreshToken,
    string OfficialEndpoint,
    string? ErrorMessage = null);

public sealed record TodayMetrics(
    DateOnly Date,
    decimal Spend,
    decimal Revenue,
    int Orders,
    int ProductClicks,
    DateTimeOffset UpdatedAt,
    decimal NetCost = 0m,
    decimal? ReportedRoi = null,
    decimal? ReportedCpo = null,
    decimal? Balance = null,
    string Currency = "USD",
    string Timezone = "Asia/Shanghai",
    string AdvertiserId = "",
    string AdvertiserName = "",
    string StoreId = "",
    string StoreName = "",
    IReadOnlyList<StoreSummary>? AvailableStores = null,
    IReadOnlyList<CampaignMetric>? Campaigns = null,
    IReadOnlyList<HourlyMetric>? HourlySeries = null)
{
    public decimal Roi => ReportedRoi is > 0m ? ReportedRoi.Value : (Spend > 0m ? Revenue / Spend : 0m);
    public decimal CostPerOrder => ReportedCpo is > 0m ? ReportedCpo.Value : (Orders > 0 ? Spend / Orders : 0m);
    public IReadOnlyList<StoreSummary> StoreList => AvailableStores ?? Array.Empty<StoreSummary>();
    public IReadOnlyList<CampaignMetric> CampaignList => Campaigns ?? Array.Empty<CampaignMetric>();
    public IReadOnlyList<HourlyMetric> HourlyList => HourlySeries ?? Array.Empty<HourlyMetric>();
}
