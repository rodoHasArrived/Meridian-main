using Meridian.Core.Config;
using Meridian.Contracts.Configuration;

namespace Meridian.Ui.Shared;

/// <summary>
/// Extension methods for converting DTOs to domain types.
/// Located in Ui.Shared since it needs references to both Contracts and core domain types.
/// </summary>
public static class DtoExtensions
{
    /// <summary>
    /// Converts AlpacaOptionsDto to AlpacaOptions domain type.
    /// </summary>
    public static AlpacaOptions ToDomain(this AlpacaOptionsDto dto)
        => dto.ToDomain(existing: null);

    internal static AlpacaOptions ToDomain(this AlpacaOptionsDto dto, AlpacaOptions? existing)
        => (existing ?? new AlpacaOptions()) with
        {
            KeyId = dto.KeyId ?? existing?.KeyId ?? "",
            SecretKey = dto.SecretKey ?? existing?.SecretKey ?? "",
            Feed = dto.Feed,
            UseSandbox = dto.UseSandbox,
            SubscribeQuotes = dto.SubscribeQuotes
        };

    /// <summary>
    /// Converts PolygonOptionsDto to PolygonOptions domain type.
    /// </summary>
    public static PolygonOptions ToDomain(this PolygonOptionsDto dto) => new(
        ApiKey: dto.ApiKey,
        UseDelayed: dto.UseDelayed,
        Feed: dto.Feed,
        SubscribeTrades: dto.SubscribeTrades,
        SubscribeQuotes: dto.SubscribeQuotes,
        SubscribeAggregates: dto.SubscribeAggregates
    );

    /// <summary>
    /// Converts IBOptionsDto to IBOptions domain type.
    /// </summary>
    public static IBOptions ToDomain(this IBOptionsDto dto) => new(
        Host: dto.Host,
        Port: dto.Port,
        ClientId: dto.ClientId,
        UsePaperTrading: dto.UsePaperTrading,
        SubscribeDepth: dto.SubscribeDepth,
        DepthLevels: dto.DepthLevels,
        TickByTick: dto.TickByTick,
        ClientIds: dto.ClientIds is { } ids
            ? new IBClientIdOptions(ids.Brokerage, ids.Data, ids.Backfill, ids.DataServices)
            : null
    );

    /// <summary>
    /// Converts IBClientPortalOptionsDto to IBClientPortalOptions domain type.
    /// </summary>
    public static IBClientPortalOptions ToDomain(this IBClientPortalOptionsDto dto) => new(
        Enabled: dto.Enabled,
        BaseUrl: dto.BaseUrl,
        AllowSelfSignedCertificates: dto.AllowSelfSignedCertificates
    );

    /// <summary>
    /// Converts DerivativesConfigDto to DerivativesConfig domain type.
    /// </summary>
    public static DerivativesConfig ToDomain(this DerivativesConfigDto dto) => new(
        Enabled: dto.Enabled,
        Underlyings: dto.Underlyings,
        MaxDaysToExpiration: dto.MaxDaysToExpiration,
        StrikeRange: dto.StrikeRange,
        CaptureGreeks: dto.CaptureGreeks,
        CaptureChainSnapshots: dto.CaptureChainSnapshots,
        ChainSnapshotIntervalSeconds: dto.ChainSnapshotIntervalSeconds,
        CaptureOpenInterest: dto.CaptureOpenInterest,
        ExpirationFilter: dto.ExpirationFilter,
        IndexOptions: dto.IndexOptions?.ToDomain()
    );

    /// <summary>
    /// Converts IndexOptionsConfigDto to IndexOptionsConfig domain type.
    /// </summary>
    public static IndexOptionsConfig ToDomain(this IndexOptionsConfigDto dto) => new(
        Enabled: dto.Enabled,
        Indices: dto.Indices,
        IncludeWeeklies: dto.IncludeWeeklies,
        IncludeAmSettled: dto.IncludeAmSettled,
        IncludePmSettled: dto.IncludePmSettled
    );
}
