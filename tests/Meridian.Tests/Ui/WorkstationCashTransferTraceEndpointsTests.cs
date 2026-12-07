using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.Accounts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string CashTransfersRoute = "/api/workstation/reconciliation/cash-transfers";

    [Theory]
    [InlineData("?asOf=06/30/2026")]
    [InlineData("?asOf=0001-01-05")]
    [InlineData("?asOf=9999-12-31")]
    [InlineData("?windowDays=0")]
    [InlineData("?windowDays=31")]
    [InlineData("?lookbackDays=0")]
    [InlineData("?lookbackDays=367")]
    public async Task MapWorkstationEndpoints_CashTransfers_ShouldRejectParametersItCannotHonour(string query)
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-endpoint-{Guid.NewGuid():N}");
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new StatementEvidenceCashMovementReader(new StatementCanonicalEvidenceReader(root))));

        var response = await app.GetTestClient().GetAsync(CashTransfersRoute + query);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CashTransfers_WithoutAccountAuthority_ShouldFailClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-endpoint-{Guid.NewGuid():N}");
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new StatementEvidenceCashMovementReader(new StatementCanonicalEvidenceReader(root))));

        var response = await app.GetTestClient().GetAsync(CashTransfersRoute);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CashTransfers_ShouldTraceABankDebitToTheBrokerDepositAcrossPeriodEnd()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-endpoint-{Guid.NewGuid():N}");
        try
        {
            var fund = Guid.NewGuid();
            var foreignFund = Guid.NewGuid();
            var bank = CashTransferAccount(fund, AccountTypeDto.Bank, "OPS-BANK", "Operating bank");
            var broker = CashTransferAccount(fund, AccountTypeDto.Brokerage, "U100", "Prime broker");
            var foreignBroker = CashTransferAccount(foreignFund, AccountTypeDto.Brokerage, "U900", "Someone else's broker");

            // The broker credited 250,000 on 1 July. The foreign broker has an equal and opposite
            // withdrawal that must never be offered as the other side.
            await RetainCashTransferEvidenceAsync(root, "broker", broker.AccountId, "U100",
                new BrokerageActivityEventDto("dep-1", "CSD", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit,
                    new DateTimeOffset(2026, 7, 1, 14, 0, 0, TimeSpan.Zero), "USD", 250_000m));
            await RetainCashTransferEvidenceAsync(root, "foreign", foreignBroker.AccountId, "U900",
                new BrokerageActivityEventDto("wd-9", "CSW", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashWithdrawal,
                    new DateTimeOffset(2026, 6, 29, 14, 0, 0, TimeSpan.Zero), "USD", -250_000m));

            var accounts = Substitute.For<IAccountQueryService>();
            accounts.ListAccountsAsync(Arg.Any<AccountTypeDto?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<AccountSummaryDto>>([bank, broker, foreignBroker]));
            accounts.GetBankStatementLinesAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<BankStatementLineDto>>([]));
            accounts.GetBankStatementLinesAsync(bank.AccountId, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<BankStatementLineDto>>(
                [
                    new BankStatementLineDto(Guid.NewGuid(), Guid.NewGuid(), bank.AccountId, new DateOnly(2026, 6, 29), new DateOnly(2026, 6, 29),
                        -250_000m, "USD", "debit", "WIRE OUT PRIME BROKER", "plaid-tx-1", ClosingBalance: null)
                ]));
            var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
            tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant-test", "tenant-test"));
            tenancy.ResolveAsync(foreignFund.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(foreignFund.ToString("D"), "tenant-other", "tenant-other"));

            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(new StatementEvidenceCashMovementReader(new StatementCanonicalEvidenceReader(root)));
                services.AddSingleton(accounts);
                services.AddSingleton(tenancy);
                // A brokerage sync service with nothing retained: the trace must read through it
                // without treating an empty history as an error.
                services.AddSingleton(CreateFailedBrokerageSyncService(Path.Combine(root, "brokerage-sync")));
            });

            var response = await app.GetTestClient().GetAsync(CashTransfersRoute + "?asOf=2026-06-30");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var raw = await response.Content.ReadAsStringAsync();
            raw.Should().Contain("\"status\":\"InTransit\"", "the browser reads the status by name");
            var payload = JsonSerializer.Deserialize<CashTransferTraceDto>(raw, ServerJsonOptions)!;
            payload.AsOfDate.Should().Be(new DateOnly(2026, 6, 30));
            payload.WindowDays.Should().Be(5);
            var transfer = payload.Transfers.Should().ContainSingle().Subject;
            transfer.Status.Should().Be(CashTransferTraceStatus.InTransit);
            transfer.FundId.Should().Be(fund);
            transfer.Outflow!.AccountName.Should().Be("Operating bank");
            transfer.Outflow.Reference.Should().Be("plaid-tx-1");
            transfer.Inflow!.AccountName.Should().Be("Prime broker");
            payload.Positions.Should().ContainSingle().Which.InTransit.Should().Be(250_000m);
            payload.Accounts.Select(account => account.FundAccountId).Should().BeEquivalentTo([bank.AccountId, broker.AccountId],
                "another tenant's account is not part of the caller's trace");
            await accounts.DidNotReceive().GetBankStatementLinesAsync(foreignBroker.AccountId, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CashTransfers_ShouldIgnoreBrokerEvidenceForAnExternalAccountTheFundAccountIsNotBoundTo()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-endpoint-{Guid.NewGuid():N}");
        try
        {
            var fund = Guid.NewGuid();
            var broker = CashTransferAccount(fund, AccountTypeDto.Brokerage, "U100", "Prime broker");

            // Retained against the caller's own fund account, but for external account U777.
            await RetainCashTransferEvidenceAsync(root, "mismatch", broker.AccountId, "U777",
                new BrokerageActivityEventDto("dep-1", "CSD", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit,
                    new DateTimeOffset(2026, 6, 26, 14, 0, 0, TimeSpan.Zero), "USD", 250_000m));

            var accounts = Substitute.For<IAccountQueryService>();
            accounts.ListAccountsAsync(Arg.Any<AccountTypeDto?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<AccountSummaryDto>>([broker]));
            accounts.GetBankStatementLinesAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<BankStatementLineDto>>([]));

            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(new StatementEvidenceCashMovementReader(new StatementCanonicalEvidenceReader(root)));
                services.AddSingleton(accounts);
            });

            var payload = await app.GetTestClient().GetFromJsonAsync<CashTransferTraceDto>(CashTransfersRoute + "?asOf=2026-06-30", ServerJsonOptions);

            payload!.Transfers.Should().BeEmpty();
            payload.Accounts.Should().ContainSingle().Which.ObservedThrough.Should().BeNull("the evidence is not this account's");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static AccountSummaryDto CashTransferAccount(Guid fundId, AccountTypeDto type, string code, string name)
        => new(Guid.NewGuid(), type, EntityId: null, FundId: fundId, SleeveId: null, VehicleId: null, AccountCode: code, DisplayName: name,
            BaseCurrency: "USD", Institution: null, IsActive: true, EffectiveFrom: DateTimeOffset.UnixEpoch, EffectiveTo: null,
            PortfolioId: null, LedgerReference: null, StrategyId: null, RunId: null);

    private static async Task RetainCashTransferEvidenceAsync(
        string root, string import, Guid fundAccountId, string externalAccount, BrokerageActivityEventDto activity)
    {
        var artifact = new StatementCanonicalEvidenceArtifact(
            ConnectorId: "alpaca",
            ProfileId: "test",
            RetainedAtUtc: activity.EffectiveAt,
            Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
            Records: [],
            AccountSnapshots:
            [
                new BrokerageAccountSnapshotDto("alpaca", externalAccount, activity.EffectiveAt, "USD", "Active", BrokerageMarginRegime.RegulationT,
                    Cash: 1m, Equity: 1m, BuyingPower: 1m)
            ],
            ActivityEvents: [activity],
            ActivityCursors: [],
            TaxLots: [],
            BorrowPositions: [],
            FundAccountId: fundAccountId.ToString("D"));
        var path = Path.Combine(root, "reconciliation", "statement-connector-imports", import, "canonical-evidence.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(artifact, options));
    }
}
