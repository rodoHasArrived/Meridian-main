namespace Meridian.Application.Integrations;

/// <summary>
/// The one bound on how many recent provider-integration runs a review or monitoring read
/// inspects. A non-positive request falls back to <see cref="Default"/>; a larger one is capped
/// at <see cref="Max"/>.
/// </summary>
internal static class ProviderIntegrationRecentRunLimit
{
    public const int Default = 10;
    public const int Max = 50;

    public static int Normalize(int recentRunLimit)
        => recentRunLimit <= 0 ? Default : Math.Min(recentRunLimit, Max);
}
