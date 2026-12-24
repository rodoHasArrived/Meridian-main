using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.TestSupport;

/// <summary>
/// June month-end for an approved intercompany loan profile between a lender and a borrower book, with another
/// agreement's rows in the same books. Shared by the confirmation service and endpoint tests; synthetic only.
/// </summary>
internal sealed class IntercompanyBalanceConfirmationFixture : IDisposable
{
    public const string Tenant = "tenant-a";
    public const string Company = "company-a";
    public static readonly Guid Lender = Guid.Parse("a1111111-1111-1111-1111-111111111111");
    public static readonly Guid Borrower = Guid.Parse("b1111111-1111-1111-1111-111111111111");
    public static readonly Guid LenderBook = Guid.Parse("a2222222-2222-2222-2222-222222222222");
    public static readonly Guid BorrowerBook = Guid.Parse("b2222222-2222-2222-2222-222222222222");
    public static readonly Guid Profile = Guid.Parse("c1111111-1111-1111-1111-111111111111");
    public static readonly Guid OtherProfile = Guid.Parse("c9999999-9999-9999-9999-999999999999");
    public static readonly DateOnly MonthEnd = new(2026, 6, 30);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-confirmation-" + Guid.NewGuid().ToString("N"));

    private IntercompanyBalanceConfirmationFixture() { }

    public IntercompanyBalanceConfirmationService Service { get; private set; } = null!;
    public Schedule Balances { get; } = new();
    public Dictionary<string, FundProfileOwnership> Owners { get; } = new(StringComparer.Ordinal)
    {
        ["lender-fund"] = new("lender-fund", Tenant, Company),
        ["borrower-fund"] = new("borrower-fund", Tenant, Company)
    };
    public ILedgerJournalStore Journals { get; } = Substitute.For<ILedgerJournalStore>();
    public IFundProfileTenancyRegistry Registry { get; } = Substitute.For<IFundProfileTenancyRegistry>();

    /// <summary>The retained confirmation history the service writes to.</summary>
    public IIntercompanyBalanceConfirmationStore ConfirmationStore { get; private set; } = null!;

    /// <summary>The settlement store the confirmation summary reads, when one was composed (ADR-039).</summary>
    public IIntercompanySettlementStore? Settlements { get; private set; }

    public static async Task<IntercompanyBalanceConfirmationFixture> CreateAsync(bool approveOtherProfile = false, bool withSettlements = false)
    {
        var fixture = new IntercompanyBalanceConfirmationFixture();
        await fixture.InitializeAsync(approveOtherProfile, withSettlements);
        return fixture;
    }

    private async Task InitializeAsync(bool approveOtherProfile, bool withSettlements)
    {
        var start = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var resolved = IntercompanyArrangementTestData.Create(Profile, Guid.NewGuid(), IntercompanyAccountingTemplateKindDto.Loan, Lender, Borrower, "USD",
            [new(Lender, LenderBook, "a-recv", "a-pay"), new(Borrower, BorrowerBook, "b-recv", "b-pay")], Guid.NewGuid(), start);
        var arrangements = new InMemoryIntercompanyAccountingArrangementStore();
        await ApproveAsync(resolved.Arrangement);
        if (approveOtherProfile)
            await ApproveAsync(resolved.Arrangement with { ArrangementId = OtherProfile, RevisionId = Guid.NewGuid() });
        async Task ApproveAsync(IntercompanyAccountingArrangementDto approved)
        {
            var draft = approved with { Version = 1, Status = IntercompanyAccountingArrangementStatusDto.Draft, ApprovedBy = null, ApprovedAt = null };
            await arrangements.AppendAsync(Tenant, 0, new(Guid.NewGuid(), new string('a', 64), IntercompanyAccountingArrangementActionDto.Create, "preparer", start, null, draft));
            await arrangements.AppendAsync(Tenant, 1, new(Guid.NewGuid(), new string('b', 64), IntercompanyAccountingArrangementActionDto.Submit, "preparer", start, null,
                draft with { Version = 2, Status = IntercompanyAccountingArrangementStatusDto.Submitted }));
            await arrangements.AppendAsync(Tenant, 2, new(Guid.NewGuid(), new string('c', 64), IntercompanyAccountingArrangementActionDto.Approve, "reviewer", start, null, approved));
        }
        Registry.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var fund = callInfo.ArgAt<string>(0); return Owners.GetValueOrDefault(fund); });
        Journals.GetLedgerBookAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var book = callInfo.ArgAt<Guid>(0);
                return book == LenderBook
                ? new LedgerBookRecord(LenderBook, "lender-fund", Lender, FundStructureNodeKindDto.Entity, "Lender", "USD", start, start)
                : book == BorrowerBook ? new LedgerBookRecord(BorrowerBook, "borrower-fund", Borrower, FundStructureNodeKindDto.Entity, "Borrower", "USD", start, start) : null;
            });
        ConfirmationStore = new FileIntercompanyBalanceConfirmationStore(Path.Combine(_directory, "confirmations.json"), new Accessor());
        Settlements = withSettlements ? new FileIntercompanySettlementStore(Path.Combine(_directory, "settlements"), new Accessor()) : null;
        Service = new IntercompanyBalanceConfirmationService(ConfirmationStore, Balances,
            IntercompanyArrangementTestData.Service(arrangements, resolved), arrangements, Journals, Registry, settlements: Settlements);
    }

    public static IntercompanyBalanceConfirmationActionRequest Confirm(IntercompanyBalanceConfirmationDto current, IntercompanyBalanceConfirmationPartyDto party)
        => new(Guid.NewGuid(), IntercompanyBalanceConfirmationActionDto.Confirm, party, current.Version, current.BalanceDigest, null);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private sealed class Accessor : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => Tenant;
    }

    /// <summary>Posted due-to/due-from per book, including an unrelated agreement's row in each book.</summary>
    public sealed class Schedule : IIntercompanyBalanceScheduleSource
    {
        public decimal Lender { get; set; } = 1_000_000m;
        public decimal Borrower { get; set; } = -1_000_000m;
        public bool Available { get; set; } = true;
        /// <summary>The currency the borrower's book is kept in for the other agreement.</summary>
        public string OtherFunctionalCurrency { get; set; } = "USD";
        /// <summary>Journals posted to the shared profile's intercompany account beside its opening one, by book.</summary>
        public List<(Guid Book, Guid Journal)> Posted { get; } = [];
        public List<(string? Company, Guid? Book)> Reads { get; } = [];

        public Task<IntercompanyBalanceScheduleDto> GetAsync(string? tenantId, string? companyId, string? fundProfileId, Guid? ledgerBookId, DateOnly asOf, CancellationToken ct = default)
        {
            Reads.Add((companyId, ledgerBookId));
            var lender = ledgerBookId == LenderBook;
            var (entity, counterparty, amount) = lender ? (IntercompanyBalanceConfirmationFixture.Lender, IntercompanyBalanceConfirmationFixture.Borrower, Lender)
                : (IntercompanyBalanceConfirmationFixture.Borrower, IntercompanyBalanceConfirmationFixture.Lender, Borrower);
            IntercompanyBalanceScheduleRowDto Row(Guid profile, decimal value) => new(ledgerBookId!.Value, entity, counterparty, profile, Guid.NewGuid(), "Loan",
                "node", lender ? IntercompanyAccountRoleDto.Receivable : IntercompanyAccountRoleDto.Payable, "USD",
                profile == OtherProfile && !lender ? OtherFunctionalCurrency : "USD", value, value, true,
                [Journal(ledgerBookId!.Value, profile, value), .. Posted.Where(item => profile == Profile && item.Book == ledgerBookId).Select(item => item.Journal)], []);
            return Task.FromResult(new IntercompanyBalanceScheduleDto(tenantId!, companyId, null, ledgerBookId, asOf, Available,
                Available ? [Row(Profile, amount), Row(OtherProfile, lender ? 250m : -250m)] : [], [], $"hash-{amount}"));
        }

        // The same posted journal is reported for the same book, profile and amount; a new posting is a new journal.
        private static Guid Journal(Guid book, Guid profile, decimal amount)
            => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{book:D}|{profile:D}|{amount}"))[..16]);

        public Task<IntercompanyBalanceScheduleDto> GetForCloseAsync(string? tenant, string? company, string? fund, Guid? book, string? periodId, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
