namespace BoxPhone.Server.Api;

public sealed record UpsertShopeeAccountRequest(
    string  DeviceSerial,
    string? Username,
    string? CustomerName = null);

public sealed record ManualOrderCaptureRequest(
    string? DeviceSerial,
    string  Text,
    string? TargetOrderSn = null);

public sealed record UpdateShopeeOrderRequest(
    string? TrackingNumber        = null,
    string? CarrierCode           = null,
    string? Status                = null,
    string? RawStatusText         = null,
    string? T3ReconcileStatus     = null,
    string? T3ReconcileNote       = null,
    bool?   ForceUnlockFinalState = null);

public sealed record SendT3ReportRequest(
    string? Date             = null,
    string? WebhookUrl       = null,
    string? WebhookSecret    = null,
    string? TelegramBotToken = null,
    string? TelegramChatId   = null);

public sealed record CreateT3TokenRequest(
    string? PartnerName = null,
    string? Date        = null,
    int?    ExpireHours = 72);

public sealed record T3PartnerFeedbackRequest(
    string? Decision,
    string? Note           = null,
    string? IdempotencyKey = null);
