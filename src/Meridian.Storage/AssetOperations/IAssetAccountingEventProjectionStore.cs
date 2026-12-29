using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Ledger;

namespace Meridian.Storage.AssetOperations;

/// <summary>
/// One immutable version of the Asset Accounting Event Spine together with the canonical payload
/// identity retained by the append store.
/// </summary>
public sealed record AssetAccountingEventProjectionRecord(
    AssetAccountingEventSpineDto Projection,
    string CanonicalFingerprint);

public sealed record AssetAccountingEventAppendResult(
    AssetAccountingEventSpineDto Projection,
    string CanonicalFingerprint,
    bool WasReplay);

/// <summary>The latest lifecycle version of one accounting event that used a given security version.</summary>
/// <param name="Stage">The last lifecycle stage retained; null when the projection retained none.</param>
public sealed record AssetAccountingEventRevisionUse(
    Guid EventId,
    long EventVersion,
    long SpineVersion,
    string EventKind,
    Guid LedgerBookId,
    DateOnly EffectiveDate,
    Guid? PostedJournalEntryId,
    string? Stage);

/// <summary>
/// Append-only Asset Operations projection store. Source-event versions never change; lifecycle
/// progress appends a new spine version and remains rebuildable rather than becoming ledger truth.
/// </summary>
public interface IAssetAccountingEventProjectionStore
{
    Task<AssetAccountingEventProjectionRecord?> GetAsync(
        Guid eventId,
        long eventVersion,
        long spineVersion,
        CancellationToken ct = default);

    Task<AssetAccountingEventProjectionRecord?> GetLatestAsync(
        Guid eventId,
        long eventVersion,
        CancellationToken ct = default);

    /// <summary>Reads the latest retained lifecycle version of every source-event version in one exact book and period.</summary>
    Task<IReadOnlyList<AssetAccountingEventProjectionRecord>> ListByBookPeriodAsync(
        Guid ledgerBookId,
        Guid periodId,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<AssetAccountingEventProjectionRecord>>(
            new NotSupportedException("This store cannot enumerate the complete scoped asset-event population."));

    /// <summary>
    /// The ledger books holding events that used one security version. The caller authorises each book
    /// before it reads any event.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListBooksUsingSecurityVersionAsync(
        Guid securityId,
        long securityVersion,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<Guid>>(
            new NotSupportedException("This store cannot find events by security version."));

    /// <summary>Events in the given books that used one security version, newest effective date first.</summary>
    Task<IReadOnlyList<AssetAccountingEventRevisionUse>> ListBySecurityVersionAsync(
        Guid securityId,
        long securityVersion,
        IReadOnlyCollection<Guid> ledgerBookIds,
        int limit,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<AssetAccountingEventRevisionUse>>(
            new NotSupportedException("This store cannot find events by security version."));

    Task<AssetAccountingEventAppendResult> AppendAsync(
        AssetAccountingEventSpineDto projection,
        long expectedSpineVersion,
        long expectedBookPositionVersion,
        CancellationToken ct = default);
}

/// <summary>Native cash-dividend lifecycle appends sharing the journal and case transaction.</summary>
public interface ITransactionalAssetAccountingEventProjectionStore : IAssetAccountingEventProjectionStore
{
    Task<AssetAccountingEventProjectionRecord?> GetLatestAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction, Guid eventId, long eventVersion, CancellationToken ct = default);

    Task<AssetAccountingEventAppendResult> AppendAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction, AssetAccountingEventSpineDto projection,
        long expectedSpineVersion, long expectedBookPositionVersion,
        Meridian.Storage.SecurityMaster.CorporateActionCashDividendPostingLease lease,
        CancellationToken ct = default);
}

internal static class AssetAccountingEventProjectionRules
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void ValidateAppend(
        AssetAccountingEventSpineDto projection,
        long expectedSpineVersion,
        long expectedBookPositionVersion)
    {
        ArgumentNullException.ThrowIfNull(projection);

        var contractIssues = AssetAccountingEventSpineValidator.Validate(projection);
        if (contractIssues.Count > 0)
        {
            throw new InvalidOperationException(
                $"Asset accounting projection violates the canonical lifecycle contract: {string.Join(" ", contractIssues)}");
        }

        if (projection.EventId == Guid.Empty || projection.EconomicEvent.EventId != projection.EventId)
        {
            throw new InvalidOperationException(
                "Asset accounting projections require one matching source economic-event identity.");
        }

        if (projection.EventVersion <= 0 ||
            projection.EconomicEvent.EventVersion != projection.EventVersion)
        {
            throw new InvalidOperationException(
                "Asset accounting projections require one matching positive source-event version.");
        }

        if (expectedSpineVersion < 0 || projection.SpineVersion != expectedSpineVersion + 1)
        {
            throw new InvalidOperationException(
                "Asset accounting projections must append the next consecutive spine version.");
        }

        if (expectedSpineVersion == 0 && projection.PreparationRevision is not null)
            throw new InvalidOperationException("An initial preparation cannot claim a retained predecessor.");

        if (expectedBookPositionVersion <= 0 ||
            projection.Scope.ExpectedBookPositionVersion != expectedBookPositionVersion)
        {
            throw new InvalidOperationException(
                "Asset accounting projections require the asserted positive book-position version.");
        }

        if (projection.Scope.SecurityId == Guid.Empty ||
            projection.Scope.ExpectedSecurityVersion <= 0 ||
            projection.Scope.BookPositionId == Guid.Empty ||
            projection.Scope.LedgerBookId == Guid.Empty ||
            projection.Scope.PeriodId == Guid.Empty ||
            string.IsNullOrWhiteSpace(projection.Scope.FundProfileId))
        {
            throw new InvalidOperationException(
                "Asset accounting projections require security, position, book, period, and owner scope.");
        }

        if (projection.EconomicEvent.SecurityId != projection.Scope.SecurityId ||
            projection.EconomicEvent.BookPositionId != projection.Scope.BookPositionId ||
            projection.EconomicEvent.EffectiveDate != projection.EffectiveDate ||
            !string.Equals(
                projection.EconomicEvent.EventType,
                AssetAccountingEventTypeNames.For(projection.EventKind),
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Asset accounting projection event identity, type, date, security, and position must match its scope.");
        }

        if (projection.ProjectionLineage.ProjectionRunId == Guid.Empty ||
            projection.ProjectionLineage.BookPositionId != projection.Scope.BookPositionId ||
            projection.ProjectionLineage.TriggerEvent.EventId != projection.EventId ||
            projection.ProjectionLineage.TriggerEvent.EventVersion != projection.EventVersion)
        {
            throw new InvalidOperationException(
                "Asset accounting projections require complete lineage for the same source event and book position.");
        }

        if (projection.RetainedEvidence.Count == 0 ||
            projection.RetainedEvidence.Any(static evidence =>
                RetainedEvidenceIdentityValidator.Validate(evidence).Count > 0))
        {
            throw new InvalidOperationException(
                "Asset accounting projections require complete typed retained evidence.");
        }

        if (projection.Stages.Count == 0 ||
            projection.Stages.GroupBy(static stage => stage.Stage).Any(static group => group.Count() > 1) ||
            projection.Stages.Any(static stage =>
                stage.AttestedAtUtc == default ||
                stage.AttestedAtUtc.Offset != TimeSpan.Zero ||
                string.IsNullOrWhiteSpace(stage.AttestedBy) ||
                stage.Evidence.Any(evidence => RetainedEvidenceIdentityValidator.Validate(evidence).Count > 0)))
        {
            throw new InvalidOperationException(
                "Asset accounting projections require unique, UTC, evidence-complete lifecycle attestations.");
        }

        var projectedStage = projection.Stages.Any(static stage =>
            stage.Stage == AssetAccountingLifecycleStageDto.Projected);
        if (expectedSpineVersion == 0 &&
            (projection.Stages.Count != 1 ||
             projection.Stages[0].Stage != AssetAccountingLifecycleStageDto.Expected ||
             projection.ProjectedEffect is not null))
        {
            throw new InvalidOperationException(
                "The initial asset accounting spine append must retain only the Expected attestation; Projected is a separate append.");
        }

        if (projectedStage &&
            (projection.ProjectedEffect is null ||
             projection.ProjectedEffect.ProjectionRunId != projection.ProjectionLineage.ProjectionRunId ||
             !string.Equals(
                 projection.ProjectedEffect.ModelKey,
                 projection.ProjectionLineage.ModelKey,
                 StringComparison.Ordinal) ||
             !string.Equals(
                 projection.ProjectedEffect.ModelVersion,
                 projection.ProjectionLineage.ModelVersion,
                 StringComparison.Ordinal) ||
             projection.ProjectedEffect.ProjectionAsOfDate != projection.ProjectionLineage.ProjectionAsOfDate ||
             !string.Equals(projection.ProjectedEffect.Currency, projection.Currency, StringComparison.OrdinalIgnoreCase) ||
             !projection.ProjectedEffect.IsBalanced))
        {
            throw new InvalidOperationException(
                "Asset accounting projections require a balanced Projected attestation matching model lineage.");
        }

        if (!projectedStage && projection.ProjectedEffect is not null)
        {
            throw new InvalidOperationException(
                "Projected accounting effect cannot be retained before the separate Projected attestation append.");
        }

        var hasPostedStage = projection.Stages.Any(static stage =>
            stage.Stage == AssetAccountingLifecycleStageDto.Posted);
        if (hasPostedStage != (projection.PostedJournalImpact is not null))
        {
            throw new InvalidOperationException(
                "Posted lifecycle attestation and durable journal impact must be appended together.");
        }

        var requiresTaxLotBatch = RequiredTaxLotMutationKind(projection).HasValue;
        if (hasPostedStage && requiresTaxLotBatch != projection.TaxLotMutationBatchId.HasValue)
        {
            throw new InvalidOperationException(requiresTaxLotBatch
                ? "Posted acquisition and disposal projections require an authoritative tax-lot mutation batch."
                : "Posted non-lot asset accounting projections cannot carry a tax-lot mutation batch.");
        }
        if (!hasPostedStage && projection.TaxLotMutationBatchId.HasValue)
        {
            throw new InvalidOperationException(
                "A tax-lot mutation batch can only be introduced with the first Posted attestation.");
        }

        if (projection.PostedJournalImpact is not null)
        {
            if (!PostedJournalImpactValidator.IsValid(projection.PostedJournalImpact))
            {
                throw new InvalidOperationException(
                    "Posted journal impact requires a valid independently retained Posted attestation.");
            }
        }
    }

    public static void ValidateStreamContinuity(
        AssetAccountingEventSpineDto previous,
        AssetAccountingEventSpineDto next)
    {
        if (!PayloadEquals(previous.PreparationRevision, next.PreparationRevision))
        {
            AssetAccountingPreparationRevisionValidator.ValidateTransition(previous, next);
            return;
        }
        var isExpectedToProjectedTransition =
            previous.Stages[^1].Stage == AssetAccountingLifecycleStageDto.Expected &&
            next.Stages.Count == previous.Stages.Count + 1 &&
            next.Stages[^1].Stage == AssetAccountingLifecycleStageDto.Projected;
        var projectedEffectChanged = !PayloadEquals(previous.ProjectedEffect, next.ProjectedEffect);
        if (previous.EventId != next.EventId ||
            previous.EventVersion != next.EventVersion ||
            previous.EventKind != next.EventKind ||
            previous.EffectiveDate != next.EffectiveDate ||
            previous.EventAmount != next.EventAmount ||
            !string.Equals(previous.Currency, next.Currency, StringComparison.Ordinal) ||
            !PayloadEquals(previous.Scope, next.Scope) ||
            !PayloadEquals(previous.EconomicEvent, next.EconomicEvent) ||
            !PayloadEquals(previous.ProjectionLineage, next.ProjectionLineage) ||
            !PayloadEquals(previous.CorporateAction, next.CorporateAction) ||
            !PayloadEquals(previous.CapitalReturn, next.CapitalReturn) ||
            !PayloadEquals(previous.FactorPaydown, next.FactorPaydown) ||
            !PayloadEquals(previous.RetainedEvidence, next.RetainedEvidence) ||
            (projectedEffectChanged &&
             !(isExpectedToProjectedTransition &&
               previous.ProjectedEffect is null &&
               next.ProjectedEffect is not null)) ||
            !PayloadEquals(previous.Correction, next.Correction))
        {
            throw new InvalidOperationException(
                "Asset accounting lifecycle appends cannot rewrite the immutable source projection.");
        }

        var previouslyDrafted = previous.Stages.Any(static stage =>
            stage.Stage == AssetAccountingLifecycleStageDto.Drafted);
        var nextDrafted = next.Stages.Any(static stage =>
            stage.Stage == AssetAccountingLifecycleStageDto.Drafted);
        if (previouslyDrafted)
        {
            if (!nextDrafted ||
                !PayloadEquals(previous.DraftedCandidate, next.DraftedCandidate) ||
                !PayloadEquals(previous.DraftedCandidateResult, next.DraftedCandidateResult) ||
                !string.Equals(
                    previous.DraftedCandidateFingerprint,
                    next.DraftedCandidateFingerprint,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    previous.DraftedCandidateResultFingerprint,
                    next.DraftedCandidateResultFingerprint,
                    StringComparison.Ordinal) ||
                !PayloadEquals(previous.DraftedLotMutation, next.DraftedLotMutation) ||
                !string.Equals(
                    previous.DraftedLotMutationFingerprint,
                    next.DraftedLotMutationFingerprint,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Asset accounting lifecycle appends cannot remove or rewrite retained Drafted candidate authority.");
            }
        }
        else if (nextDrafted &&
                 previous.Stages[^1].Stage != AssetAccountingLifecycleStageDto.Projected)
        {
            throw new InvalidOperationException(
                "Drafted candidate authority may only be established by the Projected-to-Drafted transition.");
        }

        var previouslyPosted = previous.Stages.Any(static stage =>
            stage.Stage == AssetAccountingLifecycleStageDto.Posted);
        var nextPosted = next.Stages.Any(static stage =>
            stage.Stage == AssetAccountingLifecycleStageDto.Posted);
        if ((previous.PostedJournalImpact is not null &&
             !PayloadEquals(previous.PostedJournalImpact, next.PostedJournalImpact)) ||
            (previous.PostedJournalImpact is null &&
             next.PostedJournalImpact is not null &&
             (previouslyPosted || !nextPosted)))
        {
            throw new InvalidOperationException(
                "Asset accounting lifecycle appends cannot remove or rewrite durable posted journal impact.");
        }

        if ((previous.TaxLotMutationBatchId.HasValue &&
             previous.TaxLotMutationBatchId != next.TaxLotMutationBatchId) ||
            (!previous.TaxLotMutationBatchId.HasValue &&
             next.TaxLotMutationBatchId.HasValue &&
             (previouslyPosted || !nextPosted)))
        {
            throw new InvalidOperationException(
                "Asset accounting lifecycle appends may set a tax-lot mutation batch only with the first Posted attestation and cannot rewrite it later.");
        }

        var priorStages = previous.Stages.ToDictionary(static stage => stage.Stage);
        if (previous.PreparerAttestation is not null && !PayloadEquals(previous.PreparerAttestation, next.PreparerAttestation)
            || previous.PreparerAttestation is null && next.PreparerAttestation is not null
                && !(previous.Stages[^1].Stage == AssetAccountingLifecycleStageDto.Drafted
                    && next.Stages[^1].Stage == AssetAccountingLifecycleStageDto.PreparerAttested))
            throw new InvalidOperationException("Preparer decision evidence may only be introduced with its distinct lifecycle stage and cannot be rewritten.");
        foreach (var prior in priorStages)
        {
            if (next.Stages.FirstOrDefault(stage => stage.Stage == prior.Key) is not { } retained ||
                !PayloadEquals(prior.Value, retained))
            {
                throw new InvalidOperationException(
                    "Asset accounting lifecycle appends cannot remove or rewrite prior attestations.");
            }
        }

        var appendedStages = next.Stages.Skip(previous.Stages.Count)
            .Select(static stage => stage.Stage)
            .ToArray();
        AssetAccountingLifecycleStageDto[] expectedStages = previous.Stages[^1].Stage switch
        {
            AssetAccountingLifecycleStageDto.Expected =>
                [AssetAccountingLifecycleStageDto.Projected],
            AssetAccountingLifecycleStageDto.Projected =>
                [AssetAccountingLifecycleStageDto.Drafted],
            AssetAccountingLifecycleStageDto.Drafted =>
                [next.PreparerAttestation is null ? AssetAccountingLifecycleStageDto.Approved : AssetAccountingLifecycleStageDto.PreparerAttested],
            AssetAccountingLifecycleStageDto.Approved or AssetAccountingLifecycleStageDto.PreparerAttested =>
                [AssetAccountingLifecycleStageDto.Posted],
            AssetAccountingLifecycleStageDto.Posted =>
                [AssetAccountingLifecycleStageDto.Reconciled],
            AssetAccountingLifecycleStageDto.Reconciled =>
                [AssetAccountingLifecycleStageDto.Reported],
            _ => []
        };
        if (expectedStages.Length == 0 || !appendedStages.SequenceEqual(expectedStages))
        {
            throw new InvalidOperationException(
                "Asset accounting lifecycle append must add exactly one next canonical stage in its own durable spine version.");
        }
    }

    public static string Fingerprint(AssetAccountingEventSpineDto projection)
        => AssetAccountingPreparationRevisionValidator.ProjectionFingerprint(projection);

    public static async Task<bool> ValidateDurablePostedImpactAsync(
        AssetAccountingEventSpineDto projection,
        ILedgerJournalStore? journalStore,
        CancellationToken ct,
        Func<LedgerJournalEntryQuery, CancellationToken, Task<IReadOnlyList<LedgerJournalEntryRecord>>>? journalQuery = null)
    {
        if (projection.PostedJournalImpact is not { } impact)
        {
            return false;
        }

        if (journalStore is null)
        {
            throw new InvalidOperationException(
                "Posted asset accounting impact requires a configured durable journal authority.");
        }

        var queryJournal = journalQuery ?? ((query, token) => journalStore.QueryAsync(query, token));
        var records = await queryJournal(
                new LedgerJournalEntryQuery(
                    LedgerBookId: projection.Scope.LedgerBookId,
                    PeriodId: projection.Scope.PeriodId,
                    AggregateId: projection.Scope.LedgerBookId,
                    SourceEventId: projection.EventId),
                ct)
            .ConfigureAwait(false);
        var matches = records
            .Where(record => record.Entry.JournalEntryId == impact.JournalEntryId)
            .ToArray();
        if (matches.Length != 1 || !MatchesDurableImpact(projection, matches[0], impact))
        {
            throw new InvalidOperationException(
                "Posted asset accounting impact did not resolve to one exact immutable journal in the asserted book and period.");
        }

        var requiredMutationKind = RequiredTaxLotMutationKind(projection);
        var requiresTaxLotBatch = requiredMutationKind.HasValue;
        if (!requiresTaxLotBatch)
        {
            if (projection.TaxLotMutationBatchId.HasValue)
            {
                throw new InvalidOperationException(
                    "Posted non-lot asset accounting projections cannot carry a tax-lot mutation batch.");
            }

            return false;
        }

        if (projection.TaxLotMutationBatchId is not { } mutationBatchId)
        {
            throw new InvalidOperationException(
                "Posted acquisition and disposal projections require an authoritative tax-lot mutation batch.");
        }

        AtomicTaxLotJournalResult? batch;
        try
        {
            batch = await journalStore
                .GetAtomicTaxLotPostingAsync(mutationBatchId, ct)
                .ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidOperationException(
                "Posted acquisition and disposal projections require a durable store that supports atomic tax-lot authority reads.",
                ex);
        }

        var expectedMutationKind = requiredMutationKind!.Value;
        if (batch is null ||
            batch.MutationBatchId != mutationBatchId ||
            batch.MutationKind != expectedMutationKind ||
            batch.Journal.Entry.JournalEntryId != impact.JournalEntryId ||
            batch.Journal.GlobalSequence != matches[0].GlobalSequence ||
            batch.Journal.AggregateId != projection.Scope.LedgerBookId ||
            batch.Journal.PeriodId != projection.Scope.PeriodId ||
            batch.Journal.SourceEventId != projection.EventId ||
            batch.Mutations.All(mutation => mutation.MutationKind != expectedMutationKind) ||
            batch.Mutations.Any(mutation =>
                mutation.MutationBatchId != mutationBatchId ||
                // An average-cost disposal also restates the surviving pool lots in its batch.
                (mutation.MutationKind != expectedMutationKind &&
                 !(expectedMutationKind == AtomicTaxLotMutationKind.Disposal &&
                   mutation.MutationKind == AtomicTaxLotMutationKind.BasisRedistribution)) ||
                mutation.JournalEntryId != impact.JournalEntryId ||
                mutation.SourceEventId != projection.EventId ||
                (expectedMutationKind != AtomicTaxLotMutationKind.CorporateAction &&
                 (mutation.SecurityId != projection.Scope.SecurityId ||
                  mutation.BookPositionId != projection.Scope.BookPositionId))) ||
            (expectedMutationKind == AtomicTaxLotMutationKind.CorporateAction &&
             !MatchesCorporateActionMutationAuthority(projection, batch)) ||
            (expectedMutationKind == AtomicTaxLotMutationKind.CapitalReturn &&
             !MatchesCapitalReturnMutationAuthority(projection, batch)) ||
            (expectedMutationKind == AtomicTaxLotMutationKind.FactorPaydown &&
             !MatchesFactorPaydownMutationAuthority(projection, batch)))
        {
            throw new InvalidOperationException(
                "Posted tax-lot mutation batch did not resolve to the exact durable journal, event, book, period, security, and position authority.");
        }

        var projectedEvidence = projection.RetainedEvidence
            .Concat(projection.Stages.SelectMany(static stage => stage.Evidence))
            .Distinct()
            .ToArray();
        var batchEvidence = batch.RetainedEvidence.Distinct().ToArray();
        if (batchEvidence.Length != projectedEvidence.Length ||
            batchEvidence.Any(evidence => !projectedEvidence.Contains(evidence)))
        {
            throw new InvalidOperationException(
                "Posted tax-lot mutation batch evidence does not exactly match the retained lifecycle evidence.");
        }
        // Retained successor, capital-return and factor-paydown batches prove the reviewed position
        // independently of its subsequent version. This permits recovery of a missing Posted append
        // after commit; unposted projections and other event kinds retain the current-position CAS guard.
        return expectedMutationKind is AtomicTaxLotMutationKind.CorporateAction or AtomicTaxLotMutationKind.CapitalReturn
            or AtomicTaxLotMutationKind.FactorPaydown;
    }

    private static AtomicTaxLotMutationKind? RequiredTaxLotMutationKind(AssetAccountingEventSpineDto projection)
        => projection.EventKind switch
        {
            AssetAccountingEventKindDto.Acquisition => AtomicTaxLotMutationKind.Acquisition,
            AssetAccountingEventKindDto.Disposal => AtomicTaxLotMutationKind.Disposal,
            AssetAccountingEventKindDto.CorporateAction
                when projection.CorporateAction is not null
                    || projection.DraftedLotMutation?.Intent == AssetLotMutationIntentDto.CorporateAction
                => AtomicTaxLotMutationKind.CorporateAction,
            AssetAccountingEventKindDto.CorporateAction
                when projection.CapitalReturn is not null
                    || projection.DraftedLotMutation?.Intent == AssetLotMutationIntentDto.CapitalReturn
                => AtomicTaxLotMutationKind.CapitalReturn,
            AssetAccountingEventKindDto.CorporateAction
                when projection.FactorPaydown is not null
                    || projection.DraftedLotMutation?.Intent == AssetLotMutationIntentDto.FactorPaydown
                => AtomicTaxLotMutationKind.FactorPaydown,
            AssetAccountingEventKindDto.DepreciationAmortization
                when projection.DraftedLotMutation?.Intent == AssetLotMutationIntentDto.Amortize
                => AtomicTaxLotMutationKind.Amortization,
            _ => null
        };

    private static bool MatchesCapitalReturnMutationAuthority(AssetAccountingEventSpineDto projection, AtomicTaxLotJournalResult batch)
    {
        var instruction = projection.CapitalReturn;
        if (instruction is null || !PayloadEquals(batch.CapitalReturn, instruction)
            || !PayloadEquals(projection.DraftedLotMutation?.CapitalReturn, instruction)
            || batch.Journal.Entry.Metadata.Tags?.GetValueOrDefault(OpenLotCapitalReturn.JournalFingerprintTag)
                != OpenLotCapitalReturn.Fingerprint(instruction) || batch.Mutations.Count != 1)
            return false;
        var mutation = batch.Mutations[0];
        if (mutation.LotBefore is not { } before || !PayloadEquals(before.ToOpenLot(), instruction.ExpectedLot)
            || mutation.TaxLotRecordId != before.TaxLotRecordId || mutation.ExpectedVersion != before.Version
            || mutation.ResultVersion != before.Version + 1 || mutation.QuantityBefore != before.OpenQuantity
            || mutation.QuantityAfter != before.OpenQuantity || mutation.QuantityDelta != 0m
            || mutation.CostBasis != instruction.Projection.EventAmount
            || mutation.LotAfter.BasisAdjustment is not { Reason: OpenLotBasisAdjustmentReasons.CapitalReturn } adjustment
            || adjustment.MutationBatchId != batch.MutationBatchId || !PayloadEquals(adjustment.CapitalReturn, instruction)
            || !PayloadEquals(mutation.LotAfter.ToOpenLot(), OpenLotCapitalReturn.Project(instruction)))
            return false;
        return PayloadEquals(mutation.LotAfter, before with
        {
            BasisAdjustment = adjustment,
            Version = before.Version + 1,
            LastMutationBatchId = batch.MutationBatchId,
            UpdatedAt = mutation.RecordedAt
        });
    }

    private static bool MatchesFactorPaydownMutationAuthority(AssetAccountingEventSpineDto projection, AtomicTaxLotJournalResult batch)
    {
        var instruction = projection.FactorPaydown;
        if (instruction is null || !PayloadEquals(batch.FactorPaydown, instruction)
            || !PayloadEquals(projection.DraftedLotMutation?.FactorPaydown, instruction)
            || batch.Journal.Entry.Metadata.Tags?.GetValueOrDefault(OpenLotFactorPaydown.JournalFingerprintTag)
                != OpenLotFactorPaydown.Fingerprint(instruction)
            || batch.Mutations.Count != instruction.Lots.Count)
            return false;
        IReadOnlyList<OpenLotDto> projected;
        try
        { projected = OpenLotFactorPaydown.Project(instruction); }
        catch (ArgumentException)
        { return false; }
        for (var index = 0; index < instruction.Lots.Count; index++)
        {
            var lot = instruction.Lots[index];
            var mutation = batch.Mutations.SingleOrDefault(candidate => candidate.TaxLotRecordId == lot.ExpectedLot.TaxLotRecordId);
            if (mutation?.LotBefore is not { } before || !PayloadEquals(before.ToOpenLot(), lot.ExpectedLot)
                || mutation.SelectionOrdinal != lot.Ordinal || mutation.ExpectedVersion != before.Version
                || mutation.ResultVersion != before.Version + 1 || mutation.QuantityBefore != before.OpenQuantity
                || mutation.QuantityAfter != mutation.LotAfter.OpenQuantity
                || (instruction.NewFactor == 0m
                    ? mutation.QuantityAfter != 0m || mutation.QuantityDelta != -before.OpenQuantity
                    : mutation.QuantityAfter != before.OpenQuantity || mutation.QuantityDelta != 0m)
                || mutation.CostBasis != lot.ExpectedLot.OpenFunctionalCostBasis - lot.FunctionalBasisAfter
                || mutation.LotAfter.CurrentFactor != instruction.NewFactor
                || mutation.LotAfter.BasisAdjustment is not { Reason: OpenLotBasisAdjustmentReasons.FactorPaydown } adjustment
                || adjustment.MutationBatchId != batch.MutationBatchId || !PayloadEquals(adjustment.FactorPaydown, instruction)
                || !PayloadEquals(mutation.LotAfter.ToOpenLot(), projected[index])
                || !PayloadEquals(mutation.LotAfter, before with
                {
                    OpenQuantity = mutation.QuantityAfter,
                    BasisAdjustment = adjustment,
                    CurrentFactor = instruction.NewFactor,
                    Version = before.Version + 1,
                    LastMutationBatchId = batch.MutationBatchId,
                    UpdatedAt = mutation.RecordedAt
                }))
                return false;
        }
        return true;
    }

    private static bool MatchesCorporateActionMutationAuthority(
        AssetAccountingEventSpineDto projection, AtomicTaxLotJournalResult batch)
    {
        var instruction = projection.CorporateAction;
        if (instruction is null || !PayloadEquals(batch.CorporateAction, instruction)
            || !PayloadEquals(projection.DraftedLotMutation?.CorporateAction, instruction)
            || batch.Journal.Entry.Metadata.Tags?.GetValueOrDefault(OpenLotSuccessors.JournalFingerprintTag)
                != OpenLotSuccessors.Fingerprint(instruction)
            || batch.Mutations.Count != instruction.Successors.Count + 1
            || batch.Mutations.Select(mutation => mutation.TaxLotRecordId).Distinct().Count() != batch.Mutations.Count)
            return false;
        OpenLotSuccessors.ValidateRetained(instruction);
        var source = instruction.ExpectedLot;
        var expectedTargets = instruction.Successors.ToDictionary(target => target.Lot.TaxLotRecordId);
        foreach (var mutation in batch.Mutations)
        {
            if (mutation.SecurityId != mutation.LotAfter.SecurityId || mutation.BookPositionId != mutation.LotAfter.BookPositionId
                || mutation.LotAfter.LastMutationBatchId != batch.MutationBatchId
                || mutation.LotAfter.LedgerBookId != projection.Scope.LedgerBookId
                || mutation.QuantityAfter != mutation.LotAfter.OpenQuantity
                || mutation.QuantityAfter != mutation.QuantityBefore + mutation.QuantityDelta
                || mutation.ResultVersion != mutation.LotAfter.Version || mutation.ResultVersion != mutation.ExpectedVersion + 1)
                return false;
            if (mutation.TaxLotRecordId == source.TaxLotRecordId)
            {
                if (mutation.LotBefore is not { } before || !PayloadEquals(before.ToOpenLot(), source)
                    || mutation.ExpectedVersion != source.Version || mutation.QuantityBefore != before.OpenQuantity
                    || mutation.QuantityAfter != 0m || mutation.CostBasis != source.OpenFunctionalCostBasis
                    || !PayloadEquals(mutation.LotAfter, before with
                    {
                        OpenQuantity = 0m,
                        Version = before.Version + 1,
                        UpdatedAt = mutation.RecordedAt,
                        LastMutationBatchId = batch.MutationBatchId
                    }))
                    return false;
            }
            else
            {
                if (!expectedTargets.TryGetValue(mutation.TaxLotRecordId, out var target)
                    || mutation.LotBefore is not null || mutation.ExpectedVersion != 0 || mutation.ResultVersion != 1
                    || mutation.QuantityBefore != 0m || mutation.CostBasis != target.Lot.OpenFunctionalCostBasis
                    || mutation.LotAfter.OriginatingMutationBatchId != batch.MutationBatchId
                    || mutation.LotAfter.SourceJournalEntryId != batch.Journal.Entry.JournalEntryId
                    || (instruction.Projection.SourceCorporateActionId is not null
                        && mutation.LotAfter.Acquisition?.CorporateActionLineage is null)
                    || mutation.LotAfter.BasisAdjustment is not { Reason: OpenLotBasisAdjustmentReasons.CorporateActionSuccessor } adjustment
                    || adjustment.MutationBatchId != batch.MutationBatchId || !PayloadEquals(adjustment.CorporateAction, instruction)
                    || !PayloadEquals(mutation.LotAfter.ToOpenLot(),
                        mutation.LotAfter.Acquisition?.CorporateActionLineage is { } retainedOrigin
                            ? OpenLotSuccessors.WithRetainedLineage(instruction, target.Lot, retainedOrigin)
                            : instruction.Projection.Treatment.ActionType is CorporateActionAccountingTypeDto.StockSplit
                                or CorporateActionAccountingTypeDto.ReverseStockSplit or CorporateActionAccountingTypeDto.MergerStock
                            ? OpenLotSuccessors.WithLineage(instruction, target.Lot) : target.Lot))
                    return false;
            }
        }
        return batch.Mutations.Any(mutation => mutation.TaxLotRecordId == source.TaxLotRecordId);
    }

    private static bool MatchesDurableImpact(
        AssetAccountingEventSpineDto projection,
        LedgerJournalEntryRecord record,
        PostedJournalImpactDto impact)
    {
        if (record.AggregateId != projection.Scope.LedgerBookId ||
            record.PeriodId != projection.Scope.PeriodId ||
            record.SourceEventId != projection.EventId ||
            record.AccountingBasis != projection.Scope.AccountingBasis ||
            record.CreatedAt != impact.PostedAtUtc ||
            impact.LedgerBookId != record.AggregateId ||
            impact.PeriodId != record.PeriodId ||
            impact.AccountingBasis != record.AccountingBasis ||
            impact.PostingStatus != JournalPostingStatusDto.Posted ||
            record.Entry.Lines.Count != impact.Lines.Count ||
            !PayloadEquals(record.Entry.Metadata.PreparerAttestation, projection.PreparerAttestation) ||
            record.Entry.Lines.Sum(static line => line.Debit) != impact.TotalDebits ||
            record.Entry.Lines.Sum(static line => line.Credit) != impact.TotalCredits)
        {
            return false;
        }

        return record.Entry.Lines.All(line =>
        {
            var matchingImpact = impact.Lines.SingleOrDefault(candidate => candidate.LineId == line.EntryId);
            return matchingImpact is not null &&
                   string.Equals(matchingImpact.AccountId, line.Account.ToString(), StringComparison.Ordinal) &&
                   matchingImpact.Debit == line.Debit &&
                   matchingImpact.Credit == line.Credit &&
                   string.Equals(
                       matchingImpact.Currency,
                       line.Currency?.FunctionalCurrency,
                       StringComparison.OrdinalIgnoreCase) &&
                   DimensionsMatch(matchingImpact.Dimensions, line.Dimensions);
        });
    }

    private static bool DimensionsMatch(
        Meridian.Contracts.Ledger.LedgerDimensionSetDto? expected,
        Meridian.Ledger.LedgerLineDimensionSet? actual)
    {
        if (expected is null || actual is null)
        {
            return expected is null && actual is null;
        }

        return string.Equals(expected.FundId, actual.FundId, StringComparison.Ordinal) &&
               string.Equals(expected.EntityId, actual.EntityId, StringComparison.Ordinal) &&
               string.Equals(expected.SleeveId, actual.SleeveId, StringComparison.Ordinal) &&
               string.Equals(expected.StrategyId, actual.StrategyId, StringComparison.Ordinal) &&
               string.Equals(expected.InvestorId, actual.InvestorId, StringComparison.Ordinal) &&
               string.Equals(expected.CapitalAccountId, actual.CapitalAccountId, StringComparison.Ordinal) &&
               expected.InstrumentId == actual.InstrumentId &&
               expected.PositionId == actual.PositionId &&
               string.Equals(expected.TaxLotId, actual.TaxLotId, StringComparison.Ordinal) &&
               string.Equals(expected.CostCenterId, actual.CostCenterId, StringComparison.Ordinal) &&
               string.Equals(expected.CounterpartyId, actual.CounterpartyId, StringComparison.Ordinal) &&
               string.Equals(expected.OrganizationId, actual.OrganizationId, StringComparison.Ordinal) &&
               string.Equals(expected.PortfolioId, actual.PortfolioId, StringComparison.Ordinal) &&
               string.Equals(expected.BookId, actual.BookId, StringComparison.Ordinal) &&
               string.Equals(expected.AccountId, actual.AccountId, StringComparison.Ordinal) &&
               string.Equals(expected.CustomerId, actual.CustomerId, StringComparison.Ordinal) &&
               string.Equals(expected.VendorId, actual.VendorId, StringComparison.Ordinal) &&
               string.Equals(expected.ProjectId, actual.ProjectId, StringComparison.Ordinal) &&
               expected.ExternalGlDimensions.OrderBy(static item => item.Key, StringComparer.Ordinal)
                   .SequenceEqual(actual.ExternalGlDimensions.OrderBy(static item => item.Key, StringComparer.Ordinal));
    }

    public static T Clone<T>(T value)
        => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonOptions), JsonOptions)!;

    public static bool PayloadEquals<T>(T left, T right)
        => JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement(left, JsonOptions),
            JsonSerializer.SerializeToElement(right, JsonOptions));
}
