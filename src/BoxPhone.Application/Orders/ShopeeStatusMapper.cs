using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Application.Orders;

/// <summary>
/// Deterministic 3-group status classifier and final-state transition guard.
/// </summary>
public static class ShopeeStatusMapper
{
    private static readonly string[] CancelledOrFailedKeywords =
    [
        "đã hủy", "bị hủy", "hủy đơn", "huỷ đơn", "đã huỷ",
        "cancelled", "canceled",
        "giao thất bại", "giao hàng thất bại", "không giao thành công", "giao không thành công",
        "delivery failed", "delivery unsuccessful", "undeliverable",
        "chuyển hoàn", "hoàn hàng", "hoàn trả", "đang hoàn", "đã hoàn",
        "returning", "returned", "return to sender", "return_to_sender",
        "lost", "damaged", "thất lạc", "hư hỏng"
    ];

    private static readonly string[] CompletedKeywords =
    [
        "giao hàng thành công", "giao thành công", "đã giao hàng", "đơn hàng đã giao",
        "người mua xác nhận đã nhận", "đã nhận được hàng",
        "đơn hàng đã hoàn thành", "hoàn thành",
        "delivered", "completed", "delivery successful"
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

        // Check Cancelled / Failed / Returning / Returned first so phrases like
        // "Giao không thành công - Chuyển hoàn" never misclassify as "giao thành công"!
        foreach (string kw in CancelledOrFailedKeywords)
        {
            if (normalized.Contains(kw, StringComparison.Ordinal))
                return (ShopeeOrderStatus.CancelledOrFailed, true);
        }

        foreach (string kw in CompletedKeywords)
        {
            if (normalized.Contains(kw, StringComparison.Ordinal))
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
            // Mark dirty so updated final status can be included in next T3 sync
            order.SyncedToT3 = false;
        }

        return true;
    }
}
