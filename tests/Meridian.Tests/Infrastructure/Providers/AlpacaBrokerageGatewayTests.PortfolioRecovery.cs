using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaBrokerageGatewayTests
{
    private static CapturingStubHandler ActivityReadStub(Func<Uri, StringContent> activities)
        => new(request => request.Method.Should().Be(HttpMethod.Get), request => request.RequestUri!.AbsolutePath switch
        {
            "/v2/account" => BuildAccountResponse(),
            "/v2/orders" => BuildJson(Array.Empty<object>()),
            "/v2/account/activities" => activities(request.RequestUri!),
            _ => throw new InvalidOperationException("Unexpected brokerage request.")
        });

    [Fact]
    public async Task GetActivitySnapshotAsync_EmptyStatement_ProvesUtcWindowWithoutInventingEventWatermark()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.FromHours(-5));
        var end = start.AddDays(2);
        await using var sut = CreateSut(ActivityReadStub(uri =>
        {
            Uri.UnescapeDataString(uri.Query).Should().Contain("after=2024-01-01T04:59:59.9999999Z")
                .And.Contain("until=2024-01-03T05:00:00.0000000Z");
            return BuildJson(Array.Empty<object>());
        }));

        var result = await sut.GetActivitySnapshotAsync("TEST123", start, end, timeout.Token);

        result.CashTransactionsSupported.Should().BeTrue();
        result.CashTransactions.Should().BeEmpty();
        result.Coverage.Should().Be(new BrokerageActivityCoverageDto(start, end));
        result.Coverage!.FromInclusive.Offset.Should().Be(TimeSpan.Zero);
        result.Coverage.UntilExclusive.Offset.Should().Be(TimeSpan.Zero);
        result.Cursor.Should().Be(new BrokerageActivityCursorDto(null, null, 1, 0, true));
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_IncrementalSync_FixesOneReadWindowAcrossPages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var start = new DateTimeOffset(2024, 2, 2, 0, 0, 0, TimeSpan.Zero);
        var queries = new List<string>();
        await using var sut = CreateSut(ActivityReadStub(uri =>
        {
            queries.Add(Uri.UnescapeDataString(uri.Query));
            return queries.Count == 1
                ? BuildJson(Enumerable.Range(0, 100).Select(index => new
                {
                    id = $"activity::{index}",
                    activity_type = "DIV",
                    date = "2024-02-03",
                    created_at = start.AddDays(1).AddMinutes(100 - index),
                    status = "executed",
                    net_amount = "1.25",
                    currency = "USD"
                }))
                : BuildJson(new[] { new { id = "at-start", activity_type = "CSD", date = "2024-02-02",
                    status = "executed", net_amount = "3500.50", currency = "USD" } });
        }));

        var result = await sut.GetActivitySnapshotAsync("TEST123", start, timeout.Token);

        result.Cursor.Should().Be(new BrokerageActivityCursorDto("activity::99", start.AddDays(1), 2, 101, true));
        result.CashTransactions.Should().HaveCount(101).And.ContainSingle(row =>
            row.TransactionId == "at-start" && row.Amount == 3500.50m && row.PostedAt == start);
        var window = result.Coverage.Should().BeOfType<BrokerageActivityCoverageDto>().Subject;
        window.FromInclusive.Should().Be(start);
        window.UntilExclusive.Should().BeAfter(start.AddDays(1)).And.BeOnOrBefore(result.RetrievedAt);
        queries.Should().HaveCount(2);
        queries[0].Should().Contain("after=2024-02-01T23:59:59.9999999Z")
            .And.Contain($"until={window.UntilExclusive.UtcDateTime:O}");
        queries[1].Should().Be(queries[0] + "&page_token=activity::99");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_UnboundedOrFutureRead_CannotInferCoverageFromEvents()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var start = new DateTimeOffset(2024, 2, 2, 0, 0, 0, TimeSpan.Zero);
        var queries = new List<string>();
        await using var sut = CreateSut(ActivityReadStub(uri =>
        {
            queries.Add(uri.Query);
            return BuildJson(new[] { new { id = "cash", activity_type = "CSD", date = "2024-02-02",
                net_amount = "10", currency = "USD" } });
        }));

        var initial = await sut.GetActivitySnapshotAsync("TEST123", ct: timeout.Token);
        initial.Cursor!.HighWatermark.Should().Be(start);
        initial.Coverage.Should().BeNull();
        queries[0].Should().NotContain("after=").And.NotContain("until=");
        (await sut.GetActivitySnapshotAsync("TEST123", null, start.AddDays(1), timeout.Token)).Coverage.Should().BeNull();
        (await sut.GetActivitySnapshotAsync("TEST123", start, DateTimeOffset.MaxValue, timeout.Token)).Coverage.Should().BeNull();
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_LateCash_RetainsEarlierEffectiveDateWithoutCertifyingWindow()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateSut(ActivityReadStub(_ => BuildJson(new[] { new
        {
            id = "late", activity_type = "CSD", date = "2024-01-31", created_at = "2024-02-03T16:00:00Z",
            status = "executed", net_amount = "1200.50", currency = "USD"
        } })));

        var result = await sut.GetActivitySnapshotAsync("TEST123",
            new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero), timeout.Token);

        result.CashTransactions.Should().ContainSingle(row => row.TransactionId == "late" && row.Amount == 1200.50m
            && row.PostedAt == new DateTimeOffset(2024, 1, 31, 0, 0, 0, TimeSpan.Zero));
        result.Coverage.Should().BeNull();

        var statement = await sut.GetActivitySnapshotAsync("TEST123",
            new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero), timeout.Token);
        statement.CashTransactions.Should().BeEmpty("the effective date precedes this statement");
        statement.Cursor!.SourceRecordCount.Should().Be(1);
        statement.Coverage.Should().BeNull("filtering the late row cannot turn the response into confirmed empty coverage");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_CreationOutsideRequest_LeavesEffectiveCashUncertified()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateSut(ActivityReadStub(_ => BuildJson(new[] { new
        {
            id = "outside", activity_type = "CSD", date = "2024-02-01", created_at = "2024-01-31T16:00:00Z",
            status = "executed", net_amount = "250", currency = "USD"
        } })));

        var start = new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var result = await sut.GetActivitySnapshotAsync("TEST123", start, start.AddDays(1), timeout.Token);
        result.CashTransactions.Should().ContainSingle(row => row.PostedAt == start && row.Amount == 250m);
        result.Coverage.Should().BeNull();
    }

    [Theory]
    [InlineData(AccountNumber, ProviderAccountUuid)]
    [InlineData(ProviderAccountUuid, AccountNumber)]
    public async Task GetPortfolioSnapshotAsync_EitherVerifiedName_RetainsBothNamesOnlyInSourceEvidence(
        string requested, string other)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateAccountIdentitySut();

        var portfolio = await sut.GetPortfolioSnapshotAsync(requested, timeout.Token);

        portfolio.AccountSnapshot!.SourceAttributes![BrokerageExternalAccountMetadata.AccountIdAliases]
            .Should().Be($"{AccountNumber},{ProviderAccountUuid}");
        portfolio.AccountSnapshot.AccountId.Should().Be(requested);
        portfolio.Account.AccountId.Should().Be(requested);
        portfolio.Account.Metadata.Should().NotContainKey(BrokerageExternalAccountMetadata.AccountIdAliases);
        JsonSerializer.Serialize(portfolio.Account).Should().NotContain(other);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid,extra-alias")]
    public async Task GetPortfolioSnapshotAsync_UnusableSecondIdentity_DoesNotAddAliases(string? id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateAccountIdentitySut(id: id);
        var portfolio = await sut.GetPortfolioSnapshotAsync(AccountNumber, timeout.Token);
        portfolio.AccountSnapshot!.SourceAttributes.Should().NotContainKey(BrokerageExternalAccountMetadata.AccountIdAliases);
    }

    [Fact]
    public async Task ActivitySync_CancelledIncrementalRead_RestartRereadsBoundaryAndKeepsOriginalCoverage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var root = Directory.CreateTempSubdirectory("meridian-alpaca-coverage-");
        try
        {
            var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var queries = new List<string>();
            await using var gateway = CreateSut(ActivityReadStub(uri =>
            {
                queries.Add(Uri.UnescapeDataString(uri.Query));
                var deposit = new { id = "deposit", activity_type = "CSD", date = "2024-02-01", net_amount = "100", currency = "USD" };
                if (queries.Count == 1)
                    return BuildJson(new[] { deposit });
                if (queries.Count == 2)
                    interrupted.Cancel();
                return BuildJson(new[] { deposit, new { id = queries.Count == 2 ? "interrupted" : "second",
                    activity_type = "CSD", date = "2024-02-01", net_amount = "50", currency = "USD" } });
            }));

            await new BrokerActivityImportService(root.FullName).ImportAsync(gateway, "TEST123", start, timeout.Token);
            var read = () => new BrokerActivityImportService(root.FullName).ImportAsync(gateway, "TEST123", ct: interrupted.Token);
            await read.Should().ThrowAsync<OperationCanceledException>();
            var recovered = await new BrokerActivityImportService(root.FullName)
                .ImportWithHistoryAsync(gateway, "TEST123", ct: timeout.Token);

            queries.Should().HaveCount(3);
            queries[2].Should().Contain("after=2024-01-31T23:59:59.9999998Z");
            recovered.CoveredIntervals.Should().ContainSingle().Which.FromInclusive.Should().Be(start);
            recovered.Retained.CashTransactions.Select(row => row.TransactionId).Should().BeEquivalentTo("deposit", "second");
            recovered.Retained.CashTransactions.Sum(row => row.Amount).Should().Be(150m);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("NEW-CODE")]
    [InlineData(null)]
    public async Task GetActivitySnapshotAsync_UnmappedActivityWithoutAmount_NeverReportsZero(string? code)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateSut(ActivityReadStub(_ => BuildJson(new[]
        {
            new { id = "unknown", activity_type = code, date = "2024-02-02", currency = "USD" }
        })));
        var read = () => sut.GetActivitySnapshotAsync("TEST123",
            new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero), timeout.Token);
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*net_amount*");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_StockSplitWithoutCashAndExplicitZeroFee_OnlyReportsTheFee()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateSut(ActivityReadStub(_ => BuildJson(new object[]
        {
            new { id = "split", activity_type = "SSP", date = "2024-02-02", symbol = "XYZ", qty = "5" },
            new { id = "zero", activity_type = "FEE", date = "2024-02-02", currency = "USD", net_amount = "0" }
        })));
        var result = await sut.GetActivitySnapshotAsync("TEST123",
            new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero), timeout.Token);
        result.Coverage.Should().NotBeNull();
        var fee = result.CashTransactions.Should().ContainSingle().Which;
        fee.TransactionId.Should().Be("zero");
        fee.Amount.Should().Be(0m);
        result.Activities.Should().ContainSingle(row => row.EventId == "split" && row.Subtype == BrokerageActivitySubtype.StockSplit);
    }

    [Theory]
    [InlineData("correct", "2024-02-02")]
    [InlineData("canceled", "2024-02-02")]
    [InlineData("executed", null)]
    public async Task GetActivitySnapshotAsync_UnresolvedCashOrMissingDate_CannotAdvanceSync(string status, string? date)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateSut(ActivityReadStub(_ => BuildJson(new[] { new
        {
            id = "amended", activity_type = "CSD", date, status, net_amount = "150", currency = "USD"
        } })));

        var read = () => sut.GetActivitySnapshotAsync("TEST123",
            new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero), timeout.Token);
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.OK)]
    public async Task GetActivitySnapshotAsync_PartialFinalPage_CannotCertifyFullHistory(HttpStatusCode status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var start = new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var last = new HttpResponseMessage(status) { Content = BuildJson(Array.Empty<object>()) };
        if (status == HttpStatusCode.OK)
            last.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 1, 5);
        var responses = new Queue<HttpResponseMessage>();
        responses.Enqueue(new(HttpStatusCode.OK) { Content = BuildAccountResponse() });
        responses.Enqueue(new(HttpStatusCode.OK) { Content = BuildJson(Array.Empty<object>()) });
        responses.Enqueue(new(HttpStatusCode.OK)
        {
            Content = BuildJson(Enumerable.Range(0, 100).Select(index => BuildActivityResponse($"page-{index}", start)))
        });
        responses.Enqueue(last);
        await using var sut = CreateSut(new SequentialStubHandler(responses));

        var read = () => sut.GetActivitySnapshotAsync("TEST123", start, start.AddDays(1), timeout.Token);
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*incomplete activity page*");
        responses.Should().BeEmpty();
    }

    [Fact]
    public async Task SubmitOrder_ImmediateFill_RetainsQuantityAndPrice()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, () =>
            BuildOrderResponse(status: "filled", clientOrderId: "accepted-id", qty: "10", filledQty: "10", filledAvgPrice: "101.25")));
        MarkConnected(sut);
        var report = await sut.SubmitOrderAsync(new OrderRequest
        {
            ClientOrderId = "accepted-id",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            LimitPrice = 102m,
            Quantity = 10m
        });
        report.ReportType.Should().Be(ExecutionReportType.Fill);
        report.FilledQuantity.Should().Be(10m);
        report.FillPrice.Should().Be(101.25m);
    }

    [Fact]
    public async Task SubmitOrder_WrongAcknowledgedClientIdentity_RequiresRecovery()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, () => BuildOrderResponse(clientOrderId: "different-id")));
        MarkConnected(sut);
        var act = () => sut.SubmitOrderAsync(new OrderRequest
        {
            ClientOrderId = "requested-id",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            LimitPrice = 100m,
            Quantity = 1m
        });
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("active")]
    [InlineData("ACTIVE")]
    public async Task AccountHealth_AcceptsAlpacaStatusCasing(string status)
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, () => BuildAccountResponse(status)));
        await sut.ConnectAsync();
        (await sut.CheckHealthAsync()).IsHealthy.Should().BeTrue();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[{\"symbol\":\"AAPL\",\"qty\":\"bad\",\"asset_class\":\"us_equity\"}]")]
    public async Task PortfolioSnapshot_NullOrMalformedHoldings_AreExplicitlyIncomplete(string positionsJson)
    {
        var sut = CreateSut(new CapturingStubHandler(_ => { }, request =>
            request.RequestUri!.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : new StringContent(positionsJson, Encoding.UTF8, "application/json")));
        var snapshot = await sut.GetPortfolioSnapshotAsync("TEST123");
        snapshot.IsComplete.Should().BeFalse();
        snapshot.CompletenessIssues.Should().NotBeEmpty();
    }

    [Fact]
    public async Task PortfolioSnapshot_OmittedAccountBlockIsExplicitlyUnreportedEvenWhenTradingIsNotBlocked()
    {
        var sut = CreateSut(new CapturingStubHandler(_ => { }, request =>
            request.RequestUri!.AbsolutePath == "/v2/account"
                ? BuildJson(new
                {
                    id = "trading-only",
                    currency = "USD",
                    status = "active",
                    cash = "0",
                    equity = "0",
                    buying_power = "0",
                    trading_blocked = false
                })
                : BuildJson(Array.Empty<object>())));
        await sut.ConnectAsync();
        (await sut.CheckHealthAsync()).IsHealthy.Should().BeFalse();
        var snapshot = await sut.GetPortfolioSnapshotAsync("trading-only");

        snapshot.IsComplete.Should().BeFalse();
        snapshot.AccountSnapshot!.TradingBlocked.Should().BeFalse();
        snapshot.AccountSnapshot.SourceAttributes!["accountBlockReported"].Should().Be("false");
        snapshot.CompletenessIssues.Should().Contain(issue => issue.Contains("trading restrictions"));
    }

    [Fact]
    public async Task PortfolioSnapshot_MissingBalances_CannotCertifyZeroCashOrBuyingPower()
    {
        var sut = CreateSut(new CapturingStubHandler(_ => { }, request =>
            request.RequestUri!.AbsolutePath == "/v2/account"
                ? BuildJson(new { id = "account-id", currency = "USD", status = "active" })
                : BuildJson(Array.Empty<object>())));
        var snapshot = await sut.GetPortfolioSnapshotAsync("account-id");
        snapshot.IsComplete.Should().BeFalse();
        snapshot.CompletenessIssues.Should().Contain(issue => issue.Contains("buying power"));
        snapshot.CompletenessIssues.Should().Contain(issue => issue.Contains("cash"));
        snapshot.Balance.Gaps.Should().Be(BrokerageBalanceGaps.Cash | BrokerageBalanceGaps.Equity | BrokerageBalanceGaps.BuyingPower);
        snapshot.Balance.ReportedCash.Should().BeNull();
        snapshot.Balance.ReportedBuyingPower.Should().BeNull();
        snapshot.Balance.ReportedEquity.Should().BeNull();
        snapshot.Balance.MarginBalance.Should().BeNull();
        snapshot.AccountSnapshot!.MarginLoan.Should().BeNull();
    }

    [Fact]
    public async Task PortfolioSnapshot_InvalidCashAndMissingEquity_PreserveRestrictionsAndZeroBuyingPowerAfterReplay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateSut(new CapturingStubHandler(_ => { }, request =>
            request.RequestUri!.AbsolutePath == "/v2/account"
                ? BuildJson(new
                {
                    id = "blocked",
                    currency = "USD",
                    status = "active",
                    trading_blocked = true,
                    account_blocked = false,
                    cash = "invalid",
                    maintenance_margin = "2500.50",
                    buying_power = "0.00"
                })
                : BuildJson(Array.Empty<object>())));

        var snapshot = await sut.GetPortfolioSnapshotAsync("blocked", timeout.Token);
        var retained = JsonSerializer.Deserialize<BrokeragePortfolioSnapshotDto>(JsonSerializer.Serialize(snapshot))!;

        retained.IsComplete.Should().BeFalse();
        retained.Balance.Gaps.Should().Be(BrokerageBalanceGaps.Cash | BrokerageBalanceGaps.Equity);
        retained.Balance.ReportedCash.Should().BeNull();
        retained.Balance.ReportedEquity.Should().BeNull();
        retained.Balance.ReportedBuyingPower.Should().Be(0m);
        var account = retained.AccountSnapshot!;
        account.ReportedCash.Should().BeNull();
        account.ReportedBuyingPower.Should().Be(0m);
        account.MarginLoan.Should().BeNull();
        account.ExcessLiquidity.Should().BeNull("unreported equity cannot establish a margin shortfall");
        account.MaintenanceMargin.Should().Be(2500.50m);
        account.SourceAttributes!["transferBlockReported"].Should().Be("false");
        account.SourceAttributes!["accountBlockReported"].Should().Be("true");
        account.TradingBlocked.Should().BeTrue();
    }

    [Fact]
    public async Task PortfolioSnapshot_ReportedZeroCashAndNegativeExcessLiquidity_RetainsBoth()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var sut = CreateSut(new CapturingStubHandler(_ => { }, request =>
            request.RequestUri!.AbsolutePath == "/v2/account"
                ? BuildJson(new
                {
                    id = "flat",
                    currency = "USD",
                    status = "active",
                    trading_blocked = false,
                    account_blocked = false,
                    cash = "0.00",
                    equity = "1200.25",
                    maintenance_margin = "2500.50",
                    buying_power = "0"
                })
                : BuildJson(Array.Empty<object>())));

        var snapshot = await sut.GetPortfolioSnapshotAsync("flat", timeout.Token);

        snapshot.Balance.Gaps.Should().Be(BrokerageBalanceGaps.None);
        snapshot.Balance.ReportedCash.Should().Be(0m);
        snapshot.Balance.MarginBalance.Should().Be(0m);
        snapshot.AccountSnapshot!.MarginLoan.Should().Be(0m);
        snapshot.AccountSnapshot.ExcessLiquidity.Should().Be(-1300.25m);
    }

    [Fact]
    public async Task PortfolioSnapshot_CompleteFlatAccount_IsDistinctFromMissingPositions()
    {
        var sut = CreateSut(new CapturingStubHandler(_ => { }, request =>
            request.RequestUri!.AbsolutePath == "/v2/account" ? BuildAccountResponse() : BuildJson(Array.Empty<object>())));
        var snapshot = await sut.GetPortfolioSnapshotAsync("TEST123");
        snapshot.IsComplete.Should().BeTrue();
        snapshot.AccountSnapshot!.SourceAttributes!["accountBlockReported"].Should().Be("true");
        snapshot.Positions.Should().BeEmpty();
    }

    [Fact]
    public async Task RecoveryLookup_ReturnsTerminalCumulativeFillWithoutSubmission()
    {
        var methods = new List<HttpMethod>();
        var paths = new List<string>();
        var sut = CreateSut(new CapturingStubHandler(request =>
        {
            methods.Add(request.Method);
            paths.Add(request.RequestUri!.PathAndQuery);
        }, request => request.RequestUri!.AbsolutePath == "/v2/account"
            ? BuildAccountResponse()
            : BuildOrderResponse(status: "filled", qty: "10", filledQty: "10", filledAvgPrice: "101.25")));
        await sut.ConnectAsync();
        var report = await sut.GetOrderForRecoveryAsync("client-1");
        report!.OrderStatus.Should().Be(OrderStatus.Filled);
        report.FilledQuantity.Should().Be(10m);
        report.FillPrice.Should().Be(101.25m);
        report.ClientOrderId.Should().Be("client-1");
        paths.Should().Contain("/v2/orders:by_client_order_id?client_order_id=client-1");
        methods.Should().OnlyContain(method => method == HttpMethod.Get);
        ((IBrokerageConnectionState)sut).ScopeIdentity.Should().EndWith(":TEST123");
        var generation = ((IBrokerageConnectionState)sut).ConnectionGeneration;
        await sut.DisconnectAsync();
        ((IBrokerageConnectionState)sut).ScopeIdentity.Should().BeNull();
        ((IBrokerageConnectionState)sut).ConnectionGeneration.Should().BeGreaterThan(generation);
    }

    [Theory]
    [InlineData("other-client", "10", "10", "100")]
    [InlineData("client-1", "10", "11", "100")]
    [InlineData("client-1", "10", "10", null)]
    public async Task RecoveryLookup_RejectsWrongIdentityOrIncompleteFillEconomics(
        string clientOrderId, string quantity, string filled, string? price)
    {
        var sut = CreateSut(new CapturingStubHandler(_ => { }, request =>
            request.RequestUri!.AbsolutePath == "/v2/account" ? BuildAccountResponse()
                : BuildOrderResponse(status: "filled", clientOrderId: clientOrderId,
                    qty: quantity, filledQty: filled, filledAvgPrice: price)));
        await sut.ConnectAsync();
        var act = () => sut.GetOrderForRecoveryAsync("client-1");
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(503)]
    [InlineData(408)]
    [InlineData(409)]
    [InlineData(422)]
    public async Task SubmitOrder_AmbiguousHttpResponse_ThrowsInsteadOfReleasingExposure(int statusCode)
    {
        var sut = CreateSut(new ConstantStubHandler((HttpStatusCode)statusCode, BuildJson(new { message = "uncertain" })));
        MarkConnected(sut);
        var act = () => sut.SubmitOrderAsync(new OrderRequest
        {
            ClientOrderId = "retained-order",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            LimitPrice = 100m,
            Quantity = 1m
        });
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task SubmitOrder_EmptySuccessResponse_RequiresRecovery()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, BuildJson(new { })));
        MarkConnected(sut);
        var act = () => sut.SubmitOrderAsync(new OrderRequest
        {
            ClientOrderId = "retained-order",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            LimitPrice = 100m,
            Quantity = 1m
        });
        await act.Should().ThrowAsync<InvalidDataException>();
    }

}
