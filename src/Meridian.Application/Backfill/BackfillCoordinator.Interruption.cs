using Meridian.Contracts.Backfill;
using Meridian.Storage.Backfill;

namespace Meridian.Application.Backfill;

public sealed partial class BackfillCoordinator
{
    /// <summary>
    /// The dates of <paramref name="request"/> that stored coverage does not contain, matched by the same
    /// provider, dataset and interval rules a resumed run uses. Contacts no provider.
    /// </summary>
    /// <exception cref="InvalidOperationException">The provider or date range can no longer be resolved.</exception>
    /// <exception cref="InvalidDataException">Stored coverage exists but could not be understood.</exception>
    /// <exception cref="IOException">The data volume could not be read.</exception>
    internal async Task<IReadOnlyList<BackfillUncoveredRange>> ReadUncoveredRangesAsync(
        BackfillRequest request, string tenantId, CancellationToken ct)
    {
        if (request.From is not { } from || request.To is not { } to)
            throw new InvalidOperationException("The interrupted job did not keep its dates.");

        var cfg = LoadOperationConfig();
        var operation = await CreateOperationServiceAsync(cfg, tenantId, ct).ConfigureAwait(false);
        using var service = operation.Service;
        var provider = FindProvider(request.Provider, service.Providers);
        var status = new BackfillStatusStore(_store.GetDataRoot(cfg));
        var coverage = status.ReadSymbolCoverage(request.Granularity, provider.Name,
            service.ResolveCheckpointFeed(request));
        return BackfillSymbolNormalizer.Normalize(request.Symbols)
            .SelectMany(symbol => BackfillCoverageMath.Missing(from, to,
                BackfillQuotaPlanner.PendingRepricing(request, provider, status, symbol, ct) is null
                    ? coverage.GetValueOrDefault(symbol) ?? [] : [])
                .Select(range => new BackfillUncoveredRange(symbol, range.From ?? from, range.To ?? to)))
            .ToArray();
    }
}
