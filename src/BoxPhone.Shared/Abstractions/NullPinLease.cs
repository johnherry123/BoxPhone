namespace BoxPhone.Shared.Abstractions;

/// <summary>No-op pin lease for upstream proxies that do not support rotation pinning.</summary>
public sealed class NullPinLease : IDisposable
{
    public static readonly NullPinLease Instance = new();
    public void Dispose() { }
}
