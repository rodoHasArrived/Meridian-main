using System.Text.Json;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.AccountOpening;

/// <summary>The opening cannot post as it stands, or it changed after it was reviewed.</summary>
public sealed class AccountOpeningReviewException(string message) : InvalidOperationException(message);

/// <summary>
/// Opens one account in a ledger book from an accepted statement and the broker's lot file. The cash,
/// the cost of every holding and its lots post in one transaction, or nothing does.
/// </summary>
public sealed class AccountOpeningService(
    ILedgerJournalStore journals,
    ILedgerAccountOpeningStore openings,
    IAccountQueryService accounts,
    LotExchangeService lotFiles,
    ISecurityMasterQueryService securities,
    ISecurityResolver resolver,
    IInstrumentPositionProjectionStore positions,
    TimeProvider? timeProvider = null)
{
    internal const string SelfAttestation =
        "Self-attested. The person posting this opening also prepared the statement or lot file. No independent review was recorded.";
    internal const string SeparateUsers =
        "The opening records different users for preparation and posting. This alone does not establish independent review.";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly PostedAccountOpeningReader _posted = new(journals);

    /// <summary>
    /// Returns null when the book or the chosen account does not exist in this scope. Without a chosen
    /// account it lists the accounts; without a statement date it uses the latest accepted statement.
    /// </summary>
    public async Task<LedgerAccountOpeningDto?> ReviewAsync(Guid ledgerBookId, Guid? accountId, DateOnly? statementDate, string? lotFileId,
        string tenantId, string companyId, string actor, CancellationToken ct = default)
        => (await ReadAsync(ledgerBookId, accountId, statementDate, lotFileId, tenantId, companyId, actor, ct).ConfigureAwait(false))?.View;

    /// <summary>Posts the reviewed opening. A repeat identifies the existing receipt and changes no journal.</summary>
    public async Task<LedgerAccountOpeningDto?> PostAsync(Guid ledgerBookId, PostLedgerAccountOpeningRequest request,
        string tenantId, string companyId, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var review = await ReadAsync(ledgerBookId, request.AccountId, request.StatementDate, request.LotFileId, tenantId, companyId, actor, ct).ConfigureAwait(false);
        if (review is not { View: { Review: { } opening } view })
            return null;
        if (opening.Status == LedgerAccountOpeningStatus.Posted)
        {
            if (view.StatementDate != request.StatementDate)
                throw new AccountOpeningReviewException($"This account is already open from the statement of {view.StatementDate:yyyy-MM-dd}.");
            // A second operator can have reviewed another file for the same statement date.
            return view with
            {
                Review = opening with
                {
                    Notes = ["This account was already open. This request posted nothing. The figures and journals below belong to the existing opening."]
                }
            };
        }
        if (opening.Status == LedgerAccountOpeningStatus.Blocked || review.Plan is not { } plan)
            throw new AccountOpeningReviewException(string.Join(" ", opening.Blockers));
        if (!string.Equals(opening.ReviewToken, request.ReviewToken, StringComparison.Ordinal))
            throw new AccountOpeningReviewException("The statement, lot file, security records or period changed after this review. Review the opening again before posting.");

        var held = new Dictionary<Guid, BookPositionDto>();
        foreach (var securityId in plan.Draft.Lots.Select(static lot => lot.Security.SecurityId).Distinct())
            held[securityId] = await AccountBookPosition.FindOrCreateAsync(positions, plan.Scope, securityId,
                plan.Scope.SelfAttested ? SelfAttestation : SeparateUsers, "AccountOpening", ct).ConfigureAwait(false);
        await openings.PostAccountOpeningAsync(AccountOpeningCommandBuilder.Build(plan.Scope, plan.Draft.Cash!.Value, plan.Draft.Lots, held), ct).ConfigureAwait(false);
        return await ReviewAsync(ledgerBookId, request.AccountId, request.StatementDate, request.LotFileId, tenantId, companyId, actor, ct).ConfigureAwait(false);
    }

    /// <summary>True when the account belongs to the owner of the book, so the book may hold its balances.</summary>
    public static bool Owns(LedgerBookRecord book, AccountSummaryDto account)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(account);
        Guid? owner = book.FundStructureNodeKind switch
        {
            FundStructureNodeKindDto.Account => account.AccountId,
            FundStructureNodeKindDto.Entity => account.EntityId,
            FundStructureNodeKindDto.Fund => account.FundId,
            FundStructureNodeKindDto.Sleeve => account.SleeveId,
            FundStructureNodeKindDto.Vehicle => account.VehicleId,
            _ => null
        };
        return owner is { } id && id != Guid.Empty && id == book.FundStructureNodeId;
    }

    private async Task<OpeningReading?> ReadAsync(Guid bookId, Guid? accountId, DateOnly? statementDate, string? lotFileId,
        string tenantId, string companyId, string actor, CancellationToken ct)
    {
        if (await journals.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false) is not { } book)
            return null;
        var owned = (await accounts.ListAccountsAsync(null, true, null, ct).ConfigureAwait(false))
            .Where(account => account.AccountType != AccountTypeDto.Bank && Owns(book, account))
            .OrderBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        var view = new LedgerAccountOpeningDto(book.LedgerBookId, book.DisplayName, book.BaseCurrency,
            [.. owned.Select(static account => new LedgerAccountOpeningAccountDto(account.AccountId, account.DisplayName, account.Institution))],
            null, null, null, [], [], null);
        if (accountId is null)
            return new(view, null);
        if (owned.FirstOrDefault(candidate => candidate.AccountId == accountId) is not { } account)
            return null;

        view = view with { AccountId = account.AccountId };
        if (await _posted.ReadAsync(bookId, account.AccountId, ct).ConfigureAwait(false) is { } posted)
            return new(view with { StatementDate = posted.StatementDate, StatementDates = [posted.StatementDate], Review = View(posted) }, null);

        var statements = (await accounts.GetBalanceTimelineAsync(account.AccountId, ct: ct).ConfigureAwait(false))
            .Where(static balance => StatementBalanceSource.IsStatement(balance.Source)).ToArray();
        var dates = statements.Select(static balance => balance.AsOfDate).Distinct().OrderDescending().ToArray();
        view = view with { StatementDates = dates };
        if ((statementDate ?? (dates.Length > 0 ? dates[0] : null)) is not { } asOf)
            return new(view, null);

        var listing = await lotFiles.ListStagesAsync(tenantId, companyId, ct: ct).ConfigureAwait(false);
        var stage = string.IsNullOrWhiteSpace(lotFileId) ? null
            : await lotFiles.GetStageAsync(tenantId, companyId, lotFileId, ct).ConfigureAwait(false)
                ?? throw new AccountOpeningReviewException("The chosen lot file is no longer retained. Choose another one.");
        var files = listing.Stages
            .Where(file => file.AsOfDate == asOf && file.Status == HoldingsStageStatus.Ready && file.StageId != stage?.StageId)
            .Select(static file => new LedgerAccountOpeningLotFileDto(file.StageId, file.SourceFileName, file.AccountId, file.StagedAtUtc, file.StagedBy))
            .ToList();
        // The bounded listing can lose a selection between review and reload. Use the verified stage
        // for that row, even when a saved link is now the only way to reach it.
        if (stage is { Status: HoldingsStageStatus.Ready } && stage.AsOfDate == asOf)
            files.Add(new(stage.StageId, stage.SourceFileName, stage.AccountId, stage.StagedAtUtc, stage.StagedBy));
        view = view with
        {
            StatementDate = asOf,
            LotFileId = stage?.StageId,
            LotFiles = [.. files.OrderByDescending(static file => file.StagedAtUtc)],
            LotFileListIncomplete = listing.Truncated || listing.Unreadable > 0
        };
        return await PlanAsync(view, book, account, asOf, statements, stage, actor, ct).ConfigureAwait(false);
    }

    private async Task<OpeningReading> PlanAsync(LedgerAccountOpeningDto view, LedgerBookRecord book, AccountSummaryDto account, DateOnly asOf,
        IReadOnlyList<AccountBalanceSnapshotDto> statements, LotExchangeStage? stage, string actor, CancellationToken ct)
    {
        var snapshot = await accounts.GetCustodianSnapshotAsync(account.AccountId, asOf, ct: ct).ConfigureAwait(false);
        if (snapshot?.Batch is not { Authority: { IsAccepted: true, IsFullSnapshot: true } } || snapshot.Batch.AsOfDate != asOf)
            snapshot = null;
        // The positions and the cash must come from the same import.
        var balance = snapshot is null ? null : statements.FirstOrDefault(row => row.AsOfDate == asOf
            && StatementBalanceSource.EvidenceFor(row.ExternalReference) == snapshot.Batch.Authority!.SourceEvidenceId);
        var find = await SecuritiesAsync(snapshot?.Lines ?? [], stage, asOf, ct).ConfigureAwait(false);
        var draft = AccountOpeningReview.Read(book.BaseCurrency, asOf, balance, snapshot?.Lines ?? [], stage, find);

        var openingDate = asOf.AddDays(1);
        var blockers = new List<string>();
        if (snapshot is null)
            blockers.Add($"No accepted statement for {asOf:yyyy-MM-dd} lists the account's positions. Accept one in Accounting → Reconciliation first.");
        var period = (await journals.ListPeriodsAsync(book.LedgerBookId, ct: ct).ConfigureAwait(false))
            .FirstOrDefault(candidate => candidate.StartDate <= openingDate && candidate.EndDate >= openingDate);
        if (period is null)
            blockers.Add($"The book has no accounting period that covers {openingDate:yyyy-MM-dd}. Create it first.");
        else if (period.Status != "Open")
            blockers.Add($"The accounting period {period.Label} is {period.Status.ToLowerInvariant()}. An opening needs an open period.");
        var earlier = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, EffectiveTo: asOf)
        {
            FinancialAccountIds = [account.AccountId.ToString("D")]
        }, ct).ConfigureAwait(false);
        if (earlier.Count > 0)
            blockers.Add($"The book already has {earlier.Count} {(earlier.Count == 1 ? "journal" : "journals")} for this account up to {asOf:yyyy-MM-dd}, so an opening would count them twice.");
        if (!Same(account.BaseCurrency, book.BaseCurrency))
            blockers.Add($"The account is kept in {account.BaseCurrency} and the book in {book.BaseCurrency}.");
        if (draft.Lots.Count > PostgresLedgerJournalStore.MaximumOpeningLots)
            blockers.Add($"The account has more than {PostgresLedgerJournalStore.MaximumOpeningLots} lots, the most one opening can post.");
        blockers.AddRange(snapshot is null ? [] : draft.Blockers);
        if (blockers.Count == 0 && draft.Cash == 0m && draft.Lots.Count == 0)
            blockers.Add("The statement shows no cash and no holdings, so there is nothing to open.");

        var statementBy = snapshot?.Batch.LoadedBy;
        var selfAttested = Same(actor, statementBy) || Same(actor, stage?.StagedBy);
        // The journal can record self-attestation or separate users, never an unknown preparer.
        if (!selfAttested && ((snapshot is not null && string.IsNullOrWhiteSpace(statementBy))
            || (stage is not null && string.IsNullOrWhiteSpace(stage.StagedBy))))
            blockers.Add("The statement or lot file has no recorded preparer. Verify the original records before posting.");
        var ready = blockers.Count == 0;
        var review = new LedgerAccountOpeningReviewDto(ready ? LedgerAccountOpeningStatus.Ready : LedgerAccountOpeningStatus.Blocked, openingDate,
            draft.Cash is { } cash ? AccountOpeningReview.Text(cash) : null, AccountOpeningReview.Text(draft.SecuritiesCost),
            draft.Cash is { } held ? AccountOpeningReview.Text(held + draft.SecuritiesCost) : null, draft.Positions,
            [.. draft.Lots.Select(static lot => new LedgerAccountOpeningLotDto(lot.Symbol, lot.LotId, lot.AcquiredDate, lot.HoldingPeriodStart,
                AccountOpeningReview.Text(lot.Part.Quantity), AccountOpeningReview.Text(lot.Part.Cost)))],
            blockers, draft.Notes, selfAttested, PreviewAttestation(ready, selfAttested, actor),
            ready ? Token(book, account, period!, snapshot!, balance!, stage, draft) : null);
        view = view with { Review = review };
        if (!ready)
            return new(view, null);

        if (journals is ILedgerBookIdentityHistory history)
            book = LedgerBookPolicyRevisionRules.InForceBook(book,
                await history.ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId, ct).ConfigureAwait(false), openingDate);
        var authority = snapshot!.Batch.Authority!;
        var scope = new AccountOpeningScope(book, period!, account.AccountId, account.EntityId, asOf, actor, selfAttested, _time.GetUtcNow().ToUniversalTime(),
            new(authority.SourceEvidenceId, $"evidence://statement-imports/{Uri.EscapeDataString(balance!.ExternalReference!)}", Hash(authority.SourceContentSha256),
                snapshot.Batch.CustodianName, $"Statement of {asOf:yyyy-MM-dd}"),
            stage is null ? null : new($"lot-file:{stage.StageId}", $"evidence://lot-files/{Uri.EscapeDataString(stage.StageId)}", Hash(stage.SourceContentHash),
                stage.SourceSystem, $"Lot file {stage.SourceFileName}"));
        return new(view, new(scope, draft));
    }

    // A review can precede any posting, and even the accepted statement can still be missing.
    // Reserve the journal's actual attestation for the posted view.
    private static string PreviewAttestation(bool ready, bool selfAttested, string actor)
    {
        if (!ready)
            return "No posting attestation is available while this review is blocked.";
        if (selfAttested)
            return "If you post, this opening will be self-attested because you prepared the statement or lot file. Not independently reviewed.";
        if (string.IsNullOrWhiteSpace(actor))
            return "This preview cannot confirm whether the preparer and the person posting are different.";
        return "If you post, Meridian will record you as a different user from the listed preparers. This alone does not establish independent review.";
    }

    /// <summary>Looks up every identifier once. An identifier with no single holder on the date stays unknown.</summary>
    private async Task<Func<string?, string?, Guid?, SecurityDetailDto?>> SecuritiesAsync(
        IReadOnlyList<CustodianPositionLineDto> lines, LotExchangeStage? stage, DateOnly asOf, CancellationToken ct)
    {
        var observed = lines.Where(static line => line.SecurityId is null && line.Quantity != 0m).Select(line => (Kind(line.IdentifierType), (string?)line.Identifier, asOf))
            .Concat((stage?.AcceptedLots ?? []).Select(lot => (Kind(lot.InstrumentIdType), lot.InstrumentId, asOf)));
        var identities = await ExchangeIdentityResolver.ResolveAsync(resolver, ExchangeIdentityBasis.SecurityMasterAsOfOrCurrent, observed, ct).ConfigureAwait(false);
        var known = new Dictionary<Guid, SecurityDetailDto?>();
        foreach (var id in identities.Lines.Select(static line => line.SecurityId).Concat(lines.Select(static line => line.SecurityId)).OfType<Guid>().Distinct())
            known[id] = await securities.GetByIdAsync(id, ct).ConfigureAwait(false);
        return (type, identifier, securityId) => (securityId ?? identities.SecurityId(Kind(type), identifier, asOf)) is { } id
            ? known.GetValueOrDefault(id) : null;
    }

    // Statements call an exchange ticker a symbol.
    private static string? Kind(string? type) => Same(type, "Symbol") ? nameof(SecurityIdentifierKind.Ticker) : type;

    private static LedgerAccountOpeningReviewDto View(PostedAccountOpening posted)
    {
        var cost = posted.Lots.Sum(static lot => lot.Cost);
        return new(LedgerAccountOpeningStatus.Posted, posted.StatementDate.AddDays(1), AccountOpeningReview.Text(posted.Cash), AccountOpeningReview.Text(cost),
            AccountOpeningReview.Text(posted.Cash + cost),
            [.. posted.Lots.GroupBy(static lot => (lot.SecurityId, lot.Symbol)).Select(static group =>
            {
                var quantity = AccountOpeningReview.Text(group.Sum(static lot => lot.Quantity));
                // The posting passed the original match check. No statement is read again here.
                return new LedgerAccountOpeningPositionDto(group.Key.Symbol, null, null, quantity,
                    AccountOpeningReview.Text(group.Sum(static lot => lot.Cost)), group.Count(), true);
            })],
            [.. posted.Lots.Select(static lot => new LedgerAccountOpeningLotDto(lot.Symbol, lot.LotId, lot.AcquiredDate, lot.HoldingPeriodStart,
                AccountOpeningReview.Text(lot.Quantity), AccountOpeningReview.Text(lot.Cost)) { JournalEntryId = lot.JournalEntryId })],
            [], [], posted.SelfAttested, posted.SelfAttested ? SelfAttestation : SeparateUsers, null,
            new(posted.JournalEntryId, posted.PeriodId, posted.PostedAt, posted.PostedBy, posted.Journals));
    }

    private static string Token(LedgerBookRecord book, AccountSummaryDto account, LedgerAccountingPeriod period, CustodianHoldingSnapshotDto snapshot,
        AccountBalanceSnapshotDto balance, LotExchangeStage? stage, AccountOpeningDraft draft)
        => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            book.LedgerBookId,
            account.AccountId,
            period.PeriodId,
            period.Version,
            snapshot.Batch.BatchId,
            balance.SnapshotId,
            stage?.StageHash,
            draft.Cash,
            Lots = draft.Lots.Select(static lot => new { lot.Security.SecurityId, SecurityVersion = lot.Security.Version, lot.LotId, lot.AcquiredDate, lot.HoldingPeriodStart, lot.Part })
        }));

    internal static string Hash(string value)
        => (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value).ToLowerInvariant();

    private static bool Same(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed record OpeningPlan(AccountOpeningScope Scope, AccountOpeningDraft Draft);

    private sealed record OpeningReading(LedgerAccountOpeningDto View, OpeningPlan? Plan);
}
