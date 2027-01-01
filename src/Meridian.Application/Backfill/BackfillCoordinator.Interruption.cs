using Meridian.Contracts.Backfill;
using Meridian.Storage.Backfill;

namespace Meridian.Application.Backfill;

public sealed partial class BackfillCoordinator
{
    /// <summary>
    /// The dates a resumed run needs, including any overlapping adjusted prices that must be
    /// acquired together. Contacts no provider.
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
        var route = service.ResolveRunProvider(request);
        var status = new BackfillStatusStore(_store.GetDataRoot(cfg));
        var coverage = new BackfillResumeCoverage(request with { ResumeFromCheckpoint = true }, route, status, strict: true);
        return BackfillSymbolNormalizer.Normalize(request.Symbols)
            .SelectMany(symbol => coverage.ForSymbol(symbol, ct).Ranges
                .Select(range => new BackfillUncoveredRange(symbol, range.From ?? from, range.To ?? to)))
            .ToArray();
    }
}
