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
        using var services = new ServiceCollection().AddSingleton(access).AddSingleton(vault).AddSingleton(holdings)
            .AddSingleton(lending).AddSingleton(capital).BuildServiceProvider();
        var reader = new ReviewReader([grant], new MeridianReviewSource(services));
        (await reader.ReadAsync("other", scope, Date, Known, default)).Should().BeNull();
        var cancelled = () => reader.ReadAsync("operator", scope, Date, Known, new CancellationToken(true));
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        foreach (var service in new object[] { access, vault, holdings, lending, capital })
            service.ReceivedCalls().Should().BeEmpty();

        access.GetAuthorizedFundAccountAsync(account, new ReconciliationBreakQueueScope(scope.Tenant, scope.Company),
            Arg.Any<CancellationToken>()).Returns(new ReconciliationFundAccountAuthorization(account, fundId.ToString()));
        holdings.GetAccountAsync(account, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(account, default, entity, fundId,
            null, null, "A", "A", "USD", null, true, Known.AddYears(-1), null, null, null, null, null));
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
        var terms = new DirectLendingTermsDto(Date, Loan.FirstDue.AddMonths(59), Loan.Original, CurrencyCode.USD,
            RateTypeKind.Fixed, .06m, null, null, null, null, DayCountBasis.Thirty360, PaymentFrequency.Monthly,
            AmortizationType.CustomSchedule, null, null, true, null, 12);
        LoanEventLineageDto Event(int version, string type, object payload) => new(Guid.NewGuid(), version,
            type, 1, Date, Known, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), null, null, null, null, false);
        LoanEventLineageDto[] events =
        [
            Event(1, "loan.created", new { facilityName = "asset", borrower = new BorrowerInfoDto(Guid.NewGuid(), "firm", null), effectiveDate = Date, terms }),
            Event(2, "loan.activated", new { activationDate = Date }),
            Event(3, "loan.drawdown-booked", new { lotId = Guid.NewGuid(), amount = Loan.Original, tradeDate = Date, settleDate = Date }),
            Event(4, "loan.collateral-added", new CollateralDto(property, CollateralType.RealEstate, "property", 2000000, CurrencyCode.USD, Date))
        ];
        lending.GetHistoryAsync(security, Arg.Any<CancellationToken>()).Returns(events);
        lending.GetCashTransactionsAsync(security, Arg.Any<CancellationToken>()).Returns(Array.Empty<CashTransactionDto>());
        lending.GetPaymentAllocationsAsync(security, Arg.Any<CancellationToken>()).Returns(Array.Empty<PaymentAllocationDto>());

        var prior = await reader.ReadAsync("operator", scope, Date, Known, default);
        prior!.Lines.Should().Contain(x => x.Value == "Missing reviewed terms");
        prior.Lines.Should().NotContain(x => x.Label == label);
        vault.ReceivedCalls().Should().BeEmpty();
        object facts = family switch
        {
            "F" => Lot with { RemainingCleanMark = null },
            "G" => Loan with { Property = property.ToString() },
            "H" => Fund(Payment(70)) with { Investor = scope.Entity },
            "K" => Pool(Pledge, Cover) with { Owner = scope.Entity, Custody = scope.Account },
            _ => Series
        };
        var snapshot = Snapshot(facts, family) with { Scope = scope };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ReviewedTerms(prior.OwnerVersion!, snapshot));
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
        vault.TryOpenDocumentContentAsync("vault", "doc", scope.Tenant, scope.Company, Arg.Any<CancellationToken>())
            .Returns(_ => new EvidenceManifestFile(new MemoryStream(bytes), "application/json", "terms.json", Known));
        var result = await reader.ReadAsync("operator", scope, Date, Known.AddHours(1), default);
        result!.Lines.Should().Contain(x => x.Label == label && x.Value == expected);
        result.DocumentId.Should().Be("doc");
        await Meridian.Tests.Ui.WorkstationEndpointsTests.VerifyScopedReviewAsync(grant,
            collection => collection.AddSingleton(access).AddSingleton(vault).AddSingleton(holdings).AddSingleton(lending).AddSingleton(capital),
            label, expected);
        bytes[0] ^= 1;
        var disputed = await reader.ReadAsync("operator", scope, Date, Known.AddHours(1), default);
        disputed!.Lines.Should().NotContain(x => x.Label == label);
        var allowed = new[] { "GetAuthorizedFundAccountAsync", "GetAccountAsync", "GetCustodianSnapshotAsync", "GetHistoryAsync",
            "GetCashTransactionsAsync", "GetPaymentAllocationsAsync", "ReadAsync", "TryGetVaultIdentityAsync", "TryOpenDocumentContentAsync" };
        foreach (var service in new object[] { access, vault, holdings, lending, capital })
            service.ReceivedCalls().Select(x => x.GetMethodInfo().Name).Except(allowed).Should().BeEmpty();
    }
}
