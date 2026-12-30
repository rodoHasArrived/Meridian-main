using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Contracts;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    [Theory]
    [InlineData("E", "Next quarter", "3750")]
    [InlineData("F", "Policy overlay", "-18")]
    [InlineData("G", "Scheduled interest", "6000")]
    [InlineData("H", "Uncalled", "580")]
    [InlineData("K", "Additional calls", "50")]
    public async Task ScopedOwners_RequireAcceptanceAndNeverDispatchCommands(string family, string label, string expected)
    {
        var account = Guid.NewGuid();
        var entity = Guid.NewGuid();
        var security = Guid.NewGuid();
        var property = Guid.NewGuid();
        var scope = Scope with { Entity = entity.ToString(), Account = account.ToString(), Family = family };
        var grant = new ReviewGrant("operator", scope, family == "H" ? "contract" : security.ToString(), "office",
            [new("vault", "doc", Date, Known.AddHours(1))]);
        var vault = Substitute.For<IEvidenceArtifactStore>();
        var fundId = Guid.NewGuid();
        var access = Substitute.For<IReconciliationApiService>();
        var holdings = Substitute.For<IFundAccountStore>();
        var lending = Substitute.For<IDirectLendingService>();
        var capital = Substitute.For<IPrivateCapitalLifecycleSource>();
        var db = await ReviewAuditDatabase.CreateAsync();
        access.GetAuthorizedFundAccountAsync(account, new ReconciliationBreakQueueScope(scope.Tenant, scope.Company),
            Arg.Any<CancellationToken>()).Returns(new ReconciliationFundAccountAuthorization(account, fundId.ToString()));
        var summary = new AccountSummaryDto(account, default, entity, fundId,
            null, null, "A", "A", "USD", null, true, Known.AddYears(-1), null, null, null, null, null);
        holdings.GetAccountAsync(account, Arg.Any<CancellationToken>()).Returns(summary);
        var batch = Guid.NewGuid();
        var statement = new CustodianStatementBatchDto(batch, account, Date, "custodian", "verified", 1,
            Known, "source", new(1, "statement", new string('a', 64)), new string('b', 64));
        var bond = new BondHoldingEconomicsDto(1000, 1000, 1, 1, BondHoldingQuoteBasis.PercentOfCurrentFace,
            95, false, 0, InvoiceBasis: BondHoldingInvoiceBasis.Nominal);
        var line = new CustodianPositionLineDto(Guid.NewGuid(), batch, account, Date, "A", "ticker",
            family == "F" ? 100 : 10000, 950, "USD", null, null, false, SecurityId: security, Bond: family == "F" ? bond : null);
        holdings.GetCustodianSnapshotAsync(account, Date, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(new CustodianHoldingSnapshotDto(statement, [line]));

        var commitment = new CapitalCommitmentDto("contract", scope.Entity, "vehicle", "strategy", "USD",
            1000, 420, 630, 0, 500, 2020, "source", "statement", Date, Date.AddDays(-1), "Complete",
            "Matched", null, null, SnapshotId: "snap", SourceRevision: 1, RecordedAtUtc: Known, SourceContentSha256: new string('c', 64));
        capital.ReadAsync("office", Arg.Is<IReadOnlySet<string>>(s => s.SetEquals(new[] { scope.Entity })),
            Date, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), null).Returns(new PrivateCapitalLifecycleRead([commitment], [], []));
        var originated = Loan.FirstDue.AddMonths(-1);
        var terms = new DirectLendingTermsDto(originated, Loan.FirstDue.AddMonths(59), Loan.Original, CurrencyCode.USD,
            RateTypeKind.Fixed, .06m, null, null, null, null, DayCountBasis.Thirty360, PaymentFrequency.Monthly,
            AmortizationType.CustomSchedule, null, null, true, null, 12);
        LoanEventLineageDto Event(int version, string type, object payload) => new(Guid.NewGuid(), version,
            type, 1, version == 4 ? Date : originated, Known, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), null, null, null, null, false);
        LoanEventLineageDto[] events =
        [
            Event(1, "loan.created", new { facilityName = "asset", borrower = new BorrowerInfoDto(Guid.NewGuid(), "firm", null), effectiveDate = originated, terms }),
            Event(2, "loan.activated", new { activationDate = originated }),
            Event(3, "loan.drawdown-booked", new { lotId = Guid.NewGuid(), amount = Loan.Original, tradeDate = originated, settleDate = originated }),
            Event(4, "loan.collateral-added", new CollateralDto(property, CollateralType.RealEstate, "property", 2000000, CurrencyCode.USD, Date))
        ];
        lending.GetHistoryAsync(security, Arg.Any<CancellationToken>()).Returns(events);
        lending.GetCashTransactionsAsync(security, Arg.Any<CancellationToken>()).Returns(Array.Empty<CashTransactionDto>());
        lending.GetPaymentAllocationsAsync(security, Arg.Any<CancellationToken>()).Returns(Array.Empty<PaymentAllocationDto>());

        var store = holdings;
        if (db != null)
        {
            if (family is "F" or "K" or "E")
                store = await db.SeedHoldingAsync(summary, statement, line);
            if (family == "G")
            {
                await db.SeedAsync("events", JsonSerializer.SerializeToUtf8Bytes(events));
                async Task<IReadOnlyList<LoanEventLineageDto>> History(CancellationToken token) =>
                    JsonSerializer.Deserialize<LoanEventLineageDto[]>(await db.ReadAsync("events", token))!;
                lending.GetHistoryAsync(security, Arg.Any<CancellationToken>()).Returns(call => History(call.Arg<CancellationToken>()));
            }
            if (family == "H")
            {
                await db.SeedAsync("commitment", JsonSerializer.SerializeToUtf8Bytes(commitment));
                async Task<PrivateCapitalLifecycleRead> ReadCapital(CancellationToken token) =>
                    new([JsonSerializer.Deserialize<CapitalCommitmentDto>(await db.ReadAsync("commitment", token))!], [], []);
                capital.ReadAsync("office", Arg.Is<IReadOnlySet<string>>(s => s.SetEquals(new[] { scope.Entity })),
                    Date, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), null).Returns(call => ReadCapital(call.Arg<CancellationToken>()));
            }
        }
        var orders = Substitute.For<Meridian.Execution.Sdk.IOrderManager>();
        var reservations = Substitute.For<Meridian.Execution.Sdk.IRiskReservation>();
        var journals = Substitute.For<Meridian.Storage.Ledger.ILedgerJournalStore>();
        var drafts = Substitute.For<Meridian.FinancialOperations.Ledger.IAccountingJournalDraftService>();
        var outbox = Substitute.For<Meridian.Storage.SecurityMaster.ISecurityMasterChangeOutbox>();
        var provider = Substitute.For<Meridian.Application.ProviderRouting.IConnectionBrokerageSync>();
        void Register(IServiceCollection collection) => collection.AddSingleton(access).AddSingleton(vault).AddSingleton(store)
            .AddSingleton(lending).AddSingleton(capital).AddSingleton(orders).AddSingleton(reservations)
            .AddSingleton(journals).AddSingleton(drafts).AddSingleton(outbox).AddSingleton(provider);
        var collection = new ServiceCollection();
        Register(collection);
        using var services = collection.BuildServiceProvider();
        var reader = new ReviewReader([grant], new MeridianReviewSource(services));
        (await reader.ReadAsync("other", scope, Date, Known, default)).Should().BeNull();
        var cancelled = () => reader.ReadAsync("operator", scope, Date, Known, new CancellationToken(true));
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        foreach (var service in new object[] { access, vault, holdings, lending, capital })
            service.ReceivedCalls().Should().BeEmpty();

        var prior = await reader.ReadAsync("operator", scope, Date, Known, default);
        prior!.Lines.Should().Contain(x => x.Value == "Missing reviewed terms");
        prior.Lines.Should().NotContain(x => x.Label == label);
        vault.ReceivedCalls().Should().BeEmpty();
        object facts = family switch
        {
            "F" => Lot with { Term = 2, Redemption = 976.40m, RemainingCleanMark = null, ApprovedCleanOpening = null, RecordedCost = null, RecordedFair = null },
            "G" => Loan with { Property = property.ToString() },
            "H" => Fund() with { Investor = scope.Entity, Notices = [], Movements = [] },
            "K" => Pool() with { Owner = scope.Entity, Custody = scope.Account, Deliverable = null },
            _ => Series
        };
        var snapshot = Snapshot(facts, family) with { Scope = scope };
        object evidence = family switch
        {
            "E" => new PreferredHistory([Dated("purchase", new ShareTrade(Date, 10000))], [], [], []),
            "F" => new BookHistory([Dated("election", new BookElection("effective", "overlay", 960,
                Date.AddYears(-1), snapshot.Policy, scope.Population, 965, 950), Date.AddYears(-1))], [], []),
            "G" => new LoanHistory([], [Dated("tax", new EscrowExpense("tax", 0))]),
            "H" => CapitalEvidence(scope.Entity),
            _ => new CustodyHistory([Dated("lien", new DeliveryClaim(Pledge, null)), Dated("option", new DeliveryClaim(Cover, null))],
                [Dated("contract", new CoverTerms(100, true))])
        };
        var window = new HistoryWindow(Date, JsonSerializer.SerializeToElement(evidence));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ReviewedTerms(prior.OwnerVersion!, snapshot, window));
        var hash = Sha256Digest.Compute(bytes);
        var accepted = new EvidenceDocumentReviewStateDto(EvidenceDocumentReviewStatusDto.Accepted, "reviewer", Known.AddHours(1));
        var doc = new EvidenceDocumentDto("doc", "terms.json", default, hash, Known, "internal", null,
            scope.Tenant, scope.Company, default, [], accepted, []);
        var identity = new EvidenceVaultIdentityDto("vault", "review", "asset", "", "", Known, hash, 1, "document")
        {
            Scope = scope.Company,
            TenantId = scope.Tenant,
            Documents = [doc]
        };
        vault.TryGetVaultIdentityAsync("vault", scope.Tenant, scope.Company, Arg.Any<CancellationToken>()).Returns(identity);
        if (db != null)
            await db.SeedAsync("evidence", bytes);
        var before = db == null ? null : await db.CensusAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = false;
        var corrupt = false;
        async Task<EvidenceManifestFile?> Open(CancellationToken token)
        {
            if (delayed)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            var content = db == null ? bytes.ToArray() : await db.ReadAsync("evidence", token);
            if (corrupt)
                content[0] ^= 1;
            return new EvidenceManifestFile(new MemoryStream(content), "application/json", "terms.json", Known);
        }
        vault.TryOpenDocumentContentAsync("vault", "doc", scope.Tenant, scope.Company, Arg.Any<CancellationToken>())
            .Returns(call => Open(call.Arg<CancellationToken>()));
        var result = await reader.ReadAsync("operator", scope, Date, Known.AddHours(1), default);
        result!.Lines.Should().Contain(x => x.Label == label && x.Value == expected);
        result.DocumentId.Should().Be("doc");
        result.Snapshot.Facts.GetProperty("Revisions").GetArrayLength().Should().BePositive();
        await Meridian.Tests.Ui.WorkstationEndpointsTests.VerifyScopedReviewAsync(grant, Register, label, expected,
            value => delayed = value, started.Task);
        corrupt = true;
        var disputed = await reader.ReadAsync("operator", scope, Date, Known.AddHours(1), default);
        disputed!.Lines.Should().NotContain(x => x.Label == label);
        if (db != null)
            (await db.CensusAsync()).Should().Be(before);
        foreach (var command in new object[] { orders, reservations, journals, drafts, outbox, provider })
            command.ReceivedCalls().Should().BeEmpty();
        var allowed = new[] { "GetAuthorizedFundAccountAsync", "GetAccountAsync", "GetCustodianSnapshotAsync", "GetHistoryAsync",
            "GetCashTransactionsAsync", "GetPaymentAllocationsAsync", "ReadAsync", "TryGetVaultIdentityAsync", "TryOpenDocumentContentAsync" };
        foreach (var service in new object[] { access, vault, holdings, lending, capital })
            service.ReceivedCalls().Select(x => x.GetMethodInfo().Name).Except(allowed).Should().BeEmpty();
    }
}
