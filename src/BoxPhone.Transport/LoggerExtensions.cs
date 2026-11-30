namespace BoxPhone.Transport;

// ── Logger cast helper (avoids Microsoft.Extensions.DI reflection) ───────────

internal static class LoggerExtensions
{
    public static ILogger<T> As<T>(this ILogger logger) =>
        logger is ILogger<T> typed ? typed : new TypedLogger<T>(logger);
}
