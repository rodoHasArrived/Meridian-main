// Verbatim copy of BookReceiptEvidenceSource (BookReceiptEvidenceSource.cs and
// BookReceiptEvidenceSource.Postings.cs) at origin/main 30389f2a, before the journal index. It is
// the oracle for BookReceiptEvidenceSourceEquivalenceTests; do not change it to track the source.
#pragma warning disable
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>The pre-index implementation, kept as an equivalence oracle.</summary>
internal sealed class LegacyBookReceiptEvidenceSource(
    IReconciliationApiService? reconciliation = null,
    ICanonicalStatementStore? statements = null,
    IStatementRunMatchArtifactStore? matches = null,
    ILedgerJournalStore? journals = null,
    ISecurityReferenceLookup? securities = null,
    IFundProfileTenancyRegistry? tenancy = null,
    IAccountQueryService? accounts = null,
    IStatementRunRecoveryRepository? recovery = null) : IBookReceiptEvidenceSource
{
    public async Task<BookReceiptSourceSnapshotDto> LoadAsync(BookReceiptQueryDto query,
        IReadOnlyList<BookReceiptExpectationDto> expectations, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(expectations);
        if (reconciliation is null || statements is null || journals is null || tenancy is null || recovery is null)
            return Missing("Authoritative statement, ledger, or book ownership services are unavailable.");
        try
        {
            var book = await journals.GetLedgerBookAsync(query.Scope.LedgerBookId, ct).ConfigureAwait(false);
            var owner = book is null ? null : await tenancy.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
            if (book is null || book.LedgerBookId != query.Scope.LedgerBookId || owner is null
                || !owner.IsHeldBy(query.Scope.TenantId) || !Equal(owner.CompanyId, query.Scope.CompanyId))
                return Missing("The exact book tenant and company ownership is unavailable.");
            var coverage = new List<BookReceiptCoverageDto>();
            var receipts = new List<BookReceiptDto>();
            var postings = new List<BookReceiptPostingDto>();
            var windows = new List<(Guid Account, DateOnly Start, DateOnly End)>();
            var ledger = await ReadLedgerAsync(query, coverage, ct).ConfigureAwait(false);
            var scope = new ReconciliationBreakQueueScope(query.Scope.TenantId, query.Scope.CompanyId);
            var runs = await reconciliation.ListStatementRunsAsync(scope, ct).ConfigureAwait(false);
            foreach (var run in runs.OrderBy(r => r.RunId, StringComparer.Ordinal))
            {
                var authority = await reconciliation.GetStatementRunAuthorizationAsync(run.RunId, scope, ct).ConfigureAwait(false);
                if (authority is null || authority.LedgerBookId != book.LedgerBookId || !Equal(authority.FundProfileId, book.FundProfileId))
                    continue;
                var retained = await statements.GetImportAsync(run.ImportId, ct).ConfigureAwait(false);
                if (retained is null || retained.Import.ImportId != run.ImportId || retained.Import.AccountingScope is not { } accounting
                    || accounting.LedgerBookId != book.LedgerBookId || accounting.AccountingPeriodId != authority.AccountingPeriodId
                    || !Equal(accounting.FundProfileId, book.FundProfileId)
                    || run.RunId != authority.RunId || run.RunId != run.ImportId
                    || accounting.AsOfDate != authority.AsOfDate || retained.Import.StatementDate != authority.AsOfDate
                    || retained.Import.StatementPeriodStart != authority.PeriodStart || retained.Import.StatementPeriodEnd != authority.PeriodEnd
                    || retained.Import.StatementPeriodEnd != authority.AsOfDate
                    || !Equal(retained.Import.FundAccountId, authority.FundAccountId.ToString("D")))
                {
                    coverage.Add(new("receipt-authority", false, "An authorized statement lacks exact retained accounting evidence."));
                    continue;
                }
                var import = retained.Import;
                if (DateOnly.FromDateTime(import.ImportedAtUtc.UtcDateTime) > query.AsOfDate)
                    continue;
                var artifact = matches is null ? null : await matches.GetAsync(run.RunId, ct).ConfigureAwait(false);
                var checkpoint = await recovery.GetAsync(run.RunId, ct).ConfigureAwait(false);
                if (artifact?.MatchGroups is null || checkpoint is null
                    || !StatementReconciliationIntakeAuthority.HasVerifiedCompletion(checkpoint, retained, artifact)
                    || artifact.MatchGroups.Count != artifact.MatchCount || retained.Rows.Count != import.NormalizedRowCount
                    || !Sha256Digest.IsWellFormed(import.SourceFileHash)
                    || !Sha256Digest.IsWellFormed(import.ExecutedMappingFingerprint)
                    || !Sha256Digest.FixedEquals(import.ExecutedMappingFingerprint, artifact.SourceComparisonMappingFingerprint)
                    || checkpoint.UpdatedAtUtc == default || DateOnly.FromDateTime(checkpoint.UpdatedAtUtc.UtcDateTime) > query.AsOfDate)
                {
                    const string reason = "Completed canonical statement and mapping hashes are not established for this daily run.";
                    coverage.Add(new("receipt-completion", false, reason));
                    coverage.Add(new("posting-links", false, reason));
                    continue;
                }
                windows.Add((authority.FundAccountId, authority.PeriodStart, authority.PeriodEnd));
                var runReceipts = new Dictionary<string, BookReceiptDto>(StringComparer.Ordinal);
                foreach (var row in retained.Rows.OrderBy(r => r.SourceRowNumber))
                {
                    var effective = row.SettlementDate ?? row.TradeDate;
                    if (effective > query.AsOfDate)
                        continue;
                    var flow = FlowType(row.ActivityType);
                    if (flow is null)
                    {
                        if (row.CashAmount != 0m && (Equal(row.ActivityType, "transaction") || Equal(row.ActivityType, "cash")))
                            coverage.Add(new("receipt-classification", false, "A provider movement lacks an authoritative income or principal classification."));
                        continue;
                    }
                    if (row.ImportId != import.ImportId || string.IsNullOrWhiteSpace(row.ExternalTransactionId)
                        || string.IsNullOrWhiteSpace(import.SourceInstitution) || string.IsNullOrWhiteSpace(import.ExternalAccountId)
                        || !Equal(row.Account, import.ExternalAccountId))
                    {
                        coverage.Add(new("receipt-identity", false, "A provider receipt lacks a stable payment identity or exact account attribution."));
                        continue;
                    }
                    var security = await ResolveSecurityAsync(row, ct).ConfigureAwait(false);
                    if (security is null)
                    {
                        coverage.Add(new("receipt-security", false, "A provider receipt has no authoritative security identity."));
                        continue;
                    }
                    // Keep the provider kind immutable. Coupon compatibility belongs to
                    // allocation, not a rewrite of cash evidence when accepted terms change.
                    var related = row.RelatedTransactionId;
                    if (row.CashAmount <= 0m && string.IsNullOrWhiteSpace(related))
                    {
                        coverage.Add(new("receipt-reversal", false, "A nonpositive provider receipt has no retained original-payment link."));
                        continue;
                    }
                    var evidence = $"{import.ImportId}:{row.SourceRowNumber}";
                    var receipt = new BookReceiptDto(PaymentId(import.SourceInstitution, import.ExternalAccountId, row.ExternalTransactionId),
                        security.Value, effective, row.Currency.Trim().ToUpperInvariant(), row.CashAmount,
                        import.SourceInstitution.Trim().ToLowerInvariant(),
                        JsonSerializer.Serialize(new[] { import.ExternalAccountId.Trim().ToUpperInvariant(), row.ExternalTransactionId.Trim() }),
                        ExplicitAllocations(row, row.CashAmount, security.Value, row.Currency, expectations),
                        string.IsNullOrWhiteSpace(related) ? null : PaymentId(import.SourceInstitution, import.ExternalAccountId, related),
                        [UiApiRoutes.ReconciliationStatementRunById.Replace("{runId}", Uri.EscapeDataString(run.RunId), StringComparison.Ordinal), $"statement:{evidence}"], flow);
                    receipts.Add(receipt);
                    runReceipts[evidence] = receipt;
                }
                if (!StatementReconciliationIntakeAuthority.CanCompareSourceRun(artifact)
                    || artifact.SourceComparisonPopulationKinds?.Contains("Transaction", StringComparer.OrdinalIgnoreCase) != true)
                    coverage.Add(new("posting-comparison", false, "The retained internal transaction comparison is incomplete; provider cash remains separately observed."));
                ProjectPostings(artifact.MatchGroups, runReceipts, ledger, book.BaseCurrency, authority.FundAccountId,
                    import.ExternalAccountId, query.AsOfDate, expectations, postings, coverage);
            }
            await AddProviderCoverageAsync(book, query, windows, expectations, coverage, ct).ConfigureAwait(false);
            var merged = receipts.GroupBy(r => r.ReceiptId, StringComparer.Ordinal)
                .SelectMany(g => g.GroupBy(r => (r.SecurityId, r.EffectiveDate, r.Currency, r.Amount, r.ReversesReceiptId,
                    r.FlowType, Allocations: JsonSerializer.Serialize(r.Allocations)))
                    .Select(same => same.First() with { EvidenceLinks = same.SelectMany(r => r.EvidenceLinks).Distinct().Order(StringComparer.Ordinal).ToArray() }))
                .OrderBy(r => r.ReceiptId, StringComparer.Ordinal).ToArray();
            var uniquePostings = postings.GroupBy(p => (p.JournalEntryId, p.ReceiptId, p.Currency))
                .SelectMany(g => g.Any(p => !p.IsInferredAllocation) ? g.Where(p => !p.IsInferredAllocation)
                    : g.Any(p => p.ObligationKey.Length > 0) ? g.Where(p => p.ObligationKey.Length > 0) : g)
                .DistinctBy(p => p.PostingId).ToArray();
            var overallocated = uniquePostings.GroupBy(p => (p.JournalEntryId, p.Currency))
                .Where(g => g.Sum(p => p.Amount) > ledger.Where(r => r.Entry.JournalEntryId.ToString("D") == g.Key.JournalEntryId)
                    .SelectMany(r => r.Entry.Lines).Where(IsCashLine)
                    .Where(l => Equal(Currency(l, book.BaseCurrency), g.Key.Currency)).Sum(CashAmount))
                .Select(g => g.Key.JournalEntryId).ToHashSet(StringComparer.Ordinal);
            if (overallocated.Count > 0)
                coverage.Add(new("posting-allocation", false, "Retained matches allocate the same journal cash more than once."));
            coverage.Add(new("Receipts", !coverage.Any(c => !c.IsComplete && !c.Area.StartsWith("posting", StringComparison.Ordinal)),
                "Receipt authority requires complete provider-account coverage and stable payment identities."));
            coverage.Add(new("Postings", !coverage.Any(c => !c.IsComplete && c.Area.StartsWith("posting", StringComparison.Ordinal)),
                "Posting authority requires retained matching and exact journal cash allocation."));
            return new([], merged, uniquePostings.Where(p => !overallocated.Contains(p.JournalEntryId))
                .OrderBy(p => p.PostingId, StringComparer.Ordinal).ToArray(), coverage.Distinct().ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Do not publish an incomplete read as a complete provider population.
            return Missing("The book's retained receipt evidence could not be read completely.");
        }
    }

    private async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadLedgerAsync(BookReceiptQueryDto query,
        List<BookReceiptCoverageDto> coverage, CancellationToken ct)
    {
        try
        {
            var periods = await journals!.ListPeriodsAsync(ledgerBookId: query.Scope.LedgerBookId, ct: ct).ConfigureAwait(false);
            var ids = periods.Where(p => p.LedgerBookId == query.Scope.LedgerBookId).Select(p => p.PeriodId).ToHashSet();
            return (await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: query.Scope.LedgerBookId,
                    EffectiveTo: query.AsOfDate), ct).ConfigureAwait(false))
                .Where(r => ids.Contains(r.PeriodId) && EffectiveDate(r) <= query.AsOfDate
                    && DateOnly.FromDateTime(r.CreatedAt.UtcDateTime) <= query.AsOfDate).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            coverage.Add(new("postings", false, "Posted journal evidence could not be read for the exact book."));
            return [];
        }
    }

    private async Task<Guid?> ResolveSecurityAsync(CanonicalStatementRow row, CancellationToken ct)
    {
        var requested = row.SecurityId is { } id && id != Guid.Empty ? (Guid?)id : null;
        if (securities is null || (requested is null && string.IsNullOrWhiteSpace(row.Symbol)))
            return null;
        var security = await securities.GetByCanonicalAsync(new SecurityReferenceLookupRequest(SecurityId: requested,
            Symbol: row.Symbol, Currency: row.Currency, Source: "canonical-statement"), ct).ConfigureAwait(false);
        return security is { CoverageStatus: WorkstationSecurityCoverageStatus.Resolved, IsInferredMatch: false }
            && (security.Status == SecurityStatusDto.Active || (requested is not null && security.Status == SecurityStatusDto.Inactive))
            && security.SecurityId != Guid.Empty && (requested is null || requested == security.SecurityId)
            && Equal(security.Currency, row.Currency) ? security.SecurityId : null;
    }

    private async Task AddProviderCoverageAsync(LedgerBookRecord book, BookReceiptQueryDto query,
        IReadOnlyList<(Guid Account, DateOnly Start, DateOnly End)> windows, IReadOnlyList<BookReceiptExpectationDto> expectations,
        List<BookReceiptCoverageDto> coverage, CancellationToken ct)
    {
        if (accounts is null || !Guid.TryParse(book.FundProfileId, out var ownerId))
        {
            coverage.Add(new("provider-coverage", false, "The complete book provider-account inventory is unavailable."));
            return;
        }
        var inventory = await accounts.GetFundAccountsAsync(ownerId, ct).ConfigureAwait(false);
        var active = inventory.CustodianAccounts.Concat(inventory.BankAccounts).Concat(inventory.BrokerageAccounts)
            .Where(a => a.IsActive && a.FundId == ownerId).DistinctBy(a => a.AccountId).ToArray();
        if (inventory.FundId != ownerId || active.Length == 0)
        {
            coverage.Add(new("provider-coverage", false, "No authoritative provider-account population is available for this book."));
            return;
        }
        var start = expectations.Where(e => e.DueDate <= query.AsOfDate).Select(e => e.DueDate).DefaultIfEmpty(query.AsOfDate).Min();
        foreach (var account in active)
        {
            var through = start;
            var covered = false;
            foreach (var window in windows.Where(w => w.Account == account.AccountId && w.End >= start).OrderBy(w => w.Start))
            {
                if (window.Start > through)
                    break;
                if (window.End >= query.AsOfDate)
                { covered = true; break; }
                if (window.End.AddDays(1) > through)
                    through = window.End.AddDays(1);
            }
            coverage.Add(new($"provider-account:{account.AccountId:D}", covered,
                covered ? null : "Provider statement coverage is missing or has gaps through the daily run date."));
        }
    }

    private static bool Equal(string? left, string? right) => !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
        && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    private static string? Tag(JournalEntryMetadata metadata, string key) => metadata.Tags?.FirstOrDefault(p => Equal(p.Key, key)).Value;
    private static DateOnly EffectiveDate(LedgerJournalEntryRecord record)
        => record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);
    private static string PaymentId(string provider, string account, string transaction)
        => "provider-payment:" + Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(
            new[] { provider.Trim().ToUpperInvariant(), account.Trim().ToUpperInvariant(), transaction.Trim() }));
    private static string? FlowType(string activity) => new string(activity.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant() switch
    {
        "coupon" or "couponpayment" or "couponreceipt" or "couponreversal" => "coupon",
        "interest" or "interestpayment" or "interestreceipt" or "bondinterest" or "interestreversal" => "interest",
        "principal" or "principalpayment" or "principalreceipt" or "principalrepayment" or "principalpaydown"
            or "redemption" or "maturity" or "principalreversal" => "principal",
        _ => null
    };
    private static BookReceiptSourceSnapshotDto Missing(string reason)
        => new([], [], [], [new("Receipts", false, reason), new("Postings", false, reason)]);

    private static void ProjectPostings(IReadOnlyList<StatementRunMatchGroupRecord> groups,
        IReadOnlyDictionary<string, BookReceiptDto> byEvidence, IReadOnlyList<LedgerJournalEntryRecord> ledger,
        string baseCurrency, Guid fundAccount, string externalAccount, DateOnly asOfDate, IReadOnlyList<BookReceiptExpectationDto> expectations,
        List<BookReceiptPostingDto> postings, List<BookReceiptCoverageDto> coverage)
    {
        var reversed = ReversedJournals(ledger, asOfDate);
        foreach (var group in groups)
        {
            var linked = group.StatementEvidenceReferences.Where(byEvidence.ContainsKey).Select(e => byEvidence[e])
                .DistinctBy(r => r.ReceiptId).ToArray();
            if (linked.Length == 0)
                continue;
            var ids = group.InternalEvidenceReferences.Where(r => r.StartsWith("internal:journal:", StringComparison.Ordinal))
                .Select(r => r["internal:journal:".Length..]).Where(r => Guid.TryParse(r, out _)).Select(Guid.Parse).ToHashSet();
            var records = ledger.Where(r => ids.Contains(r.Entry.JournalEntryId)).ToArray();
            if (linked.Length != group.StatementEvidenceReferences.Count || records.Length != ids.Count || ids.Count == 0
                || (linked.Length > 1 && records.Length > 1)
                || linked.Select(r => r.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            {
                coverage.Add(new("posting-allocation", false, "A retained journal match lacks unambiguous payment membership."));
                continue;
            }
            var currency = linked[0].Currency;
            var cash = records.Where(r => Tag(r.Entry.Metadata, LedgerJournalReversal.ReversalOfTag) is null)
                .Select(r => (Record: r, Amount: r.Entry.Lines.Where(IsCashLine)
                    .Where(l => Equal(l.Account.FinancialAccountId ?? r.Entry.Metadata.FinancialAccountId, externalAccount)
                        || Equal(l.Account.FinancialAccountId ?? r.Entry.Metadata.FinancialAccountId, fundAccount.ToString("D")))
                    .Where(l => Equal(Currency(l, baseCurrency), currency)).Sum(CashAmount)))
                .Where(r => r.Amount > 0m).ToArray();
            if (cash.Sum(r => r.Amount) != linked.Sum(r => r.Amount) || linked.Any(r => r.Amount <= 0))
            {
                coverage.Add(new("posting-allocation", false, "Matched journal cash does not equal the provider receipts."));
                continue;
            }
            var candidate = new List<BookReceiptPostingDto>();
            foreach (var receipt in linked)
            {
                var allocations = ReceiptAllocations(receipt, expectations);
                if (allocations.Count == 0)
                {
                    coverage.Add(new("posting-allocation", false,
                        "Current projections omit the journal allocation; retained queue history must establish its linkage."));
                    // This is an observation of actual journal cash, not a new obligation. Retained
                    // recognized allocations alone may resolve its empty key and observe a reversal.
                    foreach (var (record, amount) in cash)
                        candidate.Add(Posting(record, receipt, string.Empty, linked.Length > 1 ? receipt.Amount : amount,
                            amount, true, reversed, group.MatchGroupId));
                    continue;
                }
                if (allocations.Count > 1 && cash.Length > 1)
                {
                    coverage.Add(new("posting-allocation", false, "Multiple journals and obligations require explicit allocation evidence."));
                    candidate.Clear();
                    break;
                }
                foreach (var (record, amount) in cash)
                    foreach (var allocation in allocations)
                        candidate.Add(Posting(record, receipt, allocation.ObligationKey,
                            allocations.Count > 1 ? allocation.Amount : linked.Length > 1 ? receipt.Amount : amount,
                            amount, receipt.Allocations.Count == 0, reversed, group.MatchGroupId));
            }
            postings.AddRange(candidate);
        }
    }

    private static HashSet<Guid> ReversedJournals(IReadOnlyList<LedgerJournalEntryRecord> ledger, DateOnly asOfDate)
    {
        var reversed = ledger.Select(r => Tag(r.Entry.Metadata, LedgerJournalReversal.ReversalOfTag))
            .Where(s => Guid.TryParse(s, out _)).Select(s => Guid.Parse(s!)).ToHashSet();
        var byId = ledger.ToDictionary(r => r.Entry.JournalEntryId);
        // ReadLedgerAsync already restricts posted records to this book and daily cutoff.
        // Governed adjustments can retain their predecessor without the older reversal.of tag;
        // neither a predecessor link nor a reason label alone establishes a cash reversal.
        foreach (var candidate in ledger)
        {
            if (candidate.PostingKind != LedgerPostingKindDto.Adjustment
                || candidate.SourceJournalEntryId is not { } originalId || originalId == candidate.Entry.JournalEntryId
                || candidate.AdjustmentApproval is not { Status: LedgerAdjustmentApprovalStatusDto.Approved } approval
                || approval.ApprovedAt == default || DateOnly.FromDateTime(approval.ApprovedAt.UtcDateTime) > asOfDate
                || !byId.TryGetValue(originalId, out var original) || candidate.AccountingBasis != original.AccountingBasis)
                continue;
            if (IntercompanyJournalCorrectionEvidence.IsExactInverse(candidate.Entry, original.Entry))
                reversed.Add(originalId);
        }
        return reversed;
    }

    private static BookReceiptPostingDto Posting(LedgerJournalEntryRecord record, BookReceiptDto receipt,
        string key, decimal amount, decimal capacity, bool inferred, HashSet<Guid> reversed, string matchGroup)
        => new($"journal:{record.Entry.JournalEntryId:D}:{receipt.ReceiptId}:{(key.Length == 0 ? "unallocated" : key)}",
            receipt.ReceiptId, key, amount, receipt.Currency, record.Entry.JournalEntryId.ToString("D"),
            EffectiveDate(record), reversed.Contains(record.Entry.JournalEntryId),
            [UiApiRoutes.LedgerPeriodJournalEntries.Replace("{periodId:guid}", record.PeriodId.ToString("D"), StringComparison.Ordinal),
                $"reconciliation-match:{matchGroup}"], capacity, inferred);

    private static IReadOnlyList<BookReceiptAllocationDto> ReceiptAllocations(BookReceiptDto receipt,
        IReadOnlyList<BookReceiptExpectationDto> expectations)
    {
        if (receipt.Allocations.Count > 0)
            return receipt.Allocations;
        var eligible = expectations.Where(e => e.SecurityId == receipt.SecurityId && Equal(e.Currency, receipt.Currency)
            && e.DueDate == receipt.EffectiveDate).ToArray();
        if (Equal(receipt.FlowType, "Interest") || Equal(receipt.FlowType, "Coupon"))
        {
            eligible = eligible.Where(e => Equal(e.FlowType, "Interest") || Equal(e.FlowType, "Coupon")).ToArray();
            if (eligible.Select(e => e.FlowType).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                return [];
        }
        else
            eligible = eligible.Where(e => Equal(e.FlowType, receipt.FlowType)).ToArray();
        if (eligible.Length == 1)
            return [new(eligible[0].ObligationKey, receipt.Amount)];
        var candidates = eligible.Select(e => new ReconciliationMatchKernel.SplitCandidate(e.ObligationKey, e.ExpectedAmount)).ToArray();
        return candidates.Length > 1 && candidates.Sum(c => c.Amount) == receipt.Amount
            && ReconciliationMatchKernel.TryFindSplit(receipt.Amount, candidates, 0m, 4, out var split, out _)
            ? split.Select(s => new BookReceiptAllocationDto(s.Id, s.Amount)).ToArray() : [];
    }

    private static IReadOnlyList<BookReceiptAllocationDto> ExplicitAllocations(CanonicalStatementRow source,
        decimal amount, Guid security, string currency, IReadOnlyList<BookReceiptExpectationDto> expectations)
    {
        var split = source.ReceiptAllocations;
        if (!string.IsNullOrWhiteSpace(split))
        {
            using var document = JsonDocument.Parse(split);
            var allocations = new List<BookReceiptAllocationDto>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var key = item.TryGetProperty("obligationKey", out var keyValue) ? keyValue.GetString() : null;
                var projection = item.TryGetProperty("projectedCashFlowId", out var projectionValue)
                    && Guid.TryParse(projectionValue.GetString(), out var id) ? id : Guid.Empty;
                var resolved = ExplicitKey(key, projection, security, currency, expectations);
                if (resolved is null || !item.TryGetProperty("amount", out var value)
                    || !value.TryGetDecimal(out var allocated) || allocated <= 0m)
                    throw new InvalidDataException("Retained receipt allocation identity or amount is invalid.");
                allocations.Add(new(resolved, allocated));
            }
            if (allocations.Count == 0 || allocations.Sum(a => a.Amount) != Math.Abs(amount)
                || allocations.Select(a => a.ObligationKey).Distinct(StringComparer.Ordinal).Count() != allocations.Count)
                throw new InvalidDataException("Retained receipt allocations do not conserve the provider payment.");
            return allocations.OrderBy(a => a.ObligationKey, StringComparer.Ordinal).ToArray();
        }
        var resolvedKey = ExplicitKey(source.ObligationKey, source.ProjectedCashFlowId ?? Guid.Empty,
            security, currency, expectations);
        return resolvedKey is null ? [] : [new(resolvedKey, Math.Abs(amount))];
    }

    private static string? ExplicitKey(string? key, Guid projection, Guid security, string currency,
        IReadOnlyList<BookReceiptExpectationDto> expectations)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            key = key.Trim();
            var current = expectations.Where(e => e.ObligationKey == key).ToArray();
            if (current.Length > 1 || current.Any(e => e.SecurityId != security || !Equal(e.Currency, currency)))
                throw new InvalidDataException("Receipt allocation conflicts with the obligation's security or currency.");
            // Omission from today's projection never deletes a canonical provider allocation.
            // The queue validates this key against retained history; unknown keys remain invalid.
            return key;
        }
        var matches = expectations.Where(e => projection != Guid.Empty && e.ProjectedCashFlowId == projection
            && e.SecurityId == security && Equal(e.Currency, currency)).ToArray();
        if (projection == Guid.Empty)
            return null;
        return matches.Length == 1 ? matches[0].ObligationKey : BookReceiptProjectionIdentity.For(projection);
    }

    private static bool IsCashLine(LedgerEntry line) => line.Account.AccountType == LedgerAccountType.Asset
        && (line.Account.Name == "Cash" || (line.Account.Name.StartsWith("Cash (", StringComparison.Ordinal)
            && line.Account.Name.EndsWith(")", StringComparison.Ordinal)));
    private static string Currency(LedgerEntry line, string baseCurrency)
        => line.Currency?.TransactionCurrency ?? line.Account.Symbol ?? baseCurrency;
    private static decimal CashAmount(LedgerEntry line)
        => line.Currency is { } currency ? currency.TransactionDebit - currency.TransactionCredit : line.Debit - line.Credit;
}
