using System.Globalization;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.StatementTrades;

/// <summary>What the journals of one trade share: its book and period, who posts it and the statement that shows it.</summary>
internal sealed record StatementTradeScope(
    LedgerBookRecord Book, LedgerAccountingPeriod Period, Guid AccountId, Guid EntityId, DateOnly OpeningStatementDate,
    string Actor, bool SelfAttested, DateTimeOffset PostedAt, AccountOpeningDocument Document)
{
    public string Account => AccountId.ToString("D");

    /// <summary>Stable identity of one part of a trade, so that posting it twice is always recognized.</summary>
    public Guid Identity(AcceptedFinancialTransaction source, string part)
        => LedgerStatementTradeMetadata.Identity(Book.LedgerBookId, AccountId, source.EconomicId, part);

    /// <summary>The position the account opening would have created; a security bought later uses the same identity.</summary>
    public Guid NewPositionId(Guid securityId) => Position().Identity($"position/{securityId:D}");

    public AccountOpeningScope Position()
        => new(Book, Period, AccountId, EntityId, OpeningStatementDate, Actor, SelfAttested, PostedAt, Document, Document);
}

/// <summary>Turns a reviewed trade into the journals and lot changes the ledger posts together.</summary>
internal static class StatementTradeCommandBuilder
{
    public static LedgerTaxLotRecord Lot(StatementTradePosting posting, int index, Guid positionId)
    {
        var (scope, source, part) = (posting.Scope, posting.Source, posting.Purchase[index]);
        var date = source.Record.TradeDate;
        var id = scope.Identity(source, $"lot/{index}");
        var batchId = scope.Identity(source, Part(index, "batch"));
        var currency = scope.Book.BaseCurrency;
        var evidence = Evidence(scope, "OpenLotAcquisition", id, date);
        var name = $"{Date(date)} {scope.Identity(source, "lot").ToString("N")[..8]}";
        return new(id, scope.Book.LedgerBookId, posting.CarryingAccount, posting.Purchase.Count == 1 ? name : $"{name} part {index + 1}",
            date, part.Quantity, part.Quantity, part.UnitCost, currency, scope.PostedAt, scope.PostedAt,
            SourceJournalEntryId: scope.Identity(source, Part(index, "journal")), EvidenceRef: evidence.EvidenceId, Version: 1,
            OriginatingMutationBatchId: batchId, LastMutationBatchId: batchId, SecurityId: posting.Security.SecurityId, BookPositionId: positionId,
            Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, currency, currency, 1m, part.Cost, part.Cost, date, null, [evidence]));
    }

    /// <summary>One acquisition per lot. Each pays its own share of the cash.</summary>
    public static IReadOnlyList<AtomicTaxLotJournalCommand> Purchase(StatementTradePosting posting, BookPositionDto position)
        => [.. posting.Purchase.Select((part, index) =>
        {
            var lot = Lot(posting, index, position.PositionId);
            var cash = LedgerAccounts.CashFor(posting.Scope.Account);
            var journal = Journal(posting, position, index, part.Quantity, $"Bought {AccountOpeningReview.Text(part.Quantity)} {posting.Symbol}",
                [(posting.CarryingAccount, part.Cost, 0m), (cash, 0m, part.Cost)],
                new(SecurityTradePostingKind.OpenLong, part.Quantity, part.Cost));
            return Command(posting, position, index, journal, AtomicTaxLotMutationKind.Acquisition, lot.Acquisition!.Evidence, lot: lot);
        })];

    public static AtomicTaxLotJournalCommand Sale(StatementTradePosting posting, BookPositionDto position)
    {
        var (scope, cost, net) = (posting.Scope, posting.SaleCost, posting.Cash.Net);
        var gain = net - cost;
        var lines = new List<(LedgerAccount, decimal, decimal)> { (LedgerAccounts.CashFor(scope.Account), net, 0m), (posting.CarryingAccount, 0m, cost) };
        if (gain > 0m)
            lines.Add((LedgerAccounts.RealizedGainOrDefault(scope.Account), 0m, gain));
        if (gain < 0m)
            lines.Add((LedgerAccounts.RealizedLossOrDefault(scope.Account), -gain, 0m));
        var journal = Journal(posting, position, 0, posting.Quantity, $"Sold {AccountOpeningReview.Text(posting.Quantity)} {posting.Symbol}",
            lines, new(SecurityTradePostingKind.CloseLong, posting.Quantity, net, cost));
        var evidence = Evidence(scope, "StatementTrade", journal.Entry.JournalEntryId, posting.Source.Record.TradeDate);
        return Command(posting, position, 0, journal, AtomicTaxLotMutationKind.Disposal, [evidence], sale:
            [.. posting.Sale.Select((relief, ordinal) => new LedgerTaxLotDisposalSelection(relief.Lot.TaxLotRecordId, relief.Lot.LotId, relief.Lot.Version,
                relief.Lot.OpenQuantity, relief.Quantity, ordinal, evidence.EvidenceId, relief.Lot.UnitCost, relief.Cost))]);
    }

    /// <summary>The sale method the books keep for a security once it is first sold. It holds from the opening on.</summary>
    public static LedgerAccountTaxLotPolicyRecord NewPolicy(StatementTradeScope scope, LedgerAccount account, LedgerTaxLotReliefMethod method)
        => new(new Guid(Sha256Digest.ComputeBytesUtf8($"statement-trades/{scope.Book.LedgerBookId:D}/{scope.Account}/{account.SecurityId:D}/policy").AsSpan(0, 16)),
            scope.Book.LedgerBookId, account, method, $"statement-trades:{method.ToString().ToLowerInvariant()}", scope.OpeningStatementDate.AddDays(1),
            scope.PostedAt, scope.PostedAt, "Sale method chosen when the first sale from a statement was posted.");

    private static AtomicTaxLotJournalCommand Command(StatementTradePosting posting, BookPositionDto position, int index, LedgerJournalEntryWrite journal,
        AtomicTaxLotMutationKind kind, IReadOnlyList<RetainedEvidenceIdentityDto> evidence, LedgerTaxLotRecord? lot = null,
        IReadOnlyList<LedgerTaxLotDisposalSelection>? sale = null)
        => AtomicTaxLotJournalCommand.Create(posting.Scope.Identity(posting.Source, Part(index, "batch")), posting.Scope.Book.LedgerBookId, journal,
            journal.SourceEventId!.Value, journal.Entry.Metadata.IdempotencyKey!, posting.Scope.Period.Version, kind, evidence,
            acquisitionLot: lot, disposalSelections: sale, reliefMethod: sale is null ? null : posting.Policy!.ReliefMethod.ToString(),
            policyRevision: sale is null ? null : posting.Policy!.PolicyId,
            referenceVersions: new AtomicLotReferenceVersions(posting.Security.Version, position.Version));

    private static LedgerJournalEntryWrite Journal(StatementTradePosting posting, BookPositionDto position, int index, decimal quantity, string description,
        IReadOnlyList<(LedgerAccount Account, decimal Debit, decimal Credit)> amounts, SecurityTradePosting leg)
    {
        var (scope, source, security) = (posting.Scope, posting.Source, posting.Security);
        var (book, row, document) = (scope.Book, source.Record, scope.Document);
        var id = scope.Identity(source, Part(index, "journal"));
        var sourceId = scope.Identity(source, Part(index, "source"));
        var commandId = scope.Identity(source, Part(index, "command"));
        var key = $"statement-trade:{book.LedgerBookId:D}:{scope.AccountId:D}:{id:N}";
        // A statement gives a date, not a time.
        var at = new DateTimeOffset(row.TradeDate, TimeOnly.MinValue, TimeSpan.Zero);
        var currency = book.BaseCurrency;
        var dimensions = new LedgerLineDimensionSet(FundId: book.FundProfileId, EntityId: scope.EntityId.ToString("D"),
            InstrumentId: security.SecurityId, BookId: book.LedgerBookId.ToString("D"), AccountId: scope.Account)
        {
            PositionId = position.PositionId
        };
        var lines = amounts.Select((line, ordinal) => new LedgerEntry(scope.Identity(source, Part(index, $"line/{ordinal}")), id, at, line.Account,
            line.Debit, line.Credit, description, dimensions, new LedgerEntryCurrency(currency, currency, line.Debit, line.Credit, 1m))).ToArray();

        var tags = new Dictionary<string, string>
        {
            [LedgerStatementTradeMetadata.EventTag] = source.EconomicId,
            [LedgerStatementTradeMetadata.RevisionTag] = source.RevisionId,
            [LedgerStatementTradeMetadata.SideTag] = posting.IsBuy ? LedgerStatementTradeMetadata.Buy : LedgerStatementTradeMetadata.Sell,
            [LedgerStatementTradeMetadata.QuantityTag] = AccountOpeningReview.Text(quantity),
            [LedgerStatementTradeMetadata.PriceTag] = AccountOpeningReview.Text(row.Price),
            [LedgerStatementTradeMetadata.FeesTag] = AccountOpeningReview.Text(posting.Cash.Fees),
            [LedgerStatementTradeMetadata.AttestationTag] = scope.SelfAttested
                ? LedgerStatementTradeMetadata.SelfAttested : LedgerStatementTradeMetadata.SeparateUsers,
            ["securityMasterProvenance"] = $"security-master:{security.SecurityId:N};server-resolved:true;status:{security.Status};version:{security.Version}",
            ["securityMasterLineage"] = $"{posting.Symbol}:{security.SecurityId:N}:ledger-map:statement-trade:{posting.Symbol}:{security.SecurityId:N}:book-position:{position.PositionId:N}:version:{position.Version}:sm-approval:security-master-active:{security.SecurityId:N}:security-status:{security.Status}"
        };
        if (!string.IsNullOrWhiteSpace(row.ExternalTransactionId))
            tags["externalTransactionId"] = row.ExternalTransactionId.Trim();
        if (!string.IsNullOrWhiteSpace(row.OrderId))
            tags["source.orderId"] = row.OrderId.Trim();
        if (row.SettlementDate is { } settles)
            tags["settlementDate"] = Date(settles);

        var metadata = SecurityTradePositionEvidence.WithPostings(new JournalEntryMetadata(ActivityType: LedgerStatementTradeMetadata.ActivityType,
            Symbol: posting.Symbol, SecurityId: security.SecurityId, LedgerBook: book.LedgerBookId.ToString("D"), FinancialAccountId: scope.Account,
            EffectiveDate: row.TradeDate, IdempotencyKey: key, Tags: tags,
            EvidenceReferences: [new JournalEvidenceReference(document.EvidenceId, document.Uri, "Source", document.System, scope.PostedAt, scope.Actor,
                SubjectId: scope.Account, ContentHash: document.Sha256, Description: document.Description, EffectiveDate: row.TradeDate)]),
            [leg], SecurityLotUnitKind.Shares, 1m);
        var entry = LedgerCashFlowAttribution.WithClassifiedActivity(new JournalEntry(id, at, description, lines, metadata),
            LedgerCashFlowCategory.Investing, "Security trade");
        // Not marked as approved: nobody but the person who posts it has to have looked at it.
        var command = new AccountingPostingCommandDto(commandId, book.LedgerBookId, scope.Period.PeriodId, row.TradeDate, at, key,
            SourceEventId: sourceId, ExpectedVersion: scope.Period.Version, SourceEventType: LedgerStatementTradeMetadata.RuleId,
            ApprovalState: AccountingPostingApprovalStateDto.NotRequired,
            OperatorRationale: scope.SelfAttested ? StatementTradeService.SelfAttestation : StatementTradeService.SeparateUsers,
            Evidence: [new AccountingPostingEvidenceReferenceDto(document.EvidenceId, document.Uri, AccountingPostingEvidenceKindDto.Source,
                document.System, scope.PostedAt, scope.Actor, ContentHash: document.Sha256)],
            LedgerBookId: book.LedgerBookId)
        {
            Actor = scope.Actor,
            BookPositionId = position.PositionId,
            BookContext = AccountOpeningCommandBuilder.BookContext(book) with { PeriodId = scope.Period.PeriodId }
        };
        return new LedgerJournalEntryWrite(entry, book.LedgerBookId, scope.Period.PeriodId, commandId, null, book.AccountingBasis,
            book.AccountingPolicyId, book.AccountingPolicyVersion, LedgerStatementTradeMetadata.RuleId, LedgerStatementTradeMetadata.RuleVersion,
            sourceId, PostingCommand: command, LedgerBookId: book.LedgerBookId);
    }

    private static RetainedEvidenceIdentityDto Evidence(StatementTradeScope scope, string subjectType, Guid subjectId, DateOnly date)
        => AccountOpeningCommandBuilder.Evidence(scope.Actor, scope.PostedAt, scope.Document, subjectType, subjectId, date);

    private static string Part(int index, string part) => LedgerStatementTradeMetadata.Part(index, part);
    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
