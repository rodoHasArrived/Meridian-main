using System.Text.Json;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Declared synthetic USD bullet bond; expected amounts are worked in the scenario tests.</summary>
internal sealed partial class AssetBondValuationFixture : IDisposable
{
    public static readonly Guid SecurityId = Guid.Parse("60000000-0000-0000-0000-000000000001");
    public static readonly Guid PositionId = Guid.Parse("60000000-0000-0000-0000-000000000002");
    public static readonly Guid BookId = Guid.Parse("60000000-0000-0000-0000-000000000003");
    public static readonly Guid PeriodId = Guid.Parse("60000000-0000-0000-0000-000000000004");
    public static readonly Guid StateId = Guid.Parse("60000000-0000-0000-0000-000000000005");
    public static readonly Guid PriceReceiptId = Guid.Parse("60000000-0000-0000-0000-000000000006");
    public const string AccountId = "60000000-0000-0000-0000-000000000007";
    public const string FundId = "synthetic-bond-owner";
    public const string Symbol = "SYNTH-BULLET";

    public IInstrumentPositionProjectionStore Positions { get; } = Substitute.For<IInstrumentPositionProjectionStore>();
    public ISecurityMasterQueryService Securities { get; } = Substitute.For<ISecurityMasterQueryService>();
    public ISecurityMasterPricingService Pricing { get; } = Substitute.For<ISecurityMasterPricingService>();
    public ILedgerJournalStore Ledger { get; } = Substitute.For<ILedgerJournalStore, IBondCouponRecognitionStore>();
    public DateOnly Date { get; }
    public DateTimeOffset AsOf { get; }
    public LedgerBookDto Book { get; }
    public string PrincipalLedgerName { get; }
    public string AccruedLedgerName { get; }
    public LedgerAccountingPeriod Period { get; }
    public AssetPositionMarketValuationRequest Request { get; set; }
    public SecurityDetailDto Security { get; set; }
    public SecurityPriceGoldenCopyDto? Selection { get; set; }
    public InstrumentPositionProjectionSnapshot Snapshot { get; set; }
    public List<LedgerJournalEntryRecord> Journals { get; } = [];

    public AssetBondValuationFixture(DateOnly? date = null, string currency = "USD",
        string principalLedgerName = LedgerAccounts.SecuritiesAccountName,
        string accruedLedgerName = LedgerAccounts.AccruedInterestReceivableAccountName)
    {
        PrincipalLedgerName = principalLedgerName;
        AccruedLedgerName = accruedLedgerName;
        Date = date ?? new DateOnly(2026, 4, 1);
        AsOf = new DateTimeOffset(Date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var effective = new DateOnly(2025, 1, 1);
        Security = new(SecurityId, "Bond", SecurityStatusDto.Active, "Synthetic six-percent bullet bond", currency,
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(Terms()), [], [], 7,
            new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), null);
        Book = new(BookId, FundId, Guid.Parse("60000000-0000-0000-0000-000000000007"),
            FundStructureNodeKindDto.Account, "Synthetic bond accounting book", currency, Security.EffectiveFrom, AsOf,
            AccountingBasis: AccountingBasisKindDto.Gaap, AccountingPolicyId: "synthetic-adopted-bond-income",
            AccountingPolicyVersion: "1");
        Period = new(PeriodId, BookId, 2026, 1, "Synthetic 2026", new(2026, 1, 1), new(2026, 12, 31),
            "Open", AsOf.AddDays(-100), null, 1);
        var role = new InstrumentRoleDto(Guid.Parse("60000000-0000-0000-0000-000000000008"), SecurityId,
            FundId, "Account", InstrumentRoleKinds.Holder, InstrumentAccountingSides.Debit,
            InstrumentEconomicSides.Asset, effective);
        var state = new PositionEconomicStateDto(StateId, PositionId, Date, currency, 3,
            Quantity: 7m, OriginalFaceAmount: 1_000_000m, CurrentFaceAmount: 1_000_000m,
            CarryingAmount: 970_000m, SettlementDate: new(2026, 1, 1));
        var position = new BookPositionDto(PositionId, SecurityId, role.RoleId,
            new(BookId, FundId, Book.FundStructureNodeId, Book.FundStructureNodeKind,
                Book.DisplayName, currency, Book.AccountingBasis, Book.AccountingPolicyId, Book.AccountingPolicyVersion,
                Dimensions: new(FundId: FundId)),
            BookPositionSides.Long, "Active", effective, Version: 4, PrimaryAccountId: "Assets:Bonds", CurrentEconomicState: state);
        Snapshot = new(SecurityId, [role], [position], [state], []) { LedgerBookId = BookId, AsOfDate = Date };
        Request = new(SecurityId, PositionId, BookId, AccountId, Date, StateId, 3)
        { SettlementDate = Date, SelectionReceiptId = PriceReceiptId };
        Selection = new(SecurityId, 98m, SecurityPriceKind.MarketGoldenCopy, "synthetic-dealer",
            AsOf.AddHours(-4), false, 0, [], SecurityPriceUnit.PercentOfPar, AsOf, AsOf.AddDays(-30),
            AsOf.AddHours(1), PriceReceiptId,
            new(SecurityId, AccountId, [new(1, "synthetic-dealer", "Synthetic dealer", 1)], AsOf.AddDays(-30), "synthetic-policy-owner"))
        {
            Quotation = new(SecurityPriceBasis.Clean, SecurityQuotationConvention.Per100Face,
            SecurityQuoteStatus.Evaluated, Date, "Declared synthetic settlement")
        };
        Journals.Add(CreateJournal(1, PrincipalLedgerName, 970_000m, currency: currency, effectiveDate: new(2026, 1, 1)));
        Journals.Add(CreateJournal(2, AccruedLedgerName, 15_000m, currency: currency));

        Positions.GetAsOfAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(_ => Snapshot);
        Securities.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => Security);
        Securities.GetRecordedByIdAsOfAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Security);
        Pricing.GetGoldenCopyPriceAsOfAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(_ => Selection);
        Pricing.GetGoldenCopySelectionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => Selection);
        Ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<LedgerJournalEntryRecord>)Journals.Where(journal =>
                (call.Arg<LedgerJournalEntryQuery>().JournalEntryId is not { } id || journal.Entry.JournalEntryId == id)
                && (call.Arg<LedgerJournalEntryQuery>().EffectiveTo is not { } cutoff || journal.Entry.Metadata.EffectiveDate <= cutoff)).ToArray());
        Ledger.GetPeriodAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Period);
        Ledger.GetLedgerBookAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(BookRecord());
    }

    public AssetPositionMarketValuationService CreateService(ILedgerJournalStore? ledger = null,
        ISecurityMasterPricingService? pricing = null, IInstrumentPositionProjectionStore? positions = null,
        ISecurityMasterQueryService? securities = null)
        => new(positions ?? Positions, securities ?? Securities, [new QuotedPriceValuationModel(pricing ?? Pricing)],
            pricing ?? Pricing, ledger ?? Ledger, incomeEvidence: IncomeEvidence, accountingScope: AccountingScope);

    public async Task<AssetPositionMarketValuationDto> ValueAsync(CancellationToken ct = default)
    {
        await PrepareAccountingEvidenceAsync(ct);
        return await CreateService().ValueAsync(Request, Book, ct);
    }

    public LedgerBookRecord BookRecord() => new(Book.LedgerBookId, Book.FundProfileId,
        Book.FundStructureNodeId, Book.FundStructureNodeKind, Book.DisplayName, Book.BaseCurrency,
        Book.CreatedAt, Book.UpdatedAt, AccountingBasis: Book.AccountingBasis,
        AccountingPolicyId: Book.AccountingPolicyId, AccountingPolicyVersion: Book.AccountingPolicyVersion);

    public void ReplaceState(PositionEconomicStateDto state)
        => Snapshot = Snapshot with
        {
            PositionEconomicStates = [state],
            BookPositions = [Snapshot.BookPositions.Single() with { CurrentEconomicState = state }]
        };

    public LedgerJournalEntryRecord CreateJournal(int ordinal, string accountName, decimal signedAmount,
        Guid? securityId = null, Guid? positionId = null, string? accountId = null, string? currency = "USD",
        DateOnly? effectiveDate = null, Guid? accountSecurityId = null)
    {
        var journalId = Guid.Parse($"61000000-0000-0000-0000-{ordinal:000000000000}");
        var description = $"Synthetic bond balance observation {ordinal}";
        var recordedAt = effectiveDate is { } economicDate
            ? new DateTimeOffset(economicDate.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero)
            : AsOf.AddHours(-1);
        var security = securityId ?? SecurityId;
        var account = accountId ?? AccountId;
        var dimensions = new LedgerLineDimensionSet(FundId: FundId, InstrumentId: security,
            BookId: BookId.ToString("D"), AccountId: account, TaxLotId: "synthetic-bullet-lot")
        { PositionId = positionId ?? PositionId };
        var debit = signedAmount > 0m ? signedAmount : 0m;
        var credit = signedAmount < 0m ? -signedAmount : 0m;
        LedgerEntryCurrency? Currency(decimal dr, decimal cr) => currency is null ? null
            : new(currency, currency, dr, cr, 1m);
        var lines = new[]
        {
            new LedgerEntry(Guid.Parse($"62000000-0000-0000-0000-{ordinal:000000000000}"), journalId, recordedAt,
                new(accountName, LedgerAccountType.Asset, FinancialAccountId: account, SecurityId: accountSecurityId), debit, credit,
                description, dimensions, Currency(debit, credit)),
            new LedgerEntry(Guid.Parse($"63000000-0000-0000-0000-{ordinal:000000000000}"), journalId, recordedAt,
                new(accountName == AccruedLedgerName ? LedgerAccounts.CouponIncome.Name : "Cash",
                    accountName == AccruedLedgerName ? LedgerAccountType.Revenue : LedgerAccountType.Asset,
                    FinancialAccountId: account), credit, debit,
                description, dimensions, Currency(credit, debit))
        };
        var entry = new JournalEntry(journalId, recordedAt, description, lines,
            new(ActivityType: "synthetic-balance", SecurityId: security, FinancialAccountId: account,
                EffectiveDate: effectiveDate ?? Date, EvidenceReferences:
                [new($"synthetic-source-{ordinal}", $"evidence://synthetic/{ordinal}", "SyntheticBalance",
                    "synthetic-ledger", AsOf, "synthetic-accountant", ContentHash: new string('a', 64),
                    EffectiveDate: effectiveDate ?? Date)]));
        return new(entry, BookId, PeriodId, null, null, ordinal, recordedAt.AddMinutes(1),
            Book.AccountingBasis, Book.AccountingPolicyId, Book.AccountingPolicyVersion);
    }

    public static object Terms() => new
    {
        assetClassTermsVersion = 2,
        issueDate = "2025-01-01",
        maturity = "2028-01-01",
        couponType = "Fixed",
        couponRate = 6m,
        par = 100m,
        paymentFrequency = "SemiAnnual",
        dayCount = "30E/360",
        scheduleConventions = new
        {
            accrualAdjusted = false,
            businessDayConvention = "Unadjusted",
            couponRateUnit = "Percent",
            couponCashBasis = "DayCount"
        }
    };
}
