using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>Operator progress deliberately excludes raw provider data, account numbers, credentials and page tokens.</summary>
public sealed record StatementFetchProgress(long Version, string Status, int Attempt, DateTimeOffset AttemptedAt,
    DateTimeOffset? RetrievedAt, DateTimeOffset? ImportedAt, int Pages, int Records, string? RunId, bool HasRetainedDocument);

internal sealed record StatementFetchedDocument(string Digest, string SourceDigest, string CanonicalDigest,
    string MappingRevision, int Records, int Pages, DateTimeOffset? HighWatermark, DateTimeOffset RetrievedAt);

internal sealed record StatementFetchState(long Version, string Key, string Status, int Attempt, DateTimeOffset AttemptedAt,
    DateTimeOffset? ReservedUntil, StatementFetchedDocument? Delivery, FinancialImportReceipt? Receipt,
    string? PreviousDigest, string? Actor = null, string? Reason = null)
{
    public StatementFetchProgress Progress() =>
        new(Version, Status, Attempt, AttemptedAt, Delivery?.RetrievedAt, Receipt?.AcceptedAt,
            Delivery?.Pages ?? 0, Delivery?.Records ?? 0, Receipt?.RunId, Delivery != null);
}

internal sealed class StatementFetchInProgressException() : InvalidOperationException("A statement fetch is already running.");

/// <summary>
/// Checkpoints the provider boundary independently of the schedule's last successful run.
/// Fetch adapters return an entire bounded document. Partial provider pages have no portable
/// resume guarantee, so until the full result is verified a retry requests the exact window.
/// After that point retries replay the same bytes, including the original mapping and name.
/// </summary>
public sealed class StatementFetchCheckpointService(IFinancialImportStore store, StatementImportService imports)
{
    private static string Key(StatementFetchSchedule schedule, bool backfill) =>
        FinancialImportJournal.Hash(new
        {
            Schema = "statement-fetch-v1",
            schedule.ScheduleId,
            schedule.ConnectorId,
            Tenant = schedule.TenantId?.Trim().ToLowerInvariant(),
            Company = schedule.CompanyId?.Trim().ToLowerInvariant(),
            schedule.FundAccountId,
            schedule.ExternalAccountId,
            schedule.SourceInstitution,
            schedule.SourceKind,
            schedule.PeriodStart,
            schedule.PeriodEnd,
            schedule.AccountingScope,
            schedule.MappingProfileId,
            schedule.ToleranceProfileId,
            backfill
        });

    public async Task<StatementFetchProgress?> ProgressAsync(StatementFetchSchedule schedule, CancellationToken ct = default)
        => (await ReadAsync(Key(schedule, false), ct).ConfigureAwait(false))?.Progress();

    internal async Task<StatementFetchState> ClaimAsync(StatementFetchSchedule schedule, bool backfill, CancellationToken ct)
    {
        var key = Key(schedule, backfill);
        var prior = await ReadAsync(key, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        if (prior?.ReservedUntil > now)
            throw new StatementFetchInProgressException();
        var retry = prior is { Status: not ("Imported" or "Released") };
        var document = retry ? prior?.Delivery : null;
        var first = new StatementFetchState(0, key, document == null ? "Fetching" : "Replaying",
            retry ? checked(prior!.Attempt + 1) : 1, now, now.AddMinutes(30), document, null, null);
        return await SaveAsync(prior, first, ct).ConfigureAwait(false);
    }

    public async Task<StatementFetchProgress> ReleaseAsync(StatementFetchSchedule schedule, long version, string actor,
        string reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 512)
            throw new ArgumentException("Record a reason for requesting a replacement document.");
        var previous = await ReadAsync(Key(schedule, false), ct).ConfigureAwait(false);
        if (previous?.Version != version || previous.Status is "Imported" or "Released" || previous.ReservedUntil > DateTimeOffset.UtcNow
            || previous.Delivery == null)
            throw new InvalidOperationException("Refresh the schedule before releasing its retained delivery.");
        var released = previous with
        {
            Status = "Released",
            ReservedUntil = null,
            Delivery = null,
            Actor = actor,
            Reason = reason.Trim()
        };
        return (await SaveAsync(previous, released, ct).ConfigureAwait(false)).Progress();
    }

    internal async Task<(StatementFetchState State, StatementSourceDocument Document)> RetrieveAsync(
        StatementFetchSchedule schedule, StatementFetchState claim, StatementFetchRequest request, CancellationToken ct)
    {
        var previous = claim.Delivery;
        var document = previous == null
            ? await imports.FetchDocumentAsync(request, ct).ConfigureAwait(false)
            : await ReadDocumentAsync(claim, ct).ConfigureAwait(false);
        if (document.Content.Length > imports.Limits.MaxDocumentBytes)
            throw new InvalidDataException("The retrieved statement exceeds the document limit.");

        var captured = document with { Content = document.Content.ToArray() };
        var parse = await ParseAsync(schedule, captured, ct).ConfigureAwait(false);
        var cursors = parse.ActivityCursors ?? [];
        var mapping = parse.ExecutedMappingFingerprint ?? StatementMappingExecutionEvidence.ForBuiltIn(parse.ConnectorId);
        var content = JsonSerializer.SerializeToUtf8Bytes(captured);
        var delivery = new StatementFetchedDocument(Sha256Digest.Compute(content), Sha256Digest.Compute(captured.Content.Span),
            FinancialImportJournal.Hash(parse.Records), mapping, parse.Records.Count, cursors.Sum(c => c.PageCount),
            cursors.LastOrDefault()?.HighWatermark, previous?.RetrievedAt ?? DateTimeOffset.UtcNow);
        if (previous != null && previous != delivery)
            throw new InvalidDataException("The retained statement or executed mapping changed. Release the delivery after review.");
        await store.RetainAsync(claim.Key, content, ct).ConfigureAwait(false);
        var next = claim with { Status = "Importing", Delivery = delivery, ReservedUntil = DateTimeOffset.UtcNow.AddMinutes(30) };
        return (await SaveAsync(claim, next, ct).ConfigureAwait(false), captured);
    }

    private async Task<StatementParseResult> ParseAsync(StatementFetchSchedule schedule,
        StatementSourceDocument document, CancellationToken ct)
    {
        var request = new StatementImportCommitRequest(document, schedule.ConnectorId, schedule.SourceKind,
            schedule.SourceInstitution, schedule.FundAccountId, schedule.ExternalAccountId,
            schedule.PeriodStart!.Value, schedule.PeriodEnd!.Value, schedule.ToleranceProfileId, "statement-fetch-scheduler");
        var parse = await imports.ParseSegmentAsync(request, ct).ConfigureAwait(false);
        if (schedule.ConnectorId is IbFlex.IbFlexStatementConnector.ConnectorId or Alpaca.AlpacaActivityStatementConnector.ConnectorId
            && (parse.ReportedStart != request.PeriodStart || parse.ReportedEnd != request.PeriodEnd
                || parse.ActivityCursors is not { Count: > 0 }))
            throw new InvalidDataException("The provider must confirm the requested period and complete its activity pages.");
        return parse;
    }

    internal async Task ImportedAsync(StatementFetchState claim, StatementFetchSchedule schedule,
        StatementImportCommitResultDto result, CancellationToken ct)
    {
        var scope = schedule.AccountingScope!;
        if (result.OperationsWorkflowId is not Guid operations || operations == Guid.Empty
            || result.AccountingScope != new StatementReconciliationAccountingScopeDto(scope.FundProfileId,
                scope.LedgerBookId, scope.AccountingPeriodId, scope.AsOfDate)
            || string.IsNullOrWhiteSpace(result.RunId) || string.IsNullOrWhiteSpace(result.StatementReconciliationReportWorkflowId)
            || result.RecordCount != claim.Delivery?.Records || result.QuarantinedRows.Count != 0)
            throw new InvalidDataException("Import did not confirm every retrieved row and its accounting workflow.");
        var receipt = new FinancialImportReceipt(result.RunId, operations, result.StatementReconciliationReportWorkflowId,
            result.ReconciliationRoute, DateTimeOffset.UtcNow, result.CloseHandoff);
        await SaveAsync(claim, claim with { Status = "Imported", Receipt = receipt, ReservedUntil = null }, ct)
            .ConfigureAwait(false);
    }

    internal async Task FailedAsync(StatementFetchState claim, bool cancelled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var status = cancelled ? "Cancelled" : claim.Delivery == null ? "FetchFailed" : "ImportFailed";
        try
        {
            await SaveAsync(claim, claim with { Status = status, ReservedUntil = null }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException
            or System.Data.Common.DbException)
        {
            // If the store is unavailable or a new worker holds the reservation, leave
            // durable progress untouched. The existing reservation can expire safely.
        }
    }

    internal async Task<(StatementSourceDocument Document, StatementFetchState State)> ForBatchAsync(
        StatementFetchSchedule schedule, long version, CancellationToken ct)
    {
        var state = await ReadAsync(Key(schedule, false), ct).ConfigureAwait(false);
        if (state?.Version != version || state.Status != "Imported" || state.Delivery == null || state.Receipt == null)
            throw new InvalidOperationException("Refresh the provider delivery before adding it to a batch.");
        var document = await ReadDocumentAsync(state, ct).ConfigureAwait(false);
        var parse = await ParseAsync(schedule, document, ct).ConfigureAwait(false);
        if (FinancialImportJournal.Hash(parse.Records) != state.Delivery.CanonicalDigest
            || (parse.ExecutedMappingFingerprint ?? StatementMappingExecutionEvidence.ForBuiltIn(parse.ConnectorId)) != state.Delivery.MappingRevision)
            throw new InvalidDataException("The retained period delivery requires its original source mapping.");
        return (document, state);
    }

    private async Task<StatementSourceDocument> ReadDocumentAsync(StatementFetchState claim, CancellationToken ct)
    {
        var delivery = claim.Delivery!;
        var content = await store.EvidenceAsync(claim.Key, delivery.Digest, ct).ConfigureAwait(false);
        var document = JsonSerializer.Deserialize<StatementSourceDocument>(content);
        if (document == null || Sha256Digest.Compute(document.Content.Span) != delivery.SourceDigest)
            throw new InvalidDataException("Retained provider bytes have changed.");
        return document;
    }

    private async Task<StatementFetchState?> ReadAsync(string key, CancellationToken ct)
    {
        var head = await store.ReadAsync(key, ct).ConfigureAwait(false);
        if (head == null)
            return null;
        var state = JsonSerializer.Deserialize<StatementFetchState>(head.Journal);
        if (state?.Key != key || state.Version != head.Revision)
            throw new InvalidDataException("Invalid statement fetch checkpoint.");
        return state;
    }

    private async Task<StatementFetchState> SaveAsync(StatementFetchState? previous, StatementFetchState state, CancellationToken ct)
    {
        var prior = previous == null ? null : await store.RetainAsync(state.Key,
            JsonSerializer.SerializeToUtf8Bytes(previous), ct).ConfigureAwait(false);
        var version = previous?.Version ?? 0;
        var next = state with { Version = checked(version + 1), PreviousDigest = prior };
        if (!await store.PublishAsync(state.Key, version, JsonSerializer.SerializeToUtf8Bytes(next), ct).ConfigureAwait(false))
            throw new StatementFetchInProgressException();
        return next;
    }
}
