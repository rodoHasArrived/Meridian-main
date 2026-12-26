using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;
using Meridian.FinancialOperations.Reconciliation.Connectors.Camt;
using Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed class StatementPublicationPlanTests : IDisposable
{
    private readonly string _root = StatementConnectorTestData.CreateTempRoot("statement-plan");

    [Theory]
    [InlineData("bai2-sample.bai", "0975312468", "USD", 2, "12345.67", "2500", "154.33")]
    [InlineData("camt053-sample.xml", "DE89370400440532013000", "EUR", 2, "12345.67", "2500", "154.33")]
    [InlineData("ofx-102-bank.ofx", "FUND-A-CASH", "USD", 3, "31248.95", "50000", "18751.05")]
    public async Task StructuredStatement_ClosingObservationNeverBecomesMovement(string file, string external,
        string currency, int movementCount, string close, string inflow, string outflow)
    {
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        IStatementConnector connector = Path.GetExtension(file) switch
        {
            ".bai" => new Bai2StatementConnector(),
            ".xml" => new Camt053StatementConnector(),
            _ => new OfxStatementConnector(catalog)
        };
        var source = new StatementSourceDocument(file, StatementConnectorTestData.ReadFixture(file), ExternalAccountId: external);
        var parse = await connector.ParseAsync(source);
        parse.HasErrors.Should().BeFalse();
        var scope = new StatementAccountScope("tenant", "company", Guid.NewGuid(), Guid.NewGuid(), currency, new string('1', 64));
        var request = new StatementImportCommitRequest(source, connector.Descriptor.ConnectorId, "custodian", "Bank",
            scope.AccountId.ToString("D"), external, new(2026, 5, 1), new(2026, 6, 30), null, "operator");
        var plan = StatementPublicationPlanBuilder.Create(scope, request, parse, new Dictionary<int, string>(), []);
        var movements = plan.Rows.Where(r => r.Line is not null).ToArray();
        movements.Length.Should().Be(movementCount);
        plan.Counts.Accepted.Should().Be(movementCount + 1);
        plan.Counts.Balanced.Should().BeTrue();
        plan.ClosingBalance.Should().Be(decimal.Parse(close, System.Globalization.CultureInfo.InvariantCulture));
        plan.Inflows.Should().Be(decimal.Parse(inflow, System.Globalization.CultureInfo.InvariantCulture));
        plan.Outflows.Should().Be(decimal.Parse(outflow, System.Globalization.CultureInfo.InvariantCulture));
        movements[^1].Line!.ClosingBalance.Should().Be(plan.ClosingBalance);
        movements.Take(movements.Length - 1).Should().OnlyContain(r => r.Line!.ClosingBalance == null);
        plan.Rows.Single(r => r.Outcome == StatementSourceOutcome.Balance).Line.Should().BeNull();
        var replay = StatementPublicationPlanBuilder.Create(scope, request with { ImportedBy = "other" }, parse,
            new Dictionary<int, string>(), []);
        replay.CommandKey.Should().Be(plan.CommandKey);
    }

    [Fact]
    public async Task AvailableBaiBalance_IsNotIndependentBookedEvidence()
    {
        const string external = "0975312468";
        var data = Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture("bai2-sample.bai"))
            .Replace(",015,", ",045,", StringComparison.Ordinal);
        var source = new StatementSourceDocument("available.bai", Encoding.UTF8.GetBytes(data), ExternalAccountId: external);
        var parse = await new Bai2StatementConnector().ParseAsync(source);
        var scope = new StatementAccountScope("tenant", "company", Guid.NewGuid(), Guid.NewGuid(), "USD", new string('1', 64));
        var request = new StatementImportCommitRequest(source, "bai2", "custodian", "Bank", scope.AccountId.ToString("D"),
            external, new(2026, 5, 1), new(2026, 5, 31), null, "operator");
        var plan = StatementPublicationPlanBuilder.Create(scope, request, parse, new Dictionary<int, string>(), []);
        plan.Rows.Should().ContainSingle(r => r.IsAvailableBalance && r.Balance == 12345.67m);
        plan.ClosingBalance.Should().BeNull();
        plan.Rows.Should().OnlyContain(r => r.Line == null || r.Line.ClosingBalance == null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ofx_RepeatedBankTransactionIsCountedOnceOrRejectedOnConflict(bool conflict)
    {
        var file = Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture("ofx-102-bank.ofx"));
        var index = file.IndexOf("<STMTTRN>", StringComparison.Ordinal);
        var end = file.IndexOf("</STMTTRN>", index, StringComparison.Ordinal) + "</STMTTRN>".Length;
        var row = file[index..end];
        var replay = conflict ? row.Replace("50000.00", "50000.01", StringComparison.Ordinal) : row;
        var document = new StatementSourceDocument("statement.ofx", Encoding.UTF8.GetBytes(file.Insert(end, "\n" + replay)),
            ExternalAccountId: "FUND-A-CASH");
        var connector = new OfxStatementConnector(new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root)));
        var result = await connector.ParseAsync(document);
        if (conflict)
        {
            result.Issues.Should().Contain(i => i.Code == "OFX_CONFLICTING_FITID");
            result.Records.Should().BeEmpty();
            return;
        }
        result.HasErrors.Should().BeFalse();
        result.BankDuplicates.Should().ContainKey(2).WhoseValue.Should().Be(1);
        var scope = new StatementAccountScope("tenant", "company", Guid.NewGuid(), Guid.NewGuid(), "USD", new string('1', 64));
        var request = new StatementImportCommitRequest(document, "ofx", "custodian", "Bank",
            scope.AccountId.ToString("D"), "FUND-A-CASH", new(2026, 6, 1), new(2026, 6, 30), null, "operator");
        var plan = StatementPublicationPlanBuilder.Create(scope, request, result, new Dictionary<int, string>(), []);
        plan.Counts.Should().Be(new FinancialImportCounts(5, 4, 1));
        plan.Inflows.Should().Be(50000m);
        plan.Rows.Select(r => r.Ordinal).Should().Equal(1, 2, 3, 4, 5);
    }

    [Fact]
    public async Task MalformedBookedEntryOrCompetingClosingBalance_PreventsAuthority()
    {
        var data = Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture("camt053-sample.xml"));
        var start = data.IndexOf("<BookgDt>", StringComparison.Ordinal);
        var end = data.IndexOf("</ValDt>", start, StringComparison.Ordinal) + "</ValDt>".Length;
        var document = new StatementSourceDocument("statement.xml", Encoding.UTF8.GetBytes(data.Remove(start, end - start)),
            ExternalAccountId: "DE89370400440532013000");
        var scope = new StatementAccountScope("tenant", "company", Guid.NewGuid(), Guid.NewGuid(), "EUR", new string('1', 64));
        var parse = await new Camt053StatementConnector().ParseAsync(document);
        parse.Issues.Should().Contain(i => i.Code == "CAMT_ENTRY_NO_DATE");
        var request = new StatementImportCommitRequest(document, "camt053", "custodian", "Bank",
            scope.AccountId.ToString("D"), "DE89370400440532013000", new(2026, 5, 1), new(2026, 5, 31), null, "operator");
        Assert.Throws<InvalidDataException>(() => StatementPublicationPlanBuilder.Create(scope, request, parse,
            new Dictionary<int, string>(), []));
        var bai = Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture("bai2-sample.bai"))
            .Replace(",015,1234567,,/", ",015,1234567,,,015,99999,,/", StringComparison.Ordinal);
        var other = await new Bai2StatementConnector().ParseAsync(new StatementSourceDocument("conflict.bai",
            Encoding.UTF8.GetBytes(bai), ExternalAccountId: "0975312468"));
        other.HasErrors.Should().BeTrue();
    }

    [Fact]
    public async Task ExcludedBankMovement_IsRetainedButCannotEnterMatchingEvenAfterReplay()
    {
        var document = new StatementSourceDocument("statement.bai", StatementConnectorTestData.ReadFixture("bai2-sample.bai"),
            ExternalAccountId: "0975312468");
        var parse = await new Bai2StatementConnector().ParseAsync(document);
        var account = new Meridian.Contracts.FundStructure.AccountSummaryDto(Guid.NewGuid(),
            Meridian.Contracts.FundStructure.AccountTypeDto.Bank, Guid.NewGuid(), Guid.NewGuid(), null, null,
            "0975312468", "Cash", "USD", "Bank", true, DateTimeOffset.UnixEpoch, null, null, null, null, null);
        var accounts = Substitute.For<IFundAccountService>();
        accounts.GetAccountAsync(account.AccountId, Arg.Any<CancellationToken>()).Returns(account);
        var storage = Substitute.For<IStatementPublicationStore>();
        storage.StageStatementAsync(Arg.Any<StatementPublicationPlan>(), Arg.Any<ReadOnlyMemory<byte>>(),
                "Reconciliation", "operator", Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var retained = call.Arg<StatementPublicationPlan>();
                return Task.FromResult(new StatementPublicationRun(Guid.NewGuid(), account.AccountId,
                    retained.StatementDate, 1, "USD", "Reconciliation", retained.ProfileId, 1, retained.SourceDigest,
                    StatementPublicationStatus.ReviewOnly, 1, retained.Counts, DateTimeOffset.UtcNow));
            });
        var coordinator = new StatementPublicationCoordinator(storage, accounts, Substitute.For<IFundAccountStore>());
        var request = new StatementImportCommitRequest(document, "bai2", "custodian", "Bank", account.AccountId.ToString("D"),
            "0975312468", new(2026, 5, 1), new(2026, 5, 31), null, "operator")
        { TenantId = "t", CompanyId = "c" };
        var exclusion = new Dictionary<int, string> { [1] = "Unconfirmed wire" };
        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                coordinator.RetainAsync(request, parse, exclusion, [], default));
            error.Message.Should().Contain("retained for review");
        }
        await storage.Received(2).StageStatementAsync(Arg.Is<StatementPublicationPlan>(p =>
            !p.IsComplete && p.ClosingBalance == null && p.Counts.Excluded == 1),
            Arg.Any<ReadOnlyMemory<byte>>(), "Reconciliation", "operator", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARefusedPenceDelivery_TellsTheOperatorToRequestTheAccountCurrency()
    {
        var document = new StatementSourceDocument("statement.bai", StatementConnectorTestData.ReadFixture("bai2-sample.bai"),
            ExternalAccountId: "0975312468");
        var parse = await new Bai2StatementConnector().ParseAsync(document);
        var account = new Meridian.Contracts.FundStructure.AccountSummaryDto(Guid.NewGuid(),
            Meridian.Contracts.FundStructure.AccountTypeDto.Bank, Guid.NewGuid(), Guid.NewGuid(), null, null,
            "0975312468", "Cash", "USD", "Bank", true, DateTimeOffset.UnixEpoch, null, null, null, null, null);
        var accounts = Substitute.For<IFundAccountService>();
        accounts.GetAccountAsync(account.AccountId, Arg.Any<CancellationToken>()).Returns(account);
        var storage = Substitute.For<IStatementPublicationStore>();
        storage.StageStatementAsync(Arg.Any<StatementPublicationPlan>(), Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var retained = call.Arg<StatementPublicationPlan>();
                return Task.FromResult(new StatementPublicationRun(Guid.NewGuid(), account.AccountId,
                    retained.StatementDate, 1, "USD", "Reconciliation", retained.ProfileId, 1, retained.SourceDigest,
                    StatementPublicationStatus.Conflict, 3, retained.Counts, DateTimeOffset.UtcNow,
                    StatementSourceCurrency.MinorUnitFailure));
            });
        var coordinator = new StatementPublicationCoordinator(storage, accounts, Substitute.For<IFundAccountStore>());
        var request = new StatementImportCommitRequest(document, "bai2", "custodian", "Bank", account.AccountId.ToString("D"),
            "0975312468", new(2026, 5, 1), new(2026, 5, 31), null, "operator")
        { TenantId = "t", CompanyId = "c" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RetainAsync(request, parse, new Dictionary<int, string>(), [], default));

        error.Message.Should().Contain("minor unit such as pence").And.NotContain("Verify the bank revision");
    }

    public void Dispose() => Directory.Delete(_root, true);
}
