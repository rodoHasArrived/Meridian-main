using System.Runtime.CompilerServices;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterQueryService : IRecordedIdentifierBatchReader
{
    public async Task<RecordedIdentifierBatch> ResolveRecordedIdentifiersAsync(
        RecordedIdentifierBatchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (request.RecordedAsOfUtc == default || request.Identifiers is not { Count: > 0 and <= IRecordedIdentifierBatchReader.MaxBatchSize })
            throw new ArgumentException($"Supply a recorded cutoff and 1 to {IRecordedIdentifierBatchReader.MaxBatchSize} identifiers.");
        if (request.Identifiers.Any(row => row is null || !Enum.IsDefined(row.IdentifierKind) || row.IdentifierKind == SecurityIdentifierKind.Unknown
            || row.IdentifierValue is not { Length: > 0 and <= 256 } || row.Provider?.Length > 128
            || LookupKey.From(row).Value.Length == 0))
            throw new ArgumentException("Each lookup requires a known kind and nonblank identifier of at most 256 characters. Providers are limited to 128 characters.");

        if (_store is not IRecordedSecuritySnapshotSource source || !source.SupportsSnapshot(_eventStore))
            throw new NotSupportedException("Recorded batches require a consistent event and alias snapshot.");

        return await ResolveRecordedAsync(request, source.ReadRecordedStatesAsync(_eventStore, request.RecordedAsOfUtc, ct), ct)
            .ConfigureAwait(false);
    }

    private readonly record struct LookupKey(SecurityIdentifierKind Kind, string Value, string Provider)
    {
        public static LookupKey From(RecordedIdentifierLookup lookup) => new(lookup.IdentifierKind,
            SecurityIdentifierNormalizer.NormalizeValue(lookup.IdentifierKind, lookup.IdentifierValue),
            SecurityIdentifierNormalizer.NormalizeProvider(lookup.Provider));
    }

    private sealed class RecordedMatches
    {
        public List<RecordedIdentifierCandidate> Candidates { get; } = [];
        private RecordedIdentifierCandidate[]? _ordered;
        public SecurityDetailDto? Security { get; set; }

        public RecordedIdentifierResult Result(RecordedIdentifierLookup lookup) => new(lookup, Candidates.Count switch
        {
            0 => RecordedIdentifierStatus.NoMatch,
            1 => RecordedIdentifierStatus.Unique,
            _ => RecordedIdentifierStatus.Ambiguous
        }, _ordered ??= Candidates.OrderBy(c => c.SecurityId).ToArray(), Security);
    }

    private static async Task<RecordedIdentifierBatch> ResolveRecordedAsync(RecordedIdentifierBatchRequest request,
        IAsyncEnumerable<(SecurityMasterEventEnvelope Event, IReadOnlyList<SecurityAliasDto> Aliases)> states, CancellationToken ct)
    {
        var effective = request.EffectiveAsOfUtc ?? request.RecordedAsOfUtc;
        var lookups = request.Identifiers.ToArray();
        var buckets = lookups.Select(LookupKey.From).Distinct().ToDictionary(key => key, _ => new RecordedMatches());
        var claims = new HashSet<LookupKey>();
        await foreach (var (envelope, recordedAliases) in states.WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var definition = SecurityMasterMapping.FromEventEnvelope(envelope);
            if (definition.SecurityId != envelope.SecurityId || definition.Version != envelope.StreamVersion
                || recordedAliases.Any(alias => alias.SecurityId != envelope.SecurityId))
                throw new InvalidDataException("The retained event, economic definition and aliases must represent the same security and stream version.");
            var aliases = recordedAliases.Where(alias => alias.CreatedAt <= request.RecordedAsOfUtc
                && alias.ValidFrom <= effective && (alias.ValidTo is null || alias.ValidTo > effective)).ToArray();
            claims.Clear();
            foreach (var id in definition.Identifiers)
            {
                if (id.ValidFrom <= effective && (id.ValidTo is null || id.ValidTo > effective))
                    claims.Add(new(id.Kind, SecurityIdentifierNormalizer.GetOrComputeNormalizedValue(id),
                        SecurityIdentifierNormalizer.GetOrComputeNormalizedProvider(id)));
            }
            foreach (var alias in aliases)
            {
                if (alias.IsEnabled && Enum.TryParse<SecurityIdentifierKind>(alias.AliasKind, true, out var kind)
                    && string.Equals(alias.AliasKind, kind.ToString(), StringComparison.OrdinalIgnoreCase))
                    claims.Add(new(kind, SecurityIdentifierNormalizer.NormalizeValue(kind, alias.AliasValue),
                        SecurityIdentifierNormalizer.NormalizeProvider(alias.Provider)));
            }

            SecurityDetailDto? detail = null;
            foreach (var claim in claims)
            {
                if (!buckets.TryGetValue(claim, out var bucket))
                    continue;
                bucket.Candidates.Add(new(envelope.SecurityId, envelope.StreamVersion));
                // Repeated aliases of one security are one claim. Never choose between
                // different owners by encounter order or today's primary flag.
                bucket.Security = bucket.Candidates.Count == 1
                    ? detail ??= SecurityMasterMapping.ToDetail(SecurityEconomicDefinitionAdapter.ToProjection(definition, aliases))
                    : null;
            }
        }

        return new(request.RecordedAsOfUtc, effective, lookups.Select(l => buckets[LookupKey.From(l)].Result(l)).ToArray());
    }

    // The original one-at-a-time query also supports non-transactional stores. It
    // makes no batch snapshot promise and never consults today's projection membership.
    private async IAsyncEnumerable<(SecurityMasterEventEnvelope Event, IReadOnlyList<SecurityAliasDto> Aliases)> ReadRecordedRowsAsync(
        DateTimeOffset recordedAsOfUtc, [EnumeratorCancellation] CancellationToken ct)
    {
        const int pageSize = 1000;
        var latestEvents = new Dictionary<Guid, SecurityMasterEventEnvelope>();
        long sequence = 0;
        while (true)
        {
            var page = await _eventStore.LoadSinceSequenceAsync(sequence, pageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            var nextSequence = sequence;
            foreach (var @event in page)
            {
                if (@event.GlobalSequence is not { } eventSequence || eventSequence <= sequence)
                {
                    throw new InvalidOperationException("Recorded identifier lookup requires an advancing global event sequence.");
                }

                nextSequence = Math.Max(nextSequence, eventSequence);
                if (@event.EventTimestamp <= recordedAsOfUtc
                    && (!latestEvents.TryGetValue(@event.SecurityId, out var latest)
                        || @event.StreamVersion > latest.StreamVersion))
                {
                    latestEvents[@event.SecurityId] = @event;
                }
            }

            sequence = nextSequence;
            if (page.Count < pageSize)
            {
                break;
            }
        }
        foreach (var envelope in latestEvents.Values)
        {
            ct.ThrowIfCancellationRequested();
            yield return (envelope, await _store.GetAliasesRecordedAsOfAsync(envelope.SecurityId, recordedAsOfUtc, ct)
                .ConfigureAwait(false));
        }
    }
}
