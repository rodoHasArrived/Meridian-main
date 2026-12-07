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
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Strategies.Services;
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

    [Fact]
    public async Task MapWorkstationEndpoints_CashTransferCases_ShouldRaiseOneCaseForAnInTransitTransferAndNotRaiseItTwice()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-endpoint-{Guid.NewGuid():N}");
        try
        {
            var (fund, services) = await CashTransferScenarioAsync(root);
            await using var app = await CreateAppAsync(services);
            var client = app.GetTestClient();
            var trace = await client.GetFromJsonAsync<CashTransferTraceDto>(CashTransfersRoute + "?asOf=2026-06-30", ServerJsonOptions);
            var inTransit = trace!.Transfers.Single(transfer => transfer.Status == CashTransferTraceStatus.InTransit);
            var completed = trace.Transfers.Single(transfer => transfer.Status == CashTransferTraceStatus.Completed);
            var request = new CashTransferCaseRequestDto(new DateOnly(2026, 6, 30), [inTransit.TransferKey, completed.TransferKey, "not-a-transfer"]);

            var first = await client.PostAsJsonAsync(CashTransfersRoute + "/cases", request, ServerJsonOptions);
            var second = await client.PostAsJsonAsync(CashTransfersRoute + "/cases", request, ServerJsonOptions);

            first.StatusCode.Should().Be(HttpStatusCode.OK);
            var raised = (await first.Content.ReadFromJsonAsync<CashTransferCaseResultDto>(ServerJsonOptions))!;
            raised.Cases.Select(item => item.Outcome).Should().Equal(
                CashTransferCaseOutcome.Created, CashTransferCaseOutcome.NotRaised, CashTransferCaseOutcome.NotRaised);
            raised.Cases[1].Reason.Should().Contain("nothing to raise");
            raised.Cases[2].Reason.Should().Contain("not in the trace");
            var repeated = (await second.Content.ReadFromJsonAsync<CashTransferCaseResultDto>(ServerJsonOptions))!;
            repeated.Cases[0].Outcome.Should().Be(CashTransferCaseOutcome.AlreadyRaised);
            repeated.Cases[0].BreakId.Should().Be(raised.Cases[0].BreakId);

            var queue = await client.GetFromJsonAsync<ReconciliationBreakQueueItem[]>("/api/workstation/reconciliation/break-queue", ServerJsonOptions);
            var raisedCase = queue!.Should().ContainSingle().Subject;
            raisedCase.BreakId.Should().Be(raised.Cases[0].BreakId);
            raisedCase.Category.Should().Be(ReconciliationBreakCategory.TimingMismatch);
            raisedCase.Status.Should().Be(ReconciliationBreakQueueStatus.Open);
            // Balances at 30 June are short by the 250,000 that had left the bank and not arrived.
            raisedCase.Variance.Should().Be(-250_000m);
            raisedCase.FundProfileId.Should().Be(fund.ToString("D"));
            raisedCase.AsOfDate.Should().Be(new DateOnly(2026, 6, 30));
            raisedCase.SourceType.Should().Be("CashTransferTrace");
            raisedCase.SourceReference.Should().Be(inTransit.TransferKey);
            var measure = raisedCase.Measures.Should().ContainSingle().Subject;
            measure.Unit.Should().Be("USD");
            // By 30 June 250,000 had left the bank and none had arrived.
            measure.Expected.Should().Be(250_000m);
            measure.Actual.Should().Be(0m);
            raisedCase.ExplainabilitySummary.Should().Contain("Raised by ops-user");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CashTransferCases_ShouldNotRaiseACaseForATransferNamedByAnotherTenant()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-endpoint-{Guid.NewGuid():N}");
        try
        {
            var (_, services) = await CashTransferScenarioAsync(root);
            await using var owner = await CreateAppAsync(services);
            var trace = await owner.GetTestClient().GetFromJsonAsync<CashTransferTraceDto>(CashTransfersRoute + "?asOf=2026-06-30", ServerJsonOptions);
            var key = trace!.Transfers.Single(transfer => transfer.Status == CashTransferTraceStatus.InTransit).TransferKey;

            // Another tenant, with the key copied from the owner's trace.
            await using var other = await CreateAppAsync(services, currentUserCompanyId: "tenant-other");
            var response = await other.GetTestClient().PostAsJsonAsync(
                CashTransfersRoute + "/cases", new CashTransferCaseRequestDto(new DateOnly(2026, 6, 30), [key]), ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = (await response.Content.ReadFromJsonAsync<CashTransferCaseResultDto>(ServerJsonOptions))!;
            result.Cases.Should().ContainSingle().Which.Outcome.Should().Be(CashTransferCaseOutcome.NotRaised);
            (await other.GetTestClient().GetFromJsonAsync<ReconciliationBreakQueueItem[]>("/api/workstation/reconciliation/break-queue", ServerJsonOptions))
                .Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_CashTransferCases_ShouldRequireNamedTransfersAndAMutationPermission()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-endpoint-{Guid.NewGuid():N}");
        try
        {
            var (_, services) = await CashTransferScenarioAsync(root);
            await using var app = await CreateAppAsync(services);
            await using var readOnly = await CreateAppAsync(services, currentUserPermissions: UserPermission.ViewDirectLending);

            var unnamed = await app.GetTestClient().PostAsJsonAsync(
                CashTransfersRoute + "/cases", new CashTransferCaseRequestDto(new DateOnly(2026, 6, 30), []), ServerJsonOptions);
            var undated = await app.GetTestClient().PostAsJsonAsync(
                CashTransfersRoute + "/cases", new CashTransferCaseRequestDto(default, ["key"]), ServerJsonOptions);
            var withoutPermission = await readOnly.GetTestClient().PostAsJsonAsync(
                CashTransfersRoute + "/cases", new CashTransferCaseRequestDto(new DateOnly(2026, 6, 30), ["key"]), ServerJsonOptions);

            unnamed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            undated.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            withoutPermission.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// One fund, owned by tenant-test, with a bank and a broker. A 250,000 wire left the bank on
    /// 29 June and reached the broker on 1 July; a 75,000 wire left on 15 June and arrived on 16 June.
    /// </summary>
    private static async Task<(Guid Fund, Action<IServiceCollection> Services)> CashTransferScenarioAsync(string root)
    {
        var fund = Guid.NewGuid();
        var bank = CashTransferAccount(fund, AccountTypeDto.Bank, "OPS-BANK", "Operating bank");
        var broker = CashTransferAccount(fund, AccountTypeDto.Brokerage, "U100", "Prime broker");
        await RetainCashTransferEvidenceAsync(root, "broker-july", broker.AccountId, "U100",
            new BrokerageActivityEventDto("dep-2", "CSD", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit,
                new DateTimeOffset(2026, 7, 1, 14, 0, 0, TimeSpan.Zero), "USD", 250_000m));
        await RetainCashTransferEvidenceAsync(root, "broker-june", broker.AccountId, "U100",
            new BrokerageActivityEventDto("dep-1", "CSD", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit,
                new DateTimeOffset(2026, 6, 16, 14, 0, 0, TimeSpan.Zero), "USD", 75_000m));

        var accounts = Substitute.For<IAccountQueryService>();
        accounts.ListAccountsAsync(Arg.Any<AccountTypeDto?>(), Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AccountSummaryDto>>([bank, broker]));
        accounts.GetBankStatementLinesAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<BankStatementLineDto>>([]));
        accounts.GetBankStatementLinesAsync(bank.AccountId, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<BankStatementLineDto>>(
            [
                new BankStatementLineDto(Guid.NewGuid(), Guid.NewGuid(), bank.AccountId, new DateOnly(2026, 6, 29), new DateOnly(2026, 6, 29),
                    -250_000m, "USD", "debit", "WIRE OUT PRIME BROKER", "bank-tx-2", ClosingBalance: null),
                new BankStatementLineDto(Guid.NewGuid(), Guid.NewGuid(), bank.AccountId, new DateOnly(2026, 6, 15), new DateOnly(2026, 6, 15),
                    -75_000m, "USD", "debit", "WIRE OUT PRIME BROKER", "bank-tx-1", ClosingBalance: null)
            ]));
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant-test", "tenant-test"));
        var queueRoot = Path.Combine(root, "break-queue");

        return (fund, services =>
        {
            services.AddSingleton(new StatementEvidenceCashMovementReader(new StatementCanonicalEvidenceReader(root)));
            services.AddSingleton(accounts);
            services.AddSingleton(tenancy);
            // One queue for every app in the scenario, so a case raised by one caller would be
            // visible to another if scoping failed.
            services.AddSingleton<IReconciliationBreakQueueRepository>(_ => new FileReconciliationBreakQueueRepository(
                queueRoot, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileReconciliationBreakQueueRepository>.Instance));
        }
        );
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
