using System.Data;
using System.Runtime.CompilerServices;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>
/// The opening of one financial account: one acquisition per open lot and, when the account holds
/// cash, one cash journal. Exactly one journal carries the account's opening key.
/// </summary>
public sealed record LedgerAccountOpeningCommand(
    LedgerJournalEntryWrite? CashJournal,
    IReadOnlyList<AtomicTaxLotJournalCommand> Lots);

/// <summary>Posts an account opening so that its journals and lots are all retained or none are.</summary>
public interface ILedgerAccountOpeningStore
{
    /// <summary>An opening that is already posted is refused; it is never repeated or extended.</summary>
    Task PostAccountOpeningAsync(LedgerAccountOpeningCommand command, CancellationToken ct = default);
}

public sealed partial class PostgresLedgerJournalStore : ILedgerAccountOpeningStore
{
    /// <summary>Longest opening one transaction posts, so it cannot hold up other postings for long.</summary>
    public const int MaximumOpeningLots = 1_000;

    // The journals of the opening each transaction is posting. The cutover rule refuses other
    // activity on the opening date and must not mistake these for it.
    private readonly ConditionalWeakTable<NpgsqlTransaction, Guid[]> _openingJournals = new();

    /// <inheritdoc />
    public async Task PostAccountOpeningAsync(LedgerAccountOpeningCommand command, CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(command.Lots);
        if (command.Lots.Count > MaximumOpeningLots)
            throw new LedgerValidationException($"An account opening can hold at most {MaximumOpeningLots} lots.");
        var lots = command.Lots.Select(NormalizeAndValidateAtomicTaxLotCommand).ToArray();
        var cash = command.CashJournal is { } journal
            ? AccountingPostingCommandValidator.NormalizeAndValidate(journal, _options.RequireGovernedPostingCommand, _options.RequireExpectedVersion)
            : null;
        var writes = (cash is null ? [] : new[] { cash }).Concat(lots.Select(static lot => lot.Journal)).ToArray();
        ValidateOpeningSet(lots, writes);
        await LedgerPostingRetry.RunAsync(async token =>
        {
            await PostLotSetOnceAsync(cash, lots, writes, "account opening", token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private static void ValidateOpeningSet(AtomicTaxLotJournalCommand[] lots, LedgerJournalEntryWrite[] writes)
    {
        if (writes.Length == 0)
            throw new LedgerValidationException("An account opening needs cash or at least one lot.");
        var first = writes[0];
        var account = first.Entry.Lines[0].Account.FinancialAccountId;
        var date = first.Entry.Metadata.EffectiveDate;
        if (string.IsNullOrWhiteSpace(account) || date is null || first.LedgerBookId is null)
            throw new LedgerValidationException("An account opening requires its book, financial account and effective date.");
        if (writes.Any(write => write.LedgerBookId != first.LedgerBookId || write.PeriodId != first.PeriodId
                || write.Entry.Metadata.EffectiveDate != date || write.PostingKind != Meridian.Contracts.Ledger.LedgerPostingKindDto.Originating
                || write.Entry.Lines.Any(line => !string.Equals(line.Account.FinancialAccountId, account, StringComparison.OrdinalIgnoreCase))))
            throw new LedgerValidationException("Every journal of an opening must belong to one book, account, period and date.");
        if (writes.Select(static write => write.Entry.JournalEntryId).Distinct().Count() != writes.Length
            || lots.Select(static lot => lot.AcquisitionLot!.TaxLotRecordId).Distinct().Count() != lots.Length)
            throw new LedgerValidationException("An account opening repeats a journal or a lot.");
        var openingKey = $"{PortfolioOpeningKeyPrefix}{first.LedgerBookId:D}:{account}";
        if (writes.Count(write => string.Equals(write.Entry.Metadata.IdempotencyKey, openingKey, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new LedgerValidationException("Exactly one journal must carry the opening identity of the account.");
        if (lots.Any(static lot => lot.MutationKind != AtomicTaxLotMutationKind.Acquisition || lot.Direction != OpenLotDirection.Long
                || lot.AcquisitionLot!.Acquisition is null || !OpenLotCarryingAccounts.Matches(lot.AcquisitionLot.Account, lot.Direction)))
            throw new LedgerValidationException("An account opening supports long lots with complete acquisition facts only.");
        if (lots.Any(lot => lot.AcquisitionLot!.AcquiredDate > date))
            throw new LedgerValidationException("An opening lot cannot be acquired after the opening date.");
        if (lots.Select(static lot => lot.ExpectedPeriodVersion).Distinct().Count() > 1)
            throw new LedgerValidationException("The lots of an opening were reviewed against different versions of the period.");
    }

    private async Task PostLotSetOnceAsync(LedgerJournalEntryWrite? cash, AtomicTaxLotJournalCommand[] lots,
        LedgerJournalEntryWrite[] writes, string subject, CancellationToken ct)
    {
        // Same order of admission, barriers, queue and locks as one atomic lot posting.
        var bookId = writes[0].LedgerBookId!.Value;
        using var admission = await LedgerPostingAdmission
            .EnterAsync(_options.ConnectionString, LedgerPostingAdmission.LongestWait, ct).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await WaitForBookBarriersAsync(connection, writes[0], ct).ConfigureAwait(false);
        await using var queue = await LedgerPostingQueue
            .EnterAsync(connection, _options.SchemaName, LedgerPostingQueue.LongestWait, ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await LockCouponHistoryBoundaryAsync(connection, transaction, writes.Any(NeedsCouponHistoryBoundary), ct).ConfigureAwait(false);
        await AcquireAppendEntitlementBookAsync(connection, transaction, writes[0], ct).ConfigureAwait(false);
        await EnsureBookWriteAuthorityAsync(connection, transaction, bookId, ct).ConfigureAwait(false);
        await EnsureTenantRowAsync(connection, transaction, "accounting_periods", "period_id", writes[0].PeriodId, false, ct).ConfigureAwait(false);
        foreach (var lot in lots.OrderBy(static lot => lot.MutationBatchId))
        {
            await AcquireAtomicTaxLotIdentityLocksAsync(connection, transaction, lot, ct).ConfigureAwait(false);
            if ((await _lotReader.LockCollisionsAsync(connection, transaction, lot, ct).ConfigureAwait(false)).Count > 0)
                throw new LedgerValidationException($"This {subject}, or part of it, is already posted.");
        }

        // Npgsql reuses its transaction objects, so the exemption must end with this transaction.
        using var opening = new OpeningJournalScope(_openingJournals, transaction, [.. writes.Select(static write => write.Entry.JournalEntryId)]);
        await using var postingAuthority = await AcquirePostingAuthorityAsync(connection, transaction, writes, ct).ConfigureAwait(false);
        var book = await LoadLedgerBookAsync(connection, transaction, bookId, ct).ConfigureAwait(false)
            ?? throw new LedgerValidationException($"The ledger book of the {subject} was not found.");
        var period = await LoadPeriodAsync(connection, transaction, writes[0].PeriodId, forUpdate: true,
            callerTenantId: _tenantScope.IsFailClosed ? ResolveCallerTenant() : null, ct: ct).ConfigureAwait(false);
        if (period is null || period.LedgerBookId != book.LedgerBookId)
            throw new LedgerValidationException($"The accounting period of the {subject} does not belong to its ledger book.");
        if (lots.Length > 0 && lots[0].ExpectedPeriodVersion != period.Version)
            throw new LedgerValidationException($"The accounting period changed after this {subject} was reviewed. Review it again.");

        if (cash is not null)
        {
            if (await TryResolveCommittedReplayAsync(connection, transaction, cash, ct).ConfigureAwait(false))
                throw new LedgerValidationException($"This {subject}, or part of it, is already posted.");
            await AppendJournalWithinTransactionAsync(connection, transaction, cash, ct).ConfigureAwait(false);
        }

        foreach (var lot in lots)
        {
            await LockAcquisitionDisposalAuthorityAsync(connection, transaction, lot, ct).ConfigureAwait(false);
            await AppendJournalWithinTransactionAsync(connection, transaction, lot.Journal, ct).ConfigureAwait(false);
            var recordedAt = DateTimeOffset.UtcNow;
            await InsertAtomicTaxLotBatchAsync(connection, transaction, lot, recordedAt, ct).ConfigureAwait(false);
            var mutation = await ApplyAcquisitionAsync(connection, transaction, lot, recordedAt, ct).ConfigureAwait(false);
            ValidateAtomicJournalLotEconomics(lot, [mutation]);
            await InsertTaxLotMutationAsync(connection, transaction, mutation, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private Guid[] OpeningJournalsOf(NpgsqlTransaction transaction)
        => _openingJournals.TryGetValue(transaction, out var journals) ? journals : [];

    private sealed class OpeningJournalScope : IDisposable
    {
        private readonly ConditionalWeakTable<NpgsqlTransaction, Guid[]> _scopes;
        private readonly NpgsqlTransaction _transaction;

        public OpeningJournalScope(ConditionalWeakTable<NpgsqlTransaction, Guid[]> scopes, NpgsqlTransaction transaction, Guid[] journals)
        {
            (_scopes, _transaction) = (scopes, transaction);
            scopes.AddOrUpdate(transaction, journals);
        }

        public void Dispose() => _scopes.Remove(_transaction);
    }
}
