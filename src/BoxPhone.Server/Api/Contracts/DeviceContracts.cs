namespace BoxPhone.Server.Api;

public sealed record StartWorkflowRequest(string WorkflowId, string WorkflowJson);

public sealed record PasteTextRequest(string Text);

public sealed record KeyPressRequest(int KeyCode);

public sealed record NetworkModeRequest(string Mode);

public sealed record RenameDeviceRequest(string? DisplayName);

public sealed record OpenUrlRequest(string Url);

public sealed record QuickActionRequest(string Action);

public sealed record ScanDevicesRequest(string? WirelessAddress = null);
