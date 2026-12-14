namespace Meridian.Execution.Sdk;

/// <summary>
/// For read adapters whose endpoint can switch between environments. This is the adapter's
/// current request destination, not permission to submit an order or an account entitlement.
/// </summary>
public interface IBrokerageSyncEnvironment
{
    string SyncEnvironment { get; }
}
