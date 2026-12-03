// ===========================================================================
// BoxPhone.Application.Orders — OrderQuerySupport
//
// Shared EF Core SQLite filtering, sorting, KPI aggregation, and pagination
// used consistently by REST listing endpoints and Excel (.xlsx) exports.
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Application.Orders;

public sealed record OrderQueryFilter(
    string                       DateKey,
    string?                      DeviceSerial    = null,
    string?                      AccountUsername = null,
    ShopeeOrderStatus?           Status          = null,
    string?                      Search          = null,
    IReadOnlyCollection<string>? AllowedSerials  = null,
    string?                      SortBy          = null,
    bool                         SortDesc        = true)
{
    public bool HasUserSubFilters
        => !string.IsNullOrWhiteSpace(DeviceSerial)
        || !string.IsNullOrWhiteSpace(AccountUsername)
        || Status.HasValue
        || !string.IsNullOrWhiteSpace(Search);
}

public sealed record OrderKpiSummary(
    int Total,
    int Completed,
    int InTransit,
    int CancelledOrFailed,
    int SyncedToT3);

public static class OrderQuerySupport
{
    public static IQueryable<ShopeeOrderEntity> BuildFilteredQuery(
        IQueryable<ShopeeOrderEntity> source,
        OrderQueryFilter              filter,
        bool                          includeStatusAndSearch = true)
    {
        var query = source.Where(o => o.OrderDateKey == filter.DateKey);

        if (filter.AllowedSerials is not null)
        {
            if (filter.AllowedSerials.Count == 0)
                return query.Where(_ => false);

            var allowedList = filter.AllowedSerials.ToList();
            query = query.Where(o => allowedList.Contains(o.DeviceSerial));
        }

        if (!string.IsNullOrWhiteSpace(filter.DeviceSerial))
        {
            string s = filter.DeviceSerial.Trim();
            query = query.Where(o => o.DeviceSerial == s);
        }

        if (!string.IsNullOrWhiteSpace(filter.AccountUsername))
        {
            string accLower = filter.AccountUsername.Trim().ToLowerInvariant();
            query = query.Where(o => o.AccountUsername.ToLower() == accLower);
        }

        if (includeStatusAndSearch && filter.Status.HasValue)
        {
            var st = filter.Status.Value;
            query = query.Where(o => o.Status == st);
        }

        if (includeStatusAndSearch && !string.IsNullOrWhiteSpace(filter.Search))
        {
            string pattern = $"%{EscapeLikePattern(filter.Search.Trim())}%";
            query = query.Where(o =>
                EF.Functions.Like(o.OrderSn, pattern, "\\")
                || (o.TrackingNumber != null && EF.Functions.Like(o.TrackingNumber, pattern, "\\"))
                || EF.Functions.Like(o.AccountUsername, pattern, "\\")
                || EF.Functions.Like(o.CustomerName, pattern, "\\")
                || EF.Functions.Like(o.DeviceSerial, pattern, "\\"));
        }

        return query;
    }

    public static IOrderedQueryable<ShopeeOrderEntity> ApplySorting(
        IQueryable<ShopeeOrderEntity> query,
        string?                       sortBy,
        bool                          descending = true)
    {
        string key = (sortBy ?? "createdUtc").Trim().ToLowerInvariant();
        return (key, descending) switch
        {
            ("lastcheckedutc", true)   => query.OrderByDescending(o => o.LastCheckedUtc).ThenByDescending(o => o.OrderSn),
            ("lastcheckedutc", false)  => query.OrderBy(o => o.LastCheckedUtc).ThenBy(o => o.OrderSn),
            ("ordersn", true)          => query.OrderByDescending(o => o.OrderSn),
            ("ordersn", false)         => query.OrderBy(o => o.OrderSn),
            ("deviceserial", true)     => query.OrderByDescending(o => o.DeviceSerial).ThenByDescending(o => o.CreatedUtc),
            ("deviceserial", false)    => query.OrderBy(o => o.DeviceSerial).ThenByDescending(o => o.CreatedUtc),
            ("accountusername", true)  => query.OrderByDescending(o => o.AccountUsername).ThenByDescending(o => o.CreatedUtc),
            ("accountusername", false) => query.OrderBy(o => o.AccountUsername).ThenByDescending(o => o.CreatedUtc),
            ("status", true)           => query.OrderByDescending(o => o.Status).ThenByDescending(o => o.CreatedUtc),
            ("status", false)          => query.OrderBy(o => o.Status).ThenByDescending(o => o.CreatedUtc),
            ("createdutc", false)      => query.OrderBy(o => o.CreatedUtc).ThenBy(o => o.OrderSn),
            _                          => query.OrderByDescending(o => o.CreatedUtc).ThenByDescending(o => o.OrderSn)
        };
    }

    public static async Task<OrderKpiSummary> ComputeKpiAsync(
        IQueryable<ShopeeOrderEntity> baseQuery,
        CancellationToken             ct = default)
    {
        var buckets = await baseQuery
            .GroupBy(o => new { o.Status, o.SyncedToT3 })
            .Select(g => new { g.Key.Status, g.Key.SyncedToT3, Count = g.Count() })
            .ToListAsync(ct);

        int total = 0, completed = 0, inTransit = 0, cancelled = 0, synced = 0;
        foreach (var b in buckets)
        {
            total += b.Count;
            if (b.SyncedToT3)
                synced += b.Count;

            switch (b.Status)
            {
                case ShopeeOrderStatus.ConfirmedCompleted:
                    completed += b.Count;
                    break;
                case ShopeeOrderStatus.CancelledOrFailed:
                    cancelled += b.Count;
                    break;
                default:
                    inTransit += b.Count;
                    break;
            }
        }

        return new OrderKpiSummary(total, completed, inTransit, cancelled, synced);
    }

    private static string EscapeLikePattern(string raw)
        => raw
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
