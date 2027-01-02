using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.AccountOpening;

/// <summary>A retained source document of an opening.</summary>
internal sealed record AccountOpeningDocument(string EvidenceId, string Uri, string Sha256, string System, string Description);

/// <summary>Everything the journals of one opening share.</summary>
internal sealed record AccountOpeningScope(
    LedgerBookRecord Book, LedgerAccountingPeriod Period, Guid AccountId, Guid? EntityId, DateOnly StatementDate,
    string Actor, bool SelfAttested, DateTimeOffset PostedAt, AccountOpeningDocument Statement, AccountOpeningDocument? LotFile)
{
    public DateOnly OpeningDate => StatementDate.AddDays(1);
    public string Account => AccountId.ToString("D");
    public Guid Identity(string part) => IdentityOf(Book.LedgerBookId, AccountId, part);

    public static Guid IdentityOf(Guid bookId, Guid accountId, string part)
        => new(Sha256Digest.ComputeBytesUtf8($"account-opening/{bookId:D}/{accountId:D}/{part}").AsSpan(0, 16));
}

/// <summary>Turns a reviewed opening into its cash journal and one acquisition per lot.</summary>
internal static class AccountOpeningCommandBuilder
{
    private const string OpeningPart = "opening";

    /// <summary>Identity of the one journal that marks an account as opened in a book.</summary>
    public static Guid OpeningJournalId(Guid bookId, Guid accountId)
        => AccountOpeningScope.IdentityOf(bookId, accountId, $"{OpeningPart}/journal");

    /// <summary>The book position an opening creates when the book holds none for the security yet.</summary>
    public static (InstrumentRoleDto Role, BookPositionDto Position) NewPosition(AccountOpeningScope scope, Guid securityId, string originType = "AccountOpening")
    {
        var positionId = scope.Identity($"position/{securityId:D}");
        var eventId = scope.Identity($"position/{securityId:D}/origin");
        var evidence = Evidence(scope.Actor, scope.PostedAt, scope.LotFile!, AssetAccountingEvidenceSubjects.Event, eventId, scope.OpeningDate);
        var origin = new EconomicEventReferenceDto(eventId, originType, 1, scope.OpeningDate, scope.PostedAt,
            evidence.SourceSystem, evidence.SourceReference)
        {
            SecurityId = securityId,
            BookPositionId = positionId,
            RetainedEvidence = [evidence],
            EvidenceLinks = [evidence.EvidenceUri]
        };
        var role = new InstrumentRoleDto(scope.Identity($"role/{securityId:D}"), securityId, scope.Book.FundProfileId,
            scope.Book.FundStructureNodeKind.ToString(), InstrumentRoleKinds.Holder, InstrumentAccountingSides.Debit,
            InstrumentEconomicSides.Asset, scope.OpeningDate, OriginEvent: origin, EvidenceLinks: [evidence.EvidenceUri])
        {
            RetainedEvidence = [evidence]
        };
        return (role, new BookPositionDto(positionId, securityId, role.RoleId, BookContext(scope.Book), BookPositionSides.Long,
            "Active", scope.OpeningDate, PrimaryAccountId: scope.Account, OriginEvent: origin, EvidenceLinks: [evidence.EvidenceUri])
        {
            RetainedEvidence = [evidence]
        });
    }

    public static LedgerAccountOpeningCommand Build(AccountOpeningScope scope, decimal cash, IReadOnlyList<AccountOpeningLot> lots,
        IReadOnlyDictionary<Guid, BookPositionDto> positions)
    {
        var cashJournal = cash == 0m ? null : Journal(scope, OpeningPart, $"Opening cash from the statement of {scope.StatementDate:yyyy-MM-dd}",
            LedgerAccounts.CashFor(scope.Account), cash, isOpening: true, lot: null, position: null);
        // An account without cash is marked as opened by its first lot.
        return new(cashJournal, [.. lots.Select((lot, index) => Acquisition(scope, lot, positions[lot.Security.SecurityId],
            cashJournal is null && index == 0 ? OpeningPart : $"lot/{index}", cashJournal is null && index == 0))]);
    }

    private static AtomicTaxLotJournalCommand Acquisition(AccountOpeningScope scope, AccountOpeningLot lot, BookPositionDto position,
        string part, bool isOpening)
    {
        var account = LedgerAccounts.Securities(LedgerSecurityKey.Resolved(lot.Security.SecurityId, lot.Symbol), scope.Account);
        var journal = Journal(scope, part, $"Opening lot of {lot.Symbol} acquired {lot.AcquiredDate:yyyy-MM-dd}",
            account, lot.Part.Cost, isOpening, lot, position);
        var recordId = scope.Identity($"{part}/lot");
        var batchId = scope.Identity($"{part}/batch");
        var evidence = Evidence(scope.Actor, scope.PostedAt, scope.LotFile!, "OpenLotAcquisition", recordId, lot.AcquiredDate);
        var currency = scope.Book.BaseCurrency;
        var record = new LedgerTaxLotRecord(recordId, scope.Book.LedgerBookId, account, lot.LotId, lot.AcquiredDate,
            lot.Part.Quantity, lot.Part.Quantity, lot.Part.UnitCost, currency, scope.PostedAt, scope.PostedAt,
            SourceJournalEntryId: journal.Entry.JournalEntryId, EvidenceRef: evidence.EvidenceId, Version: 1,
            OriginatingMutationBatchId: batchId, LastMutationBatchId: batchId, SecurityId: lot.Security.SecurityId,
            BookPositionId: position.PositionId,
            Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, currency, currency, 1m,
                lot.Part.Cost, lot.Part.Cost, lot.HoldingPeriodStart, null, [evidence]));
        return AtomicTaxLotJournalCommand.Create(batchId, scope.Book.LedgerBookId, journal, journal.SourceEventId!.Value,
            journal.Entry.Metadata.IdempotencyKey!, scope.Period.Version, AtomicTaxLotMutationKind.Acquisition, [evidence],
            acquisitionLot: record, referenceVersions: new AtomicLotReferenceVersions(lot.Security.Version, position.Version));
    }

    private static LedgerJournalEntryWrite Journal(AccountOpeningScope scope, string part, string description, LedgerAccount debit,
        decimal amount, bool isOpening, AccountOpeningLot? lot, BookPositionDto? position)
    {
        var id = scope.Identity($"{part}/journal");
        var sourceId = scope.Identity($"{part}/source");
        var commandId = scope.Identity($"{part}/command");
        var key = isOpening ? LedgerAccountOpeningMetadata.OpeningKey(scope.Book.LedgerBookId, scope.AccountId)
            : $"account-opening:{scope.Book.LedgerBookId:D}:{scope.AccountId:D}:{part}";
        var at = AccountOpeningReview.OpeningInstant(scope.StatementDate);
        var currency = scope.Book.BaseCurrency;
        var dimensions = new LedgerLineDimensionSet(FundId: scope.Book.FundProfileId, EntityId: scope.EntityId?.ToString("D"),
            InstrumentId: lot?.Security.SecurityId, BookId: scope.Book.LedgerBookId.ToString("D"), AccountId: scope.Account)
        {
            PositionId = position?.PositionId
        };
        LedgerEntry Line(string side, LedgerAccount account, decimal debitAmount, decimal creditAmount)
            => new(scope.Identity($"{part}/{side}"), id, at, account, debitAmount, creditAmount, description, dimensions,
                new LedgerEntryCurrency(currency, currency, debitAmount, creditAmount, 1m));

        var tags = new Dictionary<string, string>
        {
            [LedgerAccountOpeningMetadata.StatementDateTag] = Date(scope.StatementDate),
            [LedgerAccountOpeningMetadata.AttestationTag] = scope.SelfAttested
                ? LedgerAccountOpeningMetadata.SelfAttested : LedgerAccountOpeningMetadata.SeparateUsers
        };
        if (lot is not null)
        {
            var security = lot.Security;
            tags[LedgerAccountOpeningMetadata.LotIdTag] = lot.LotId;
            tags[LedgerAccountOpeningMetadata.QuantityTag] = AccountOpeningReview.Text(lot.Part.Quantity);
            tags[LedgerAccountOpeningMetadata.AcquiredDateTag] = Date(lot.AcquiredDate);
            tags[LedgerAccountOpeningMetadata.HoldingPeriodStartTag] = Date(lot.HoldingPeriodStart);
            tags["securityMasterProvenance"] = $"security-master:{security.SecurityId:N};server-resolved:true;status:{security.Status};version:{security.Version}";
            tags["securityMasterLineage"] = $"{lot.Symbol}:{security.SecurityId:N}:ledger-map:account-opening:{lot.Symbol}:{security.SecurityId:N}:book-position:{position!.PositionId:N}:version:{position.Version}:sm-approval:security-master-active:{security.SecurityId:N}:security-status:{security.Status}";
        }

        AccountOpeningDocument[] documents = lot is null || scope.LotFile is null ? [scope.Statement] : [scope.Statement, scope.LotFile];
        var metadata = new JournalEntryMetadata(ActivityType: LedgerAccountOpeningMetadata.ActivityType, Symbol: lot?.Symbol,
            SecurityId: lot?.Security.SecurityId, LedgerBook: scope.Book.LedgerBookId.ToString("D"), FinancialAccountId: scope.Account,
            EffectiveDate: scope.OpeningDate, IdempotencyKey: key, Tags: tags,
            EvidenceReferences: [.. documents.Select(document => new JournalEvidenceReference(document.EvidenceId, document.Uri, "Source",
                document.System, scope.PostedAt, scope.Actor, SubjectId: scope.Account, ContentHash: document.Sha256,
                Description: document.Description, EffectiveDate: scope.StatementDate))]);
        var entry = new JournalEntry(id, at, description,
            [Line("debit", debit, amount, 0m), Line("credit", LedgerAccounts.CapitalAccountFor(scope.Account), 0m, amount)], metadata);
        // Not marked as approved: nobody but the person who posts it has to have looked at it.
        var command = new AccountingPostingCommandDto(commandId, scope.Book.LedgerBookId, scope.Period.PeriodId, scope.OpeningDate, at, key,
            SourceEventId: sourceId, ExpectedVersion: scope.Period.Version, SourceEventType: LedgerAccountOpeningMetadata.RuleId,
            ApprovalState: AccountingPostingApprovalStateDto.NotRequired,
            OperatorRationale: scope.SelfAttested ? AccountOpeningService.SelfAttestation : AccountOpeningService.SeparateUsers,
            Evidence: [.. documents.Select(document => new AccountingPostingEvidenceReferenceDto(document.EvidenceId, document.Uri,
                AccountingPostingEvidenceKindDto.Source, document.System, scope.PostedAt, scope.Actor, ContentHash: document.Sha256))],
            LedgerBookId: scope.Book.LedgerBookId)
        {
            Actor = scope.Actor,
            BookPositionId = position?.PositionId,
            BookContext = BookContext(scope.Book) with { PeriodId = scope.Period.PeriodId }
        };
        return new LedgerJournalEntryWrite(entry, scope.Book.LedgerBookId, scope.Period.PeriodId, commandId, null,
            scope.Book.AccountingBasis, scope.Book.AccountingPolicyId, scope.Book.AccountingPolicyVersion,
            LedgerAccountOpeningMetadata.RuleId, LedgerAccountOpeningMetadata.RuleVersion, sourceId,
            PostingCommand: command, LedgerBookId: scope.Book.LedgerBookId);
    }

    internal static RetainedEvidenceIdentityDto Evidence(string actor, DateTimeOffset postedAt, AccountOpeningDocument document,
        string subjectType, Guid subjectId, DateOnly effectiveDate)
        => new($"{document.EvidenceId}:{subjectId:N}", document.Uri, document.Sha256, document.System, document.EvidenceId,
            RetainedEvidenceIdentityValidator.AcceptedReviewStatus, actor, postedAt, effectiveDate, 1,
            postedAt, actor, subjectType, subjectId.ToString("D"));

    internal static AccountingBookContextDto BookContext(LedgerBookRecord book)
        => new(book.LedgerBookId, book.FundProfileId, book.FundStructureNodeId, book.FundStructureNodeKind, book.DisplayName,
            book.BaseCurrency, book.AccountingBasis, book.AccountingPolicyId, book.AccountingPolicyVersion);

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
