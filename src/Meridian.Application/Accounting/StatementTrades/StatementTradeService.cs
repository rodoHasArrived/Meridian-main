using System.Text.Json;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.StatementTrades;

/// <summary>The trades cannot post as they stand, or they changed after they were reviewed.</summary>
public sealed class StatementTradeReviewException(string message) : InvalidOperationException(message);

/// <summary>
/// Brings the purchases and sales of accepted statements into a ledger book with their tax lots. A
/// trade that a broker order already posted is matched, and one that cannot be posted exactly is named.
/// Trades post one at a time in date order, so an interruption leaves whole trades only.
/// </summary>
public sealed class StatementTradeService(
    ILedgerJournalStore journals,
    ILedgerPurchaseSetStore purchases,
    IAtomicTaxLotJournalStore sales,
    IClassificationPopulationSource statements,
    ICanonicalStatementStore imports,
    IAccountQueryService accounts,
    ISecurityMasterQueryService securities,
    ISecurityResolver resolver,
    IInstrumentPositionProjectionStore positions,
    TimeProvider? timeProvider = null)
{
    internal const string SelfAttestation =
        "Self-attested: the person who imported the statement also posts its trades, or the importer is not known. Not independently reviewed.";
    internal const string SeparateUsers = "Posted by a different user from the one who imported the statement.";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly PostedAccountOpeningReader _openings = new(journals);

    /// <summary>
    /// Returns null when the book, or the chosen account or period, does not exist in this scope. Without
    /// a chosen period it reads the earliest open one.
    /// </summary>
    public async Task<LedgerStatementTradesDto?> ReviewAsync(Guid ledgerBookId, Guid? accountId, Guid? periodId, OpenLotReliefMethod? saleMethod,
        string tenantId, string companyId, string actor, CancellationToken ct = default)
        => (await ReadAsync(ledgerBookId, accountId, periodId, saleMethod, tenantId, companyId, actor, ct).ConfigureAwait(false))?.View;

    /// <summary>Posts exactly the trades that were reviewed as ready. Posted trades are never posted again.</summary>
    public async Task<LedgerStatementTradesDto?> PostAsync(Guid ledgerBookId, PostLedgerStatementTradesRequest request,
        string tenantId, string companyId, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var reading = await ReadAsync(ledgerBookId, request.AccountId, request.PeriodId, request.SaleMethod, tenantId, companyId, actor, ct).ConfigureAwait(false);
        if (reading is not { View: { Review: { } review } view })
            return null;
        if (review.Status == LedgerStatementTradesStatus.Complete)
            return view;
        if (review.Status == LedgerStatementTradesStatus.Blocked)
            throw new StatementTradeReviewException(string.Join(" ", review.Blockers.DefaultIfEmpty("No trade can post yet. Resolve the reasons listed first.")));
        if (!string.Equals(review.ReviewToken, request.ReviewToken, StringComparison.Ordinal))
            throw new StatementTradeReviewException("The trades, lots, security records or period changed after this review. Review the trades again before posting.");

        var posted = 0;
        try
        {
            foreach (var posting in reading.Postings)
            {
                await PostAsync(posting, ct).ConfigureAwait(false);
                posted++;
            }
        }
        catch (Exception ex) when (ex is LedgerValidationException or StatementTradeReviewException && posted > 0)
        {
            throw new StatementTradeReviewException($"{posted} of {reading.Postings.Count} trades posted, and then one could not: {ex.Message} Review the rest again.");
        }

        return await ReviewAsync(ledgerBookId, request.AccountId, request.PeriodId, request.SaleMethod, tenantId, companyId, actor, ct).ConfigureAwait(false);
    }

    private async Task PostAsync(StatementTradePosting posting, CancellationToken ct)
    {
        var (scope, security) = (posting.Scope, posting.Security.SecurityId);
        var position = await AccountBookPosition.FindOrCreateAsync(positions, scope.Position(), security,
            scope.SelfAttested ? SelfAttestation : SeparateUsers, "StatementTrade", ct).ConfigureAwait(false);
        if (posting.IsBuy)
        {
            await purchases.PostPurchaseAsync(StatementTradeCommandBuilder.Purchase(posting, position), ct).ConfigureAwait(false);
            return;
        }

        // The review worked out later lots in memory. Post against the lots as the ledger holds them now.
        var policy = posting.Policy!;
        var date = posting.Source.Record.TradeDate;
        var retained = await journals.ListTaxLotPoliciesAsync(scope.Book.LedgerBookId, ct).ConfigureAwait(false);
        if (StatementTradePlanner.EffectivePolicy(retained, posting.CarryingAccount, date) is { } effective)
            policy = effective.ReliefMethod == policy.ReliefMethod ? effective : throw Changed(posting);
        else
            await journals.SaveTaxLotPolicyAsync(policy, ct).ConfigureAwait(false);
        var lots = await LotsAsync(scope.Book.LedgerBookId, posting.CarryingAccount, security, ct).ConfigureAwait(false);
        var relief = StatementTradePlanner.Relieve(lots, date, posting.Quantity, policy.ReliefMethod);
        if (relief is null || !relief.Select(Facts).SequenceEqual(posting.Sale.Select(Facts)) || relief.Any(part => part.Lot.BookPositionId != position.PositionId))
            throw Changed(posting);
        await sales.AppendAssetPostingAsync(StatementTradeCommandBuilder.Sale(posting with { Sale = relief, Policy = policy }, position), ct).ConfigureAwait(false);

        static (Guid, long, decimal, decimal) Facts(StatementTradeRelief part) => (part.Lot.TaxLotRecordId, part.Lot.Version, part.Quantity, part.Cost);
        static StatementTradeReviewException Changed(StatementTradePosting posting)
            => new($"The lots of {posting.Symbol} changed after this review. Review the trades again before posting.");
    }

    private async Task<Reading?> ReadAsync(Guid bookId, Guid? accountId, Guid? periodId, OpenLotReliefMethod? saleMethod,
        string tenantId, string companyId, string actor, CancellationToken ct)
    {
        if (await journals.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false) is not { } book)
            return null;
        var owned = (await accounts.ListAccountsAsync(null, true, null, ct).ConfigureAwait(false))
            .Where(account => account.AccountType != AccountTypeDto.Bank && AccountOpeningService.Owns(book, account))
            .OrderBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        var view = new LedgerStatementTradesDto(book.LedgerBookId, book.DisplayName, book.BaseCurrency,
            [.. owned.Select(static account => new LedgerAccountOpeningAccountDto(account.AccountId, account.DisplayName, account.Institution))],
            null, [], null, null);
        if (accountId is null)
            return new(view, []);
        if (owned.FirstOrDefault(candidate => candidate.AccountId == accountId) is not { } account)
            return null;

        view = view with { AccountId = account.AccountId };
        var method = Supported(saleMethod);
        if (await _openings.ReadAsync(bookId, account.AccountId, ct).ConfigureAwait(false) is not { } opening)
            return Stopped(view, method, "This account has no opening in the book yet. Post it under Opening balances first, because sales need the lots it starts with.");
        if (account.EntityId is not { } entityId || entityId == Guid.Empty)
            return Stopped(view, method, "The account names no legal entity. Set one on the account first.");

        var periods = (await journals.ListPeriodsAsync(bookId, ct: ct).ConfigureAwait(false))
            .Where(period => period.EndDate > opening.StatementDate).OrderBy(static period => period.StartDate).ToArray();
        view = view with
        {
            Periods = [.. periods.Select(static period => new LedgerStatementTradesPeriodDto(period.PeriodId, period.Label, period.StartDate, period.EndDate, IsOpen(period)))]
        };
        if (periodId is { } chosen && periods.All(period => period.PeriodId != chosen))
            return null;
        if ((periods.FirstOrDefault(period => periodId is { } wanted ? period.PeriodId == wanted : IsOpen(period)) ?? periods.LastOrDefault()) is not { } selected)
            return Stopped(view, method, "The book has no accounting period after the account's opening. Create one first.");
        view = view with { PeriodId = selected.PeriodId };
        return await PlanAsync(view, book, account, entityId, opening, periods, selected, method, tenantId, companyId, actor, ct).ConfigureAwait(false);
    }

    private async Task<Reading> PlanAsync(LedgerStatementTradesDto view, LedgerBookRecord book, AccountSummaryDto account, Guid entityId,
        PostedAccountOpening opening, IReadOnlyList<LedgerAccountingPeriod> periods, LedgerAccountingPeriod period, LedgerTaxLotReliefMethod chosenMethod,
        string tenantId, string companyId, string actor, CancellationToken ct)
    {
        var accountKey = account.AccountId.ToString("D");
        var subject = new ClassificationSubject(tenantId, companyId, book.FundProfileId, book.LedgerBookId, account.AccountId, entityId);
        var retained = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId) { FinancialAccountIds = [accountKey] }, ct).ConfigureAwait(false);
        var population = await statements.LoadAsync(subject, period.PeriodId, ct).ConfigureAwait(false);
        var trades = await StatementTradeLedger.ReadAsync(population, retained, journals, ct).ConfigureAwait(false);

        var blockers = new List<string>();
        var notes = new List<string>();
        if (!IsOpen(period))
            blockers.Add($"The accounting period {period.Label} is {period.Status.ToLowerInvariant()}. Trades need an open period.");
        blockers.AddRange(population.CoverageIssues);
        blockers.AddRange(trades.Where(static t => t.NeedsReview).Select(static t => t.Reason!).Distinct());
        // A trade in an earlier month changes the lots that later sales take.
        foreach (var earlier in periods.Where(other => other.StartDate < period.StartDate && IsOpen(other)))
        {
            var before = await statements.LoadAsync(subject, earlier.PeriodId, ct).ConfigureAwait(false);
            if (before.CoverageIssues.Count == 0 &&
                (await StatementTradeLedger.ReadAsync(before, retained, journals, ct).ConfigureAwait(false))
                    .All(static trade => !trade.NeedsReview && trade.State is not (StatementTradeState.Open or StatementTradeState.Held)))
                continue;
            blockers.Add($"{earlier.Label} still has trades to post or resolve. Finish it first, because its trades change which lots are sold later.");
            break;
        }

        if (population.UnenrolledFiles > 0)
            notes.Add($"{population.UnenrolledFiles} accepted {(population.UnenrolledFiles == 1 ? "statement is" : "statements are")} not included yet. Include earlier statements in Statement accounting first, or trades may be missing here.");

        var policies = (await journals.ListTaxLotPoliciesAsync(book.LedgerBookId, ct).ConfigureAwait(false))
            .Where(policy => string.Equals(policy.Account.FinancialAccountId, accountKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        var fixedMethod = policies.OrderByDescending(static policy => policy.EffectiveDate).ThenByDescending(static policy => policy.UpdatedAt).FirstOrDefault()?.ReliefMethod;
        var method = fixedMethod ?? chosenMethod;
        var known = await SecuritiesAsync(trades, ct).ConfigureAwait(false);
        var scopes = await ScopesAsync(book, account.AccountId, entityId, opening.StatementDate, period, trades, actor, ct).ConfigureAwait(false);
        var lots = new Dictionary<Guid, IReadOnlyList<LedgerTaxLotRecord>>();
        var actions = new Dictionary<Guid, IReadOnlyList<CorporateActionDto>>();
        foreach (var trade in trades.Where(static trade => trade.State is StatementTradeState.Open))
        {
            if (known(trade.Source) is not { } security || lots.ContainsKey(security.SecurityId))
                continue;
            var carrying = StatementTradePlanner.CarryingAccount(security.SecurityId, AccountOpeningReview.Symbol(security, trade.Source.Record.Symbol), accountKey);
            lots[security.SecurityId] = await LotsAsync(book.LedgerBookId, carrying, security.SecurityId, ct).ConfigureAwait(false);
            actions[security.SecurityId] = await securities.GetEffectiveCorporateActionsAsync(security.SecurityId, _time.GetUtcNow(), ct).ConfigureAwait(false);
        }

        var plan = StatementTradePlanner.Read(trades, new(book.BaseCurrency, opening.StatementDate, accountKey, source => scopes[source.EconomicId], known,
            retained, lots, actions, policies, method));
        if (plan.DividedPurchases > 0)
            notes.Add($"{plan.DividedPurchases} {(plan.DividedPurchases == 1 ? "purchase has a cost" : "purchases have costs")} that cannot be written as one exact cost per share. "
                + "Each is kept as two or three lots with the same date; the total quantity and cost are the statement's.");
        var postings = blockers.Count == 0 ? plan.Postings : [];
        var selfAttested = postings.Any(static posting => posting.Scope.SelfAttested);
        var status = postings.Count > 0 ? LedgerStatementTradesStatus.Ready
            : blockers.Count > 0 || plan.Trades.Any(static trade => trade.Status is LedgerStatementTradeStatus.Blocked or LedgerStatementTradeStatus.Ready)
                ? LedgerStatementTradesStatus.Blocked : LedgerStatementTradesStatus.Complete;
        return new(view with
        {
            Review = new(status, method.ToReliefMethod(), fixedMethod is not null, plan.Trades, blockers, notes, selfAttested,
                selfAttested ? SelfAttestation : SeparateUsers, postings.Count > 0 ? Token(period, method, postings) : null)
        }, postings);
    }

    private async Task<IReadOnlyList<LedgerTaxLotRecord>> LotsAsync(Guid bookId, LedgerAccount carrying, Guid securityId, CancellationToken ct)
        => [.. (await journals.ListOpenTaxLotsAsync(bookId, carrying, ct).ConfigureAwait(false)).Where(lot => lot.SecurityId == securityId)];

    /// <summary>Looks up every identifier once, on the trade date. One with no single holder stays unknown.</summary>
    private async Task<Func<AcceptedFinancialTransaction, SecurityDetailDto?>> SecuritiesAsync(IReadOnlyList<StatementTrade> trades, CancellationToken ct)
    {
        const string ticker = nameof(SecurityIdentifierKind.Ticker);
        var rows = trades.Select(static trade => trade.Source.Record).ToArray();
        var identities = await ExchangeIdentityResolver.ResolveAsync(resolver, ExchangeIdentityBasis.SecurityMasterAsOfOrCurrent,
            rows.Where(static row => row.SecurityId is null && !string.IsNullOrWhiteSpace(row.Symbol)).Select(static row => ((string?)ticker, (string?)row.Symbol.Trim(), row.TradeDate)), ct).ConfigureAwait(false);
        var known = new Dictionary<Guid, SecurityDetailDto?>();
        foreach (var id in identities.Lines.Select(static line => line.SecurityId).Concat(rows.Select(static row => row.SecurityId)).OfType<Guid>().Distinct())
            known[id] = await securities.GetByIdAsync(id, ct).ConfigureAwait(false);
        return source => (source.Record.SecurityId ?? identities.SecurityId(ticker, source.Record.Symbol.Trim(), source.Record.TradeDate)) is { } id
            ? known.GetValueOrDefault(id) : null;
    }

    private async Task<IReadOnlyDictionary<string, StatementTradeScope>> ScopesAsync(LedgerBookRecord book, Guid accountId, Guid entityId, DateOnly openingDate,
        LedgerAccountingPeriod period, IReadOnlyList<StatementTrade> trades, string actor, CancellationToken ct)
    {
        var at = _time.GetUtcNow().ToUniversalTime();
        var history = journals is ILedgerBookIdentityHistory identity
            ? await identity.ListLedgerBookIdentityRevisionsAsync(book.LedgerBookId, ct).ConfigureAwait(false) : null;
        var retained = new Dictionary<string, CanonicalStatementImport?>(StringComparer.Ordinal);
        var scopes = new Dictionary<string, StatementTradeScope>(StringComparer.Ordinal);
        foreach (var source in trades.Select(static trade => trade.Source))
        {
            if (!retained.TryGetValue(source.RunId, out var import))
                retained[source.RunId] = import = (await imports.GetImportAsync(source.RunId, ct).ConfigureAwait(false))?.Import;
            var document = import is null
                ? new AccountOpeningDocument($"statement-activity:{source.RunId}", $"evidence://statement-activity/{Uri.EscapeDataString(source.RunId)}/{Uri.EscapeDataString(source.EconomicId)}",
                    Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(source.Record)), source.Institution, "Accepted statement activity")
                : new($"statement-import:{import.ImportId}", $"evidence://statement-imports/{Uri.EscapeDataString(import.ImportId)}",
                    AccountOpeningService.Hash(import.SourceFileHash), source.Institution, $"Statement up to {import.StatementPeriodEnd:yyyy-MM-dd}");
            var importedBy = import?.ImportedBy;
            // An unknown importer could be the person posting, so it is never called independent.
            var selfAttested = string.IsNullOrWhiteSpace(importedBy) || importedBy == "system"
                || string.Equals(importedBy.Trim(), actor.Trim(), StringComparison.OrdinalIgnoreCase);
            scopes[source.EconomicId] = new(history is null ? book : LedgerBookPolicyRevisionRules.InForceBook(book, history, source.Record.TradeDate),
                period, accountId, entityId, openingDate, actor, selfAttested, at, document);
        }

        return scopes;
    }

    private static string Token(LedgerAccountingPeriod period, LedgerTaxLotReliefMethod method, IReadOnlyList<StatementTradePosting> postings)
        => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            postings[0].Scope.Book.LedgerBookId,
            postings[0].Scope.AccountId,
            period.PeriodId,
            period.Version,
            Method = method.ToString(),
            Trades = postings.Select(static posting => new
            {
                posting.Source.EconomicId,
                posting.Source.RevisionId,
                posting.Security.SecurityId,
                SecurityVersion = posting.Security.Version,
                posting.Cash,
                posting.Purchase,
                Sale = posting.Sale.Select(static part => new { part.Lot.TaxLotRecordId, part.Lot.Version, part.Quantity, part.Cost }),
                Policy = posting.Policy?.PolicyId
            })
        }));

    private static LedgerTaxLotReliefMethod Supported(OpenLotReliefMethod? method) => method switch
    {
        null or OpenLotReliefMethod.Fifo => LedgerTaxLotReliefMethod.Fifo,
        OpenLotReliefMethod.Lifo => LedgerTaxLotReliefMethod.Lifo,
        OpenLotReliefMethod.Hifo => LedgerTaxLotReliefMethod.Hifo,
        _ => throw new StatementTradeReviewException("Statement trades can sell first in first out, last in first out, or highest cost first.")
    };

    private static Reading Stopped(LedgerStatementTradesDto view, LedgerTaxLotReliefMethod method, string blocker)
        => new(view with { Review = new(LedgerStatementTradesStatus.Blocked, method.ToReliefMethod(), false, [], [blocker], [], false, SeparateUsers, null) }, []);

    private static bool IsOpen(LedgerAccountingPeriod period) => period.Status == "Open";

    private sealed record Reading(LedgerStatementTradesDto View, IReadOnlyList<StatementTradePosting> Postings);
}
