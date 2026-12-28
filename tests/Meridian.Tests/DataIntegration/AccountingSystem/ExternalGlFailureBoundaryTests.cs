using System.Text.Json;
using FluentAssertions;
using Meridian.FinancialOperations.AccountingSystem;
using Xunit;

namespace Meridian.Tests.DataIntegration.AccountingSystem;

public sealed class ExternalGlFailureBoundaryTests
{
    [Theory]
    [InlineData("xero", "malformed-amount")]
    [InlineData("xero", "repeated-page")]
    [InlineData("xero", "repeated-number")]
    [InlineData("xero", "regressed-number")]
    [InlineData("xero", "truncated")]
    [InlineData("xero", "precision-loss")]
    [InlineData("netsuite", "missing-total")]
    [InlineData("xero", "missing-collection")]
    [InlineData("xero", "wrong-organisation")]
    [InlineData("xero", "unbalanced-journal")]
    [InlineData("netsuite", "wrong-offset")]
    [InlineData("netsuite", "wrong-total")]
    [InlineData("netsuite", "short-page-with-more")]
    [InlineData("netsuite", "malformed-amount")]
    [InlineData("netsuite", "missing-collection")]
    public async Task IncompleteOrMalformedProviderEvidence_FailsClosed(string id, string fault)
    {
        var store = new ExternalGlTestStore(id);
        using var handler = new ExternalGlTestHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (fault == "wrong-organisation" && path.EndsWith("Organisation", StringComparison.Ordinal))
                return ExternalGlTestHandler.Json(new { Organisations = new[] { new { OrganisationID = Guid.NewGuid(), BaseCurrency = "USD" } } });
            if (id == "xero" && path.EndsWith("Journals", StringComparison.Ordinal))
            {
                if (fault is "repeated-number" or "regressed-number")
                    return request.RequestUri.Query.Contains("offset=0", StringComparison.Ordinal)
                        ? ExternalGlTestHandler.Json(new
                        {
                            Journals = new[]
                        {
                            new { JournalID = "early", JournalNumber = 7, JournalDate = "2025-12-30" },
                            new { JournalID = "late", JournalNumber = fault == "repeated-number" ? 7 : 6, JournalDate = "2025-12-31" }
                        }
                        })
                        : ExternalGlTestHandler.Json(new { Journals = Array.Empty<object>() });
                if (fault == "truncated")
                    return ExternalGlTestHandler.Json(new { Journals = Array.Empty<object>(), HasMore = true });
                if (fault == "precision-loss")
                    return request.RequestUri.Query.Contains("offset=0", StringComparison.Ordinal)
                        ? ExternalGlTestHandler.Json(new
                        {
                            Journals = new[]
                        {
                            new { JournalID = "loss", JournalNumber = 1, JournalDate = "2026-01-02", JournalLines = new[]
                            {
                                new { JournalLineID = "1", AccountID = "cash", NetAmount = "100.250000000000000000000000000000001" },
                                new { JournalLineID = "2", AccountID = "capital", NetAmount = "-100.25" }
                            } }
                        }
                        })
                        : ExternalGlTestHandler.Json(new { Journals = Array.Empty<object>() });
                if (fault == "missing-collection")
                    return ExternalGlTestHandler.Raw("{}");
                if (fault == "malformed-amount" || fault == "unbalanced-journal")
                    return ExternalGlTestHandler.Json(new
                    {
                        Journals = new[] { new
                    {
                        JournalID = "bad", JournalNumber = 1, JournalDate = "2026-01-02",
                        JournalLines = new[] { new { JournalLineID = "1", AccountID = "cash", NetAmount = fault == "malformed-amount" ? "NaN" : "1.00" } }
                    } }
                    });
                if (fault == "repeated-page")
                    return ExternalGlTestData.Respond(new HttpRequestMessage(HttpMethod.Get, "https://api.xero.com/api.xro/2.0/Journals?offset=0"), body);
            }
            if (id == "netsuite" && body.Contains("FROM account WHERE", StringComparison.Ordinal))
                return fault switch
                {
                    "wrong-offset" => ExternalGlTestHandler.Page([], offset: 1000),
                    "missing-total" => ExternalGlTestHandler.Json(new { offset = 0, count = 0, hasMore = false, items = Array.Empty<object>() }),
                    "wrong-total" => ExternalGlTestHandler.Json(new { offset = 0, count = 0, hasMore = false, totalResults = 5, items = Array.Empty<object>() }),
                    "short-page-with-more" => ExternalGlTestHandler.Page([], more: true, total: 1),
                    "missing-collection" => ExternalGlTestHandler.Raw("{}"),
                    _ => ExternalGlTestData.Respond(request, body)
                };
            if (id == "netsuite" && fault == "malformed-amount" && body.Contains("AS balance", StringComparison.Ordinal))
                return ExternalGlTestHandler.Page([new { accountid = "cash", balance = "1,not-a-number" }]);
            return ExternalGlTestData.Respond(request, body);
        });
        using var client = new HttpClient(handler);
        var provider = ExternalGlTestData.Provider(id, store, client);
        await provider.Invoking(p => p.ImportAsync(ExternalGlTestData.Request(id))).Should().ThrowAsync<InvalidOperationException>();
        store.Verifications.Should().ContainSingle().Which.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("wrong-date")]
    [InlineData("partial")]
    [InlineData("cash-basis")]
    [InlineData("wrong-currency")]
    [InlineData("wrong-total")]
    [InlineData("rounded-amount")]
    [InlineData("unknown-row")]
    public async Task Xero_HonorsSuppliedScopeAndGrossControls(string scenario)
    {
        var store = new ExternalGlTestStore("xero");
        using var handler = new ExternalGlTestHandler((request, body) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("TrialBalance", StringComparison.Ordinal))
                return ExternalGlTestData.Respond(request, body);
            static object[] Cells(params string[] values) => values.Select(value => new { Value = value }).ToArray();
            var debit = scenario == "rounded-amount" ? "100.250000000000000000000000000000001" : "100.25";
            return ExternalGlTestHandler.Json(new
            {
                Reports = new[] { new
            {
                ReportType = "TrialBalance",
                ReportTitles = new[] { "Trial Balance", "Fund", scenario == "wrong-date" ? "As at 30 January 2026" : "As at 31 January 2026" },
                Truncated = scenario == "partial", ReportBasis = scenario == "cash-basis" ? "Cash" : "Accrual",
                Currency = scenario == "wrong-currency" ? "CAD" : "USD",
                Rows = new object[]
                {
                    new { RowType = "Header", Cells = Cells("Account", "Debit", "Credit", "YTD Debit", "YTD Credit") },
                    new { RowType = "Section", Rows = new[]
                    {
                        ExternalGlTestData.XeroBalance("cash", debit, ""),
                        ExternalGlTestData.XeroBalance("capital", "", "100.25")
                    } },
                    new { RowType = scenario == "unknown-row" ? "Other" : "SummaryRow",
                        Cells = Cells("Total", "", "", scenario == "wrong-total" ? "200.25" : "100.25", "100.25") }
                }
            } }
            });
        });
        using var client = new HttpClient(handler);
        var provider = ExternalGlTestData.Provider("xero", store, client);
        var read = () => provider.ImportAsync(ExternalGlTestData.Request("xero"));
        if (scenario == "complete")
            (await read()).Summary.JournalCoverage!.JournalCount.Should().Be(1);
        else
            await read.Should().ThrowAsync<InvalidOperationException>();
        store.Verifications.Should().ContainSingle().Which.Success.Should().Be(scenario == "complete");
    }

    [Theory]
    [InlineData("SubsidiaryId")]
    [InlineData("AccountingBookId")]
    public async Task NetSuite_CompanyAloneCannotIdentifyABookOrSubsidiary(string field)
    {
        var store = new ExternalGlTestStore("netsuite");
        using var handler = new ExternalGlTestHandler(ExternalGlTestData.Respond);
        using var client = new HttpClient(handler);
        var adapter = ExternalGlTestData.Provider("netsuite", store, client);
        var service = new AccountingSystemIntegrationService([adapter]);
        var before = await service.CurrentConnectionIdAsync("netsuite", default);
        before.Should().HaveLength(64);
        var selected = store.Values[field];
        var metadata = await adapter.GetConnectionMetadataAsync();
        store.Values[field] = "5";
        (await adapter.GetConnectionMetadataAsync()).CompanyId.Should().Be(metadata.CompanyId);
        (await service.CurrentConnectionIdAsync("netsuite", default)).Should().NotBe(before);
        store.Values.Remove(field);
        (await service.CurrentConnectionIdAsync("netsuite", default)).Should().BeNull();
        store.Values[field] = selected;
        (await service.CurrentConnectionIdAsync("netsuite", default)).Should().Be(before);
    }

    [Theory]
    [InlineData("xero", "unbalanced")]
    [InlineData("netsuite", "unbalanced")]
    [InlineData("xero", "negative")]
    [InlineData("xero", "both-sided")]
    public async Task InvalidTrialBalance_FailsWithoutRetainingSuccessfulEvidence(string id, string fault)
    {
        var store = new ExternalGlTestStore(id);
        using var handler = new ExternalGlTestHandler((request, body) =>
        {
            if (id == "netsuite" && body.Contains("AS balance", StringComparison.Ordinal))
                return ExternalGlTestHandler.Page([ExternalGlTestData.NetSuiteBalance("cash", 100.25m)]);
            if (request.RequestUri!.AbsolutePath.EndsWith("TrialBalance", StringComparison.Ordinal))
            {
                var rows = fault switch
                {
                    "negative" => new[] { ExternalGlTestData.XeroBalance("cash", "-100.25", ""), ExternalGlTestData.XeroBalance("capital", "", "-100.25") },
                    "both-sided" => new[] { ExternalGlTestData.XeroBalance("cash", "101.25", "1.00"), ExternalGlTestData.XeroBalance("capital", "", "100.25") },
                    _ => new[] { ExternalGlTestData.XeroBalance("cash", "100.25", "") }
                };
                return ExternalGlTestHandler.Json(new
                {
                    Reports = new[] { new { ReportType = "TrialBalance", Rows = new object[]
                    {
                        new { RowType = "Header", Cells = new[] { "Account", "Debit", "Credit", "YTD Debit", "YTD Credit" }.Select(v => new { Value = v }) },
                        new { RowType = "Section", Rows = rows }
                    } } }
                });
            }
            return ExternalGlTestData.Respond(request, body);
        });
        using var client = new HttpClient(handler);
        await ExternalGlTestData.Provider(id, store, client).Invoking(p => p.ImportAsync(ExternalGlTestData.Request(id)))
            .Should().ThrowAsync<InvalidOperationException>();
        store.Verifications.Should().ContainSingle().Which.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData("Income", "-10.00")]
    [InlineData("Expense", "10.00")]
    [InlineData("OthIncome", "-10.00")]
    [InlineData("OthExpense", "10.00")]
    [InlineData("COGS", "10.00")]
    public async Task NetSuite_PriorYearProfitAndLossBalancesAreNormalizedWithoutLosingCurrentActivity(string accountType, string balance)
    {
        var prior = decimal.Parse(balance, System.Globalization.CultureInfo.InvariantCulture);
        var store = new ExternalGlTestStore("netsuite");
        using var handler = new ExternalGlTestHandler((request, body) =>
        {
            if (body.Contains("FROM account WHERE", StringComparison.Ordinal))
                return ExternalGlTestHandler.Page([
                    ExternalGlTestData.NetSuiteAccount("cash", "Bank"),
                    ExternalGlTestData.NetSuiteAccount("capital", "Equity"),
                    ExternalGlTestData.NetSuiteAccount("retained", "Equity", "RetEarnings"),
                    ExternalGlTestData.NetSuiteAccount("pnl", accountType)]);
            if (body.Contains("AS prioryearbalance", StringComparison.Ordinal))
                return ExternalGlTestHandler.Page([
                    ExternalGlTestData.NetSuiteBalance("cash", -prior - 3m),
                    ExternalGlTestData.NetSuiteBalance("pnl", prior + 3m, prior)]);
            return ExternalGlTestData.Respond(request, body);
        });
        using var client = new HttpClient(handler);
        var detail = await ExternalGlTestData.Provider("netsuite", store, client).ImportAsync(ExternalGlTestData.Request("netsuite"));
        detail.TrialBalance.Single(b => b.ExternalAccountId == "pnl").Debit.Should().Be(3m);
        var retained = detail.TrialBalance.Single(b => b.ExternalAccountId == "retained");
        (retained.Debit - retained.Credit).Should().Be(prior);
        detail.TrialBalance.Sum(b => b.Debit - b.Credit).Should().Be(0m);
        store.Verifications.Should().ContainSingle().Which.Success.Should().BeTrue();
        var balanceRequest = handler.Requests.Should().ContainSingle(r => r.Body.Contains("AS prioryearbalance", StringComparison.Ordinal)).Which;
        using var document = JsonDocument.Parse(balanceRequest.Body);
        var query = document.RootElement.GetProperty("q").GetString()!;
        query.Should().Contain("t.trandate < TO_DATE('2026-01-01', 'YYYY-MM-DD')");
        query.Should().Contain("tl.subsidiary = 2").And.Contain("al.accountingbook = 1");
        query.Should().Contain("AS balance");
    }

    [Fact]
    public async Task NetSuite_OffsettingPriorYearAccountsAreBothNormalized()
    {
        var store = new ExternalGlTestStore("netsuite");
        using var handler = new ExternalGlTestHandler((request, body) =>
        {
            if (body.Contains("FROM account WHERE", StringComparison.Ordinal))
                return ExternalGlTestHandler.Page([
                    ExternalGlTestData.NetSuiteAccount("cash", "Bank"),
                    ExternalGlTestData.NetSuiteAccount("capital", "Equity"),
                    ExternalGlTestData.NetSuiteAccount("retained", "Equity", "RetEarnings"),
                    ExternalGlTestData.NetSuiteAccount("income", "Income"),
                    ExternalGlTestData.NetSuiteAccount("expense", "Expense")]);
            if (body.Contains("AS prioryearbalance", StringComparison.Ordinal))
                return ExternalGlTestHandler.Page([
                    ExternalGlTestData.NetSuiteBalance("income", -120m, -100m),
                    ExternalGlTestData.NetSuiteBalance("expense", 120m, 100m)]);
            return ExternalGlTestData.Respond(request, body);
        });
        using var client = new HttpClient(handler);
        var detail = await ExternalGlTestData.Provider("netsuite", store, client).ImportAsync(ExternalGlTestData.Request("netsuite"));
        detail.TrialBalance.Single(b => b.ExternalAccountId == "income").Credit.Should().Be(20m);
        detail.TrialBalance.Single(b => b.ExternalAccountId == "expense").Debit.Should().Be(20m);
        detail.TrialBalance.Should().HaveCount(2);
        store.Verifications.Should().ContainSingle().Which.Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(1003)]
    [InlineData(1004)]
    public async Task NetSuite_PaginatesAccountsWithoutFollowingResponseLinks(int initialTotal)
    {
        var store = new ExternalGlTestStore("netsuite");
        using var handler = new ExternalGlTestHandler((request, body) =>
        {
            if (body.Contains("FROM account WHERE", StringComparison.Ordinal))
            {
                if (request.RequestUri!.Query.Contains("offset=0", StringComparison.Ordinal))
                    return ExternalGlTestHandler.Page(Enumerable.Range(0, 1000).Select(i => (object)new
                    {
                        id = $"extra-{i}",
                        acctnumber = $"A{i}",
                        acctname = $"Account {i}",
                        accttype = "Bank",
                        isinactive = "F",
                        specialaccounttype = "NONE"
                    }).ToArray(), more: true, total: initialTotal);
                using var original = ExternalGlTestData.Respond(request, body);
                using var doc = JsonDocument.Parse(original.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                return ExternalGlTestHandler.Page(doc.RootElement.GetProperty("items").EnumerateArray().Select(x => (object)x.Clone()).ToArray(), offset: 1000);
            }
            return ExternalGlTestData.Respond(request, body);
        });
        using var client = new HttpClient(handler);
        var provider = ExternalGlTestData.Provider("netsuite", store, client);
        var read = () => provider.ImportAsync(ExternalGlTestData.Request("netsuite"));
        if (initialTotal == 1003)
            (await read()).ChartAccounts.Should().HaveCount(1003);
        else
            await read.Should().ThrowAsync<InvalidOperationException>("the reported population changed between pages");
        handler.Requests.Should().Contain(r => r.Uri.Query == "?limit=1000&offset=1000");
    }

    [Theory]
    [InlineData("AccountId", "attacker.example/path")]
    [InlineData("SubsidiaryId", "2 OR 1=1")]
    [InlineData("AccountingBookId", "0")]
    public async Task NetSuite_InvalidHostAndQueryScopeNeverReachNetwork(string field, string value)
    {
        var store = new ExternalGlTestStore("netsuite");
        store.Values[field] = value;
        using var handler = new ExternalGlTestHandler(ExternalGlTestData.Respond);
        using var client = new HttpClient(handler);
        await ExternalGlTestData.Provider("netsuite", store, client).Invoking(p => p.ImportAsync(ExternalGlTestData.Request("netsuite")))
            .Should().ThrowAsync<InvalidOperationException>();
        handler.Requests.Should().BeEmpty();
    }
}
