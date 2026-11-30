namespace BoxPhone.Runtime.Actors;

/// <summary>Factory tạo IUpstreamProxy cho từng serial.</summary>
public interface IUpstreamProxyFactory
{
    IUpstreamProxy Create(string serial);
}
