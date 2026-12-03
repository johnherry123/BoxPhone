using System.Text.RegularExpressions;
using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Application.Orders;

/// <summary>
/// Deterministic 3-group status classifier and final-state transition guard.
/// </summary>
public static partial class ShopeeStatusMapper
{
    [GeneratedRegex(@"\b(cancelled|canceled|delivered|completed|returned|undeliverable|lost|damaged)\b", RegexOptions.CultureInvariant)]
    private static partial Regex EnglishStatusWordRegex();

    private static readonly string[] NonFinalExclusionKeywords =
    [
        "chưa hoàn thành", "không hoàn thành", "chưa giao", "đang giao lại", "sẽ giao lại", "hẹn giao lại",
        "incomplete", "incompleted", "unfinished", "undelivered", "not delivered",
        "sorting completed", "hub completed", "reattempt", "rescheduled"
    ];

    private static readonly string[] CancelledOrFailedKeywords =
    [
        "đã hủy", "bị hủy", "hủy đơn", "huỷ đơn", "đã huỷ",
        "giao thất bại", "giao hàng thất bại",
        "delivery failed", "delivery unsuccessful", "undeliverable",
        "chuyển hoàn", "hoàn hàng", "hoàn trả", "đã hoàn tiền", "đã hoàn hàng", "đã hoàn trả", "đã chuyển hoàn",
        "return to sender", "return_to_sender",
        "thất lạc", "hư hỏng"
    ];

    private static readonly string[] CompletedKeywords =
    [
        "giao hàng thành công", "giao thành công", "đã giao hàng", "đơn hàng đã giao",
        "người mua xác nhận đã nhận", "đã nhận được hàng",
        "đơn hàng đã hoàn thành", "đã hoàn thành", "hoàn thành",
        "delivery successful"
    ];

    /// <summary>
    /// Maps any raw Vietnamese or English carrier/UI status string to the 3 canonical
    /// <see cref="ShopeeOrderStatus"/> values and determines <c>IsFinalState</c>.
    /// </summary>
    public static (ShopeeOrderStatus Status, bool IsFinalState) ClassifyStatus(string? rawStatusText)
    {
        if (string.IsNullOrWhiteSpace(rawStatusText))
            return (ShopeeOrderStatus.InTransit, false);

        string normalized = rawStatusText.Trim().ToLowerInvariant();

        // Explicit cancellation / return-to-sender always wins even if retry phrases appear alongside
        foreach (string kw in CancelledOrFailedKeywords)
        {
            if (normalized.Contains(kw, StringComparison.Ordinal))
                return (ShopeeOrderStatus.CancelledOrFailed, true);
        }

        // English word-boundary checks for cancelled / undeliverable / lost / damaged / returned
        foreach (Match m in EnglishStatusWordRegex().Matches(normalized))
        {
            if (m.Value is "cancelled" or "canceled" or "returned" or "undeliverable" or "lost" or "damaged")
                return (ShopeeOrderStatus.CancelledOrFailed, true);
        }

        // Guard transient / non-final phrases before matching "hoàn thành" / "completed" / "delivered"
        foreach (string excl in NonFinalExclusionKeywords)
        {
            if (normalized.Contains(excl, StringComparison.Ordinal))
                return (ShopeeOrderStatus.InTransit, false);
        }

        // Guard negations of "thành công" when not paired with cancellation/return above
        if (normalized.Contains("không thành công", StringComparison.Ordinal))
            return (ShopeeOrderStatus.InTransit, false);

        foreach (string kw in CompletedKeywords)
        {
            if (normalized.Contains(kw, StringComparison.Ordinal))
                return (ShopeeOrderStatus.ConfirmedCompleted, true);
        }

        foreach (Match m in EnglishStatusWordRegex().Matches(normalized))
        {
            if (m.Value is "delivered" or "completed")
                return (ShopeeOrderStatus.ConfirmedCompleted, true);
        }

        return (ShopeeOrderStatus.InTransit, false);
    }

    /// <summary>
    /// Applies a status update onto <paramref name="order"/> ONLY if <see cref="ShopeeOrderEntity.IsFinalState"/>
    /// is currently <c>false</c>. Once finalized, orders are immutable against further polling.
    /// </summary>
    public static bool TryApplyStatusUpdate(
        ShopeeOrderEntity order,
        ShopeeOrderStatus nextStatus,
        string?           rawStatusText,
        DateTimeOffset    checkedUtc)
    {
        ArgumentNullException.ThrowIfNull(order);

        // HARD INVARIANT: Finalized orders are permanently locked and never mutate status again.
        if (order.IsFinalState)
            return false;

        bool nextFinal = nextStatus is ShopeeOrderStatus.ConfirmedCompleted or ShopeeOrderStatus.CancelledOrFailed;
        bool statusChanged = order.Status != nextStatus || order.IsFinalState != nextFinal;

        order.Status         = nextStatus;
        order.IsFinalState   = nextFinal;
        order.LastCheckedUtc = checkedUtc;
        if (!string.IsNullOrWhiteSpace(rawStatusText))
            order.RawStatusText = rawStatusText.Trim();

        if (statusChanged && order.SyncedToT3)
        {
            // Mark delivery pending so updated final status can be included in next T3 delivery while keeping audit history.
            order.SyncedToT3      = false;
            order.T3DeliveryState = T3Statuses.Pending;
        }

        return true;
    }
}
