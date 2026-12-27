using Meridian.Application.SecurityMaster;
using Meridian.Infrastructure.Adapters.Polygon;

namespace Meridian.Application.Composition.Features;

/// <summary>Adapts a single committed identifier change. Never triggers scheduled bulk ingestion.</summary>
internal sealed class PolygonCorporateActionRefreshAdapter(IPolygonCorporateActionFetcher fetcher) : ICorporateActionRefreshAdapter
{
    public async Task RefreshAsync(CorporateActionRefreshRequest request, CancellationToken ct)
        => await fetcher.FetchAndPersistAsync(request.Ticker, request.SecurityId, ct).ConfigureAwait(false);
}
