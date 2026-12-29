using Meridian.Contracts.Domain;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Reconciliation;

/// <summary>
/// Resolves the internal book (positions, cash, and journal-projected ledger transactions) a
/// statement run reconciles against from Meridian's own retained records, replacing the fail-closed
/// empty default so shipped imports actually reconcile instead of surfacing every external row as an
/// unmatched break. Lives in the application layer so both the browser workstation service graph and
/// the CLI command graph resolve the same retained-book provider over shared account, position, and
/// ledger-journal stores.
/// </summary>
/// <remarks>
/// Sources and assumptions (documented for operator/domain review):
/// <list type="bullet">
///   <item>Cash is read from the account's retained balance timeline as of the statement period end
///     (<see cref="IAccountQueryService.GetBalanceTimelineAsync"/>) — the most recent internal balance
///     at or before the period close, not the account's newest balance, so a closed statement is never
///     reconciled against a balance recorded after the period.</item>
///   <item>Positions are read best-effort from the retained position snapshot effective at or before the
///     statement period end, selected from snapshot history (see <c>ResolvePeriodSnapshotAsync</c>) so a
///     later snapshot never displaces the period-appropriate book; market value is left unspecified so the
///     engine matches on quantity and account/security identity. Governed statement scopes resolve
///     the exact server-owned tenant/company/fund/book/entity partition. Missing ownership never
///     falls back to legacy unowned history; only explicitly unscoped compatibility runs use it.</item>
///   <item>The statement run's <c>FundAccountId</c> must be a Meridian fund-account GUID; an operator
///     label that is not a GUID resolves no internal book, and every row fails closed to a break.</item>
///   <item>Internal records are labeled with the run's external (custodian) account key — the same key
///     the statement side normalizes to — so a statement row reconciles against Meridian's book for the
///     account under reconciliation regardless of the per-row account string the custodian emits.</item>
///   <item>Ledger transactions are projected from posted journals by the composed
///     <see cref="IInternalLedgerTransactionSource"/> (see
///     <see cref="LedgerJournalInternalTransactionSource"/>): for the statement window, journals
///     attributable to this account (metadata or line-level <c>FinancialAccountId</c> equal to the
///     fund-account GUID, the account's ledger reference, or the external custodian key) that move a
///     well-known cash account project into custodian-visible transactions — net cash amount per
///     currency, canonical trade/fee/dividend/transaction type, effective date, and any stamped
///     external (FITID) identity. Pure internal postings (accruals, valuation marks, period close,
///     reversal pairs) are excluded by a conservative rule documented on the source. Journal reads go
///     through the tenant-scoped <c>ILedgerJournalStore.QueryAsync</c> seam. When no journal source is
///     composed, the store is unavailable, or nothing attributes to the account, the population stays
///     empty exactly as before, so the matcher keeps stamping transaction breaks with the
///     informational <c>internal-transaction-population-unavailable</c> classification instead of
///     comparing against a fabricated book; a genuinely projected population restores full blocking
///     authority automatically.</item>
/// </list>
/// Every resolution failure degrades to <see cref="InternalReconciliationPopulations.Empty"/> so the
/// matcher never fabricates a match and the import workflow never throws.
/// </remarks>
public sealed class RetainedInternalReconciliationPopulationProvider(
    IAccountQueryService? accounts = null,
    IPositionSnapshotStore? positionSnapshots = null,
    ILogger<RetainedInternalReconciliationPopulationProvider>? logger = null,
    IInternalLedgerTransactionSource? ledgerTransactionSource = null,
    Func<IAccountQueryService?>? accountQueryResolver = null,
    ILedgerJournalStore? ledgerStore = null,
    IFundProfileTenancyRegistry? tenancy = null,
    Func<IBankReconciliationStore?>? bankStoreResolver = null)
    : IInternalReconciliationPopulationProvider
{
    public async Task<InternalReconciliationPopulations> GetPopulationsAsync(
        InternalReconciliationPopulationContext context,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        if (!Guid.TryParse(context.FundAccountId, out var accountId))
        {
            return InternalReconciliationPopulations.Empty;
        }

        var readingBankEvidence = false;
        try
        {
            // Command discovery also builds this provider for help and configuration diagnostics.
            // Those commands must remain available when account tenancy configuration is invalid.
            // Resolve their account authority only when reconciliation actually reads the book.
            var accountQueries = accounts ?? accountQueryResolver?.Invoke();
            if (accountQueries is null)
                return InternalReconciliationPopulations.Empty;

            var account = await accountQueries.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            if (account is null || !account.IsActive)
            {
                return InternalReconciliationPopulations.Empty;
            }

            if (context.AccountingScope is { } scope && !await MatchesAccountingScopeAsync(account, scope, ct).ConfigureAwait(false))
            {
                return InternalReconciliationPopulations.Empty;
            }

            // Both sides of the match are keyed by the run's external (custodian) account so the
            // per-row account string a statement carries (an IBAN, a bank id, a broker account number)
            // does not have to equal Meridian's internal account code for the books to reconcile.
            var accountLabel = string.IsNullOrWhiteSpace(context.ExternalAccountId)
                ? context.FundAccountId
                : context.ExternalAccountId.Trim();

            // A default (unset) period end means "no ceiling" — fall back to the newest retained
            // records rather than filtering everything out against DateOnly.MinValue.
            var asOfCeiling = context.StatementPeriodEnd == default
                ? (DateOnly?)null
                : context.StatementPeriodEnd;

            var cash = await ReadCashAsync(accountQueries, accountId, accountLabel, asOfCeiling, ct).ConfigureAwait(false);
            var (owner, canReadPositions, bookBaseCurrency) = await ResolveBookOwnerAsync(context, account, ct).ConfigureAwait(false);
            var positions = !canReadPositions
                ? []
                : await ReadPositionsAsync(positionSnapshots, account, context.FundAccountId, accountLabel, asOfCeiling, owner, ct).ConfigureAwait(false);
            var ledgerTransactions = await ReadLedgerTransactionsAsync(ledgerTransactionSource, account, context, accountLabel, ct).ConfigureAwait(false);

            StatementBankActivity? bank = null;
            if (account.AccountType == AccountTypeDto.Bank &&
                owner is not null && context.SourceFileHash is { Length: 64 } digest)
            {
                // An unavailable bank store must not turn a required comparison into a
                // successful ledger-only match. The caller can retry the same retained import.
                readingBankEvidence = true;
                if (bankStoreResolver?.Invoke() is { } bankStore)
                {
                    bank = await bankStore.ReadBankActivityAsync(
                        StatementAccountScope.From(account, owner.TenantId, owner.CompanyId), digest,
                        context.StatementPeriodStart, context.StatementPeriodEnd, context.ExpectedBankStatementReceiptId, ct).ConfigureAwait(false);
                }
                else if (context.ExpectedBankStatementReceiptId.HasValue)
                {
                    throw new InvalidDataException("The published statement requires its bank evidence store.");
                }
            }
            return new InternalReconciliationPopulations(positions, cash, ledgerTransactions)
            {
                BankActivity = bank,
                BookBaseCurrency = bank is null ? null : bookBaseCurrency
            };
        }
        catch (Exception ex) when (readingBankEvidence && ex is not OperationCanceledException)
        {
            logger?.LogWarning("Could not verify retained bank activity. Failure type {FailureType}.", ex.GetType().Name);
            throw new InvalidDataException("Bank evidence could not be verified. Restore it and retry reconciliation.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed: a resolution error must surface statement rows as breaks for operator
            // review rather than throw out of the import workflow.
            // Composed sources receive the external account label and may echo it in exception
            // text. Keep the exception object out of logs so an IBAN, bank id, or broker account
            // number cannot cross this outer fail-closed boundary through a provider message.
            logger?.LogWarning(
                "Failed to resolve internal reconciliation populations for fund account {FundAccountId}; " +
                "reconciling against an empty book; failure type {FailureType}.",
                context.FundAccountId,
                ex.GetType().Name);
            return InternalReconciliationPopulations.Empty;
        }
    }

    private async Task<bool> MatchesAccountingScopeAsync(AccountSummaryDto account,
        Meridian.Domain.Reconciliation.StatementAccountingScope scope, CancellationToken ct)
    {
        // Fund-profile identity is not a fund-node GUID. Resolve that relationship from the
        // authoritative book rather than parsing an operator/profile identifier as a fund id.
        if (ledgerStore is not null)
        {
            var book = await ledgerStore.GetLedgerBookAsync(scope.LedgerBookId, ct).ConfigureAwait(false);
            return book is not null && string.Equals(book.FundProfileId, scope.FundProfileId, StringComparison.OrdinalIgnoreCase)
                && ((book.FundStructureNodeKind == FundStructureNodeKindDto.Fund && book.FundStructureNodeId == account.FundId)
                    || (book.FundStructureNodeKind == FundStructureNodeKindDto.Account && book.FundStructureNodeId == account.AccountId)
                    || (book.FundStructureNodeKind == FundStructureNodeKindDto.Entity && book.FundStructureNodeId == account.EntityId));
        }
        // Retained compatibility constructors can still forward legacy fund-scoped journal reads.
        // They cannot resolve owner-scoped positions and never consult an unowned partition.
        return account.FundId.HasValue && Guid.TryParse(scope.FundProfileId, out var fundId) && account.FundId.Value == fundId;
    }

    private async Task<(PositionSnapshotOwnerScope? Owner, bool CanReadPositions, string? BookBaseCurrency)> ResolveBookOwnerAsync(
        InternalReconciliationPopulationContext context, AccountSummaryDto account, CancellationToken ct)
    {
        if (context.AccountingScope is not { } scope || ledgerStore is null || tenancy is null || account.EntityId is null)
            return (null, context.AccountingScope is null, null);
        var book = await ledgerStore.GetLedgerBookAsync(scope.LedgerBookId, ct).ConfigureAwait(false);
        var period = await ledgerStore.GetPeriodAsync(scope.AccountingPeriodId, ct).ConfigureAwait(false);
        if (book is null || period?.LedgerBookId != book.LedgerBookId ||
            !string.Equals(book.FundProfileId, scope.FundProfileId, StringComparison.OrdinalIgnoreCase) ||
            !((book.FundStructureNodeKind == FundStructureNodeKindDto.Fund && book.FundStructureNodeId == account.FundId)
                || (book.FundStructureNodeKind == FundStructureNodeKindDto.Account && book.FundStructureNodeId == account.AccountId)
                || (book.FundStructureNodeKind == FundStructureNodeKindDto.Entity && book.FundStructureNodeId == account.EntityId)))
            return (null, false, null);
        var ownership = await tenancy.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
        if (ownership is null || string.IsNullOrWhiteSpace(ownership.TenantId) || string.IsNullOrWhiteSpace(ownership.CompanyId))
            return (null, false, null);
        // Bank accounts can settle in a currency different from their reporting book.
        // Keep the stricter denomination requirement for the position snapshot lane.
        return (new PositionSnapshotOwnerScope(ownership.TenantId.Trim(), ownership.CompanyId.Trim(),
            book.FundProfileId, book.LedgerBookId, account.EntityId.Value.ToString("D")),
            string.Equals(book.BaseCurrency, account.BaseCurrency, StringComparison.OrdinalIgnoreCase), book.BaseCurrency);
    }

    private static async Task<IReadOnlyList<InternalCashBalance>> ReadCashAsync(
        IAccountQueryService accounts,
        Guid accountId,
        string accountLabel,
        DateOnly? asOfCeiling,
        CancellationToken ct)
    {
        // Resolve the balances the statement period closes on, not the account's newest balances:
        // reconciling a closed statement period against a balance recorded after the period end would
        // compare across time and manufacture spurious breaks. Bound the timeline by the period end and
        // keep only balances at or before it.
        var timeline = await accounts
            .GetBalanceTimelineAsync(accountId, null, asOfCeiling, ct)
            .ConfigureAwait(false);

        var eligible = (timeline ?? [])
            .Where(snapshot => snapshot is not null
                && !string.IsNullOrWhiteSpace(snapshot.Currency)
                && (asOfCeiling is null || snapshot.AsOfDate <= asOfCeiling.Value));

        // One balance per currency: an account can retain balances in several currencies at the period
        // close (USD and EUR, ...), and the matcher reconciles a separate cash row per currency. Emitting
        // only the globally-latest snapshot would drop every other currency and turn each into a spurious
        // unmatched break, so take the latest eligible snapshot per normalized currency and return them all.
        return eligible
            .GroupBy(snapshot => snapshot.Currency.Trim().ToUpperInvariant())
            .Select(group =>
            {
                var latest = group
                    .OrderByDescending(snapshot => snapshot.AsOfDate)
                    .ThenByDescending(snapshot => snapshot.RecordedAt)
                    .First();
                return new InternalCashBalance(
                    $"internal-cash:{accountLabel}:{group.Key}",
                    accountLabel,
                    latest.Currency,
                    latest.CashBalance,
                    $"internal:balance:{latest.SnapshotId:D}",
                    latest.AsOfDate);
            })
            .ToArray();
    }

    /// <summary>
    /// Projects the account's posted journals for the statement window into custodian-visible
    /// internal transactions. The aliases are every identifier a journal may be stamped with for
    /// this account; the source projects only journals attributable to one of them and fails
    /// closed to an empty population itself, so a missing or unavailable journal source degrades
    /// the transaction lane alone — cash and positions keep reconciling.
    /// </summary>
    private static async Task<IReadOnlyList<InternalLedgerTransaction>> ReadLedgerTransactionsAsync(
        IInternalLedgerTransactionSource? ledgerTransactionSource,
        AccountSummaryDto account,
        InternalReconciliationPopulationContext context,
        string accountLabel,
        CancellationToken ct)
    {
        if (ledgerTransactionSource is null)
        {
            return [];
        }

        var aliases = new List<string> { account.AccountId.ToString("D") };
        if (!string.IsNullOrWhiteSpace(account.LedgerReference))
        {
            aliases.Add(account.LedgerReference.Trim());
        }

        if (!string.IsNullOrWhiteSpace(context.ExternalAccountId))
        {
            aliases.Add(context.ExternalAccountId.Trim());
        }

        return await ledgerTransactionSource
            .GetTransactionsAsync(
                new InternalLedgerTransactionQuery(
                    accountLabel,
                    aliases,
                    context.StatementPeriodStart,
                    context.StatementPeriodEnd,
                    context.BaseCurrency)
                {
                    AccountingScope = context.AccountingScope,
                    FundAccountId = account.AccountId
                },
                ct)
            .ConfigureAwait(false) ?? [];
    }

    private static async Task<IReadOnlyList<InternalPortfolioPosition>> ReadPositionsAsync(
        IPositionSnapshotStore? positionSnapshots,
        AccountSummaryDto account,
        string accountIdText,
        string accountLabel,
        DateOnly? asOfCeiling,
        PositionSnapshotOwnerScope? owner,
        CancellationToken ct)
    {
        if (positionSnapshots is null || string.IsNullOrWhiteSpace(account.RunId))
        {
            return [];
        }

        var snapshot = await ResolvePeriodSnapshotAsync(positionSnapshots, account.RunId.Trim(), accountIdText, asOfCeiling, owner, ct)
            .ConfigureAwait(false);
        if (snapshot is null || snapshot.Positions.Count == 0)
        {
            return [];
        }

        var asOfDate = DateOnly.FromDateTime(snapshot.AsOf.UtcDateTime);
        var positions = new List<InternalPortfolioPosition>(snapshot.Positions.Count);
        foreach (var position in snapshot.Positions)
        {
            if (position.Quantity == 0m || string.IsNullOrWhiteSpace(position.Symbol))
            {
                continue;
            }

            positions.Add(new InternalPortfolioPosition(
                $"internal-pos:{accountLabel}:{position.Symbol}",
                accountLabel,
                position.Symbol,
                asOfDate,
                position.Quantity,
                MarketValue: null,
                $"internal:position:{snapshot.RunId}:{position.Symbol}")
            {
                // Bond holdings carry the book's accrued interest so a custodian statement that
                // states accrued interest reconciles against it instead of raising "unavailable".
                AccruedInterest = position.AccruedInterest
            });
        }

        return positions;
    }

    // Resolve the position snapshot the statement period closes on. With a period ceiling, select the
    // latest snapshot at or before it from history rather than the account's newest snapshot: a run with
    // both a period-end snapshot and a later one must still reconcile against the period-appropriate book
    // instead of discarding every position because the newest snapshot post-dates the period. Without a
    // ceiling, fall back to the newest retained snapshot.
    private static async Task<AccountSnapshotRecord?> ResolvePeriodSnapshotAsync(
        IPositionSnapshotStore positionSnapshots,
        string runId,
        string accountIdText,
        DateOnly? asOfCeiling,
        PositionSnapshotOwnerScope? owner,
        CancellationToken ct)
    {
        if (asOfCeiling is null)
        {
            return owner is null
                ? await positionSnapshots.GetLatestSnapshotAsync(runId, accountIdText, ct).ConfigureAwait(false)
                : await positionSnapshots.GetLatestSnapshotAsync(runId, accountIdText, owner, ct).ConfigureAwait(false);
        }

        var ceiling = new DateTimeOffset(asOfCeiling.Value.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        AccountSnapshotRecord? latest = null;
        var history = owner is null
            ? positionSnapshots.GetSnapshotHistoryAsync(runId, accountIdText, DateTimeOffset.MinValue, ceiling, ct)
            : positionSnapshots.GetSnapshotHistoryAsync(runId, accountIdText, owner, DateTimeOffset.MinValue, ceiling, ct);
        await foreach (var candidate in history.ConfigureAwait(false))
        {
            // Keep the latest snapshot effective at or before the period close; the explicit ceiling
            // check stays correct even if a store streams a record outside the requested bound.
            if (candidate.AsOf > ceiling)
            {
                continue;
            }

            if (latest is null || candidate.AsOf.ToUniversalTime() > latest.AsOf.ToUniversalTime())
            {
                latest = candidate;
                continue;
            }

            if (candidate.AsOf.ToUniversalTime() == latest.AsOf.ToUniversalTime() &&
                !PositionSnapshotEquivalence.AreEquivalent(candidate, latest))
            {
                throw new PositionSnapshotConflictException(
                    candidate.RunId,
                    candidate.AccountId,
                    candidate.AsOf);
            }
        }

        return latest;
    }
}
