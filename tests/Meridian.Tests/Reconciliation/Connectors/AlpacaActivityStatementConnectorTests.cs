using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;
using Xunit;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed class AlpacaActivityStatementConnectorTests : IDisposable
{
    private readonly string _root = StatementConnectorTestData.CreateTempRoot("mdc_alpaca_connector");
    private readonly StatementMappingProfileCatalog _catalog;

    public AlpacaActivityStatementConnectorTests()
    {
        _catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
    }

    private AlpacaActivityStatementConnector CreateConnector(
        IBrokerageActivitySync? activitySync = null,
        IBrokeragePortfolioSync? portfolioSync = null)
        => new(
            _catalog,
            activitySync is null ? [] : [activitySync],
            portfolioSync is null ? [] : [portfolioSync]);

    [Fact]
    public async Task Parse_CombinedSnapshot_YieldsTransactionsPositionsCashAndDividends()
    {
        var connector = CreateConnector();
        var document = new StatementSourceDocument(
            "alpaca-combined-snapshot.json",
            StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"));

        connector.CanHandle(document).Should().BeTrue();
        var result = await connector.ParseAsync(document);

        result.HasErrors.Should().BeFalse();
        result.ProfileId.Should().Be(StatementBuiltInProfiles.AlpacaActivityV1ProfileId);
        result.Records.Should().HaveCount(8);
        result.Records.Should().OnlyContain(record => record.Account == "PA3ALPACA01");

        var byKind = result.Records.GroupBy(record => record.Kind).ToDictionary(group => group.Key, group => group.Count());
        byKind.Should().BeEquivalentTo(new Dictionary<StatementRecordKind, int>
        {
            // Fills plus the CSD wire deposit: cash activities are ledger movements and reconcile in
            // the transaction lane; only the portfolio snapshot's balance is a genuine cash balance.
            [StatementRecordKind.Transaction] = 3,
            [StatementRecordKind.CashBalance] = 1,
            [StatementRecordKind.Fee] = 1,
            [StatementRecordKind.Dividend] = 1,
            [StatementRecordKind.Position] = 2
        });

        var buyFill = result.Records.Single(record => record.ExternalTransactionId == "fill-1001");
        buyFill.Quantity.Should().Be(100m);
        buyFill.CashAmount.Should().Be(-18725m, "buys consume cash");
        buyFill.FeesCommission.Should().Be(1.05m);
        buyFill.TradeDate.Should().Be(new DateOnly(2026, 6, 2));

        var sellFill = result.Records.Single(record => record.ExternalTransactionId == "fill-1002");
        sellFill.Quantity.Should().Be(-50m, "sells are signed negative");
        sellFill.CashAmount.Should().Be(20605m);

        var dividend = result.Records.Single(record => record.Kind == StatementRecordKind.Dividend);
        dividend.Symbol.Should().Be("AAPL");
        dividend.CashAmount.Should().Be(24.00m);
        dividend.TradeDate.Should().Be(new DateOnly(2026, 6, 10));

        var deposit = result.Records.Single(record => record.ExternalTransactionId == "cash-3001");
        deposit.Kind.Should().Be(StatementRecordKind.Transaction, "a wire deposit is a movement with its transaction id intact");
        deposit.CashAmount.Should().Be(50000.00m);

        var balance = result.Records.Single(record => record.Kind == StatementRecordKind.CashBalance);
        balance.ExternalTransactionId.Should().BeNull();
        balance.CashAmount.Should().Be(31247.93m);

        var positions = result.Records.Where(record => record.Kind == StatementRecordKind.Position).ToArray();
        positions.Select(position => position.Symbol).Should().BeEquivalentTo("AAPL", "TLT");
        positions.Single(position => position.Symbol == "AAPL").CashAmount.Should().Be(19010.00m);
    }

    [Fact]
    public async Task Parse_SnapshotAccountDiffersFromAuthorizedDocumentAccount_FailsClosed()
    {
        var connector = CreateConnector();
        var document = new StatementSourceDocument(
            "alpaca-combined-snapshot.json",
            StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"),
            ExternalAccountId: "OTHER-ACCOUNT");

        var result = await connector.ParseAsync(document);

        result.HasErrors.Should().BeTrue();
        result.Records.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue => issue.Code == "ACCOUNT_SCOPE_MISMATCH");
    }

    [Fact]
    public async Task Parse_ExplicitZeroIsCashEvidence_ButAnOmittedCashFieldIsNot()
    {
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(
            StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        var balance = snapshot["portfolio"]!["balance"]!.AsObject();
        var connector = CreateConnector();
        StatementSourceDocument Document() => new("alpaca-cash.json", System.Text.Encoding.UTF8.GetBytes(snapshot.ToJsonString()));

        balance["cash"] = 0m;
        var reported = await connector.ParseAsync(Document());
        reported.Records.Should().ContainSingle(row => row.Kind == StatementRecordKind.CashBalance)
            .Which.CashAmount.Should().Be(0m);

        balance.Remove("cash");
        var missing = await connector.ParseAsync(Document());
        missing.Records.Should().BeEmpty();
        missing.Issues.Should().ContainSingle(issue => issue.Code == "INVALID_SNAPSHOT");
    }

    [Fact]
    public async Task Parse_CompleteFlagWithUnreportedCash_RejectsPlaceholderBeforeRetainingRecords()
    {
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(
            StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        var balance = snapshot["portfolio"]!["balance"]!.AsObject();
        balance["cash"] = 0m;
        balance["gaps"] = "Cash";

        var result = await CreateConnector().ParseAsync(new StatementSourceDocument(
            "alpaca-missing-cash.json", System.Text.Encoding.UTF8.GetBytes(snapshot.ToJsonString())));

        result.Records.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue => issue.Code == "INCOMPLETE_PORTFOLIO");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Parse_PortfolioNotMarkedComplete_FailsClosedEvenWithoutIssues(bool? isComplete)
    {
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(
            StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        var portfolio = snapshot["portfolio"]!.AsObject();
        portfolio.Remove("completenessIssues");
        portfolio.Remove("isComplete");
        if (isComplete is { } flag)
        {
            portfolio["isComplete"] = flag;
        }

        var result = await CreateConnector().ParseAsync(new StatementSourceDocument(
            "alpaca-incomplete.json", System.Text.Encoding.UTF8.GetBytes(snapshot.ToJsonString())));

        result.HasErrors.Should().BeTrue();
        result.Records.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue => issue.Code == "INCOMPLETE_PORTFOLIO");
    }

    [Theory]
    [InlineData("quantity")]
    [InlineData("price")]
    public async Task Parse_LegacyFillMissingAmount_FailsClosed(string omitted)
    {
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(
            StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        var activity = snapshot["activity"]!.AsObject();
        activity.Remove("activities");
        activity["fills"]!.AsArray()[0]!.AsObject().Remove(omitted);

        var result = await CreateConnector().ParseAsync(new StatementSourceDocument(
            "alpaca-legacy-fill.json", System.Text.Encoding.UTF8.GetBytes(snapshot.ToJsonString())));

        result.HasErrors.Should().BeTrue();
        result.Records.Should().BeEmpty();
        result.Issues.Should().Contain(issue => issue.Code == "ALPACA_INVALID_AMOUNT");
    }

    [Theory]
    // Ten contracts at 5.25 per share on a standard 100-share contract: 10 x 5.25 x 100 = 5,250.
    [InlineData("AAPL260619C00200000", null, -5250.0)]
    // The broker values the same holding at 10 x 5.50 x 10 = 550, which establishes a multiplier of 10.
    [InlineData("AAPL7260619C00200000", 550.0, -525.0)]
    // An adjusted contract with no such evidence is refused rather than assumed standard.
    [InlineData("AAPL1260619C00200000", null, null)]
    // A 0.01 mark against 1.50 of value would imply 150, but a rounded penny mark proves nothing.
    [InlineData("AAPL260619C00200000", 1.50, -5250.0, 0.01, 1)]
    // Not an option symbol: one share is one unit.
    [InlineData("AAPL", null, -52.5)]
    public async Task Parse_FillWithoutNetAmount_AppliesTheContractMultiplier(string symbol, double? statedValue, double? expectedCash,
        double mark = 5.50, int held = 10)
    {
        foreach (var legacy in new[] { false, true })
        {
            var snapshot = System.Text.Json.Nodes.JsonNode.Parse(
                StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
            var activity = snapshot["activity"]!.AsObject();
            if (legacy)
            {
                activity.Remove("activities");
                var fill = activity["fills"]!.AsArray()[0]!;
                fill["symbol"] = symbol;
                fill["quantity"] = 10m;
                fill["price"] = 5.25m;
            }
            else
            {
                activity["activities"] = System.Text.Json.JsonSerializer.SerializeToNode(new[]
                {
                    new
                    {
                        eventId = "fill-1001", providerCode = "FILL", category = "Trade", subtype = "TradeFill",
                        effectiveAt = "2026-06-02T14:30:00Z", currency = "USD", netAmount = 0m,
                        symbol, quantity = 10m, price = 5.25m
                    }
                });
            }

            if (statedValue is { } value)
            {
                var holding = snapshot["portfolio"]!["positions"]!.AsArray()[0]!;
                holding["symbol"] = symbol;
                holding["quantity"] = held;
                holding["marketPrice"] = mark;
                holding["marketValue"] = value;
            }

            var result = await CreateConnector().ParseAsync(new StatementSourceDocument(
                "alpaca-option.json", System.Text.Encoding.UTF8.GetBytes(snapshot.ToJsonString())));

            if (expectedCash is null)
            {
                result.Records.Should().BeEmpty();
                result.Issues.Should().ContainSingle(issue => issue.Code == "ALPACA_OPTION_MULTIPLIER_UNRESOLVED");
                continue;
            }

            result.Issues.Where(static issue => issue.Severity == StatementParseIssue.ErrorSeverity).Should().BeEmpty();
            result.Records.Single(row => row.ExternalTransactionId == "fill-1001")
                .CashAmount.Should().Be((decimal)expectedCash.Value, "legacy = {0}", legacy);
        }
    }

    [Fact]
    public void Descriptor_WithoutGateways_DegradesToFileOnly()
    {
        CreateConnector().Descriptor.SupportsRemoteFetch.Should().BeFalse();
        CreateConnector(new FakeActivitySync()).Descriptor.SupportsRemoteFetch.Should().BeTrue();
    }

    [Fact]
    public async Task Fetch_WithoutGateways_Throws()
    {
        var act = () => CreateConnector().FetchAsync(new StatementFetchRequest("alpaca-activity", "PA3ALPACA01"));

        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task FetchThenParse_RoundTripsBothDatasets()
    {
        var connector = CreateConnector(new FakeActivitySync(), new FakePortfolioSync());

        var document = await connector.FetchAsync(new StatementFetchRequest("alpaca-activity", "PA3ALPACA01"));
        document.FileName.Should().StartWith("alpaca-activity-PA3ALPACA01-");

        var result = await connector.ParseAsync(document);

        result.HasErrors.Should().BeFalse();
        result.Records.Should().HaveCount(3);
        result.Records.Select(record => record.Kind).Should().BeEquivalentTo(
        [
            StatementRecordKind.Transaction,
            StatementRecordKind.Position,
            StatementRecordKind.CashBalance
        ]);
    }

    [Fact]
    public async Task Fetch_ActivityDatasetOnly_SkipsPortfolio()
    {
        var connector = CreateConnector(new FakeActivitySync(), new FakePortfolioSync());

        var document = await connector.FetchAsync(
            new StatementFetchRequest("alpaca-activity", "PA3ALPACA01", Datasets: StatementFetchDatasets.Activity));
        var result = await connector.ParseAsync(document);

        result.Records.Should().ContainSingle().Which.Kind.Should().Be(StatementRecordKind.Transaction);
    }

    [Fact]
    public async Task Fetch_ActivitySnapshotAccountDiffersFromRequestedAccount_FailsBeforeRetention()
    {
        var connector = CreateConnector(new MismatchedActivitySync());

        var act = () => connector.FetchAsync(new StatementFetchRequest(
            "alpaca-activity",
            "PA3ALPACA01",
            Datasets: StatementFetchDatasets.Activity));

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*activity snapshot account*requested external account*");
    }

    [Fact]
    public async Task Fetch_BoundedPeriod_ForwardsExactHalfOpenWindow()
    {
        var activitySync = new RecordingBoundedActivitySync();
        var connector = CreateConnector(activitySync);
        var since = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var untilExclusive = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);

        await connector.FetchAsync(new StatementFetchRequest(
            "alpaca-activity",
            "PA3ALPACA01",
            Since: since,
            Datasets: StatementFetchDatasets.Activity,
            UntilExclusive: untilExclusive));

        activitySync.LastSince.Should().Be(since);
        activitySync.LastUntilExclusive.Should().Be(untilExclusive);
    }

    [Fact]
    public async Task Fetch_BoundedPeriod_WhenProviderCannotEnforceUpperBound_FailsClosed()
    {
        var connector = CreateConnector(new FakeActivitySync());

        var act = () => connector.FetchAsync(new StatementFetchRequest(
            "alpaca-activity",
            "PA3ALPACA01",
            Since: new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
            Datasets: StatementFetchDatasets.Activity,
            UntilExclusive: new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)));

        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*exact upper time bound*");
    }

    [Fact]
    public async Task Fetch_BoundedPeriod_WithCurrentPortfolioDataset_FailsClosed()
    {
        var connector = CreateConnector(new RecordingBoundedActivitySync(), new FakePortfolioSync());

        var act = () => connector.FetchAsync(new StatementFetchRequest(
            "alpaca-activity",
            "PA3ALPACA01",
            Since: new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
            UntilExclusive: new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)));

        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*historical portfolio snapshot*");
    }

    private sealed class FakeActivitySync : IBrokerageActivitySync
    {
        public string ProviderId => "alpaca";

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since = null,
            CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(
                ProviderId,
                externalAccountId,
                new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero),
                Orders: [],
                Fills:
                [
                    new BrokerageFillSnapshotDto(
                        "fake-fill-1",
                        "fake-order-1",
                        "AAPL",
                        OrderSide.Buy,
                        10m,
                        187.25m,
                        new DateTimeOffset(2026, 6, 2, 14, 30, 0, TimeSpan.Zero),
                        Commission: 0.55m)
                ],
                CashTransactions: []));
    }

    private sealed class RecordingBoundedActivitySync : IBrokerageActivitySync
    {
        private readonly FakeActivitySync _inner = new();

        public string ProviderId => _inner.ProviderId;

        public DateTimeOffset? LastSince { get; private set; }

        public DateTimeOffset? LastUntilExclusive { get; private set; }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since = null,
            CancellationToken ct = default)
            => _inner.GetActivitySnapshotAsync(externalAccountId, since, ct);

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since,
            DateTimeOffset? untilExclusive,
            CancellationToken ct = default)
        {
            LastSince = since;
            LastUntilExclusive = untilExclusive;
            return _inner.GetActivitySnapshotAsync(externalAccountId, since, ct);
        }
    }

    private sealed class MismatchedActivitySync : IBrokerageActivitySync
    {
        public string ProviderId => "alpaca";

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since = null,
            CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(
                ProviderId,
                "CREDENTIAL-ACCOUNT",
                new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero),
                Orders: [],
                Fills: [],
                CashTransactions: []));
    }

    private sealed class FakePortfolioSync : IBrokeragePortfolioSync
    {
        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(
            string externalAccountId,
            CancellationToken ct = default)
        {
            var retrievedAt = new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto("alpaca", externalAccountId, "Fake", "ACTIVE", "USD", retrievedAt),
                new BrokerageBalanceSnapshotDto(1000m, 2000m, 2000m, "USD"),
                [
                    new BrokeragePositionSnapshotDto("AAPL", 10m, 187.25m, 190.10m, 1901.00m, 28.50m, "us_equity")
                ],
                retrievedAt,
                IsComplete: true));
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
