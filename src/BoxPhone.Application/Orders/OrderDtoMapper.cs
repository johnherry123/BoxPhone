using BoxPhone.Infrastructure.Persistence.Entities;

namespace BoxPhone.Application.Orders;

public static class OrderDtoMapper
{
    public static string GetVietnameseStatusLabel(ShopeeOrderStatus status) => status switch
    {
        ShopeeOrderStatus.ConfirmedCompleted => "Hoàn thành (Giao thành công)",
        ShopeeOrderStatus.CancelledOrFailed  => "Đã hủy / Giao thất bại",
        _                                    => "Đang vận chuyển / Chờ xử lý"
    };

    public static object ToDto(ShopeeOrderEntity o) => new
    {
        orderSn               = o.OrderSn,
        trackingNumber        = o.TrackingNumber,
        carrierCode           = o.CarrierCode,
        deviceSerial          = o.DeviceSerial,
        accountUsername       = o.AccountUsername,
        customerName          = o.CustomerName,
        exitProxyIp           = o.ExitProxyIp,
        orderDateKey          = o.OrderDateKey,
        status                = o.Status.ToString(),
        statusLabel           = GetVietnameseStatusLabel(o.Status),
        rawStatusText         = o.RawStatusText,
        isFinalState          = o.IsFinalState,
        syncedToT3            = o.SyncedToT3,
        t3ReconcileStatus     = o.T3ReconcileStatus,
        t3ReconcileNote       = o.T3ReconcileNote,
        t3InternalState       = o.T3InternalState,
        t3DeliveryState       = o.T3DeliveryState,
        t3AcknowledgmentState = o.T3AcknowledgmentState,
        lastT3DeliveryId      = o.LastT3DeliveryId,
        lastT3DeliveredUtc    = o.LastT3DeliveredUtc,
        proofImagePath        = o.ProofImagePath,
        createdUtc            = o.CreatedUtc,
        lastCheckedUtc        = o.LastCheckedUtc,
        lastCheckedVn         = VietnamTimeHelper.FormatVietnamDateTime(o.LastCheckedUtc)
    };
}
