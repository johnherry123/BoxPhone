namespace BoxPhone.Server.Api;

public sealed record CreateShareRequest(
    string?   CustomerName,
    string[]? Serials,
    bool      AllowControl,
    int?      ExpireHours);

public sealed record UpdateShareRequest(
    string?   CustomerName,
    string[]? Serials,
    bool?     AllowControl,
    bool?     IsActive,
    int?      ExpireHours);

public sealed record ViewerConfigRequest(string? ViewerBaseUrl);

public sealed record CustomerActionRequest(
    string? Type,
    int?    KeyCode,
    string? Text);
