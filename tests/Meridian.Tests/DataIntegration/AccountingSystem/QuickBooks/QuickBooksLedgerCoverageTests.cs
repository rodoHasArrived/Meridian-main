using FluentAssertions;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;

namespace Meridian.Tests.DataIntegration.AccountingSystem.QuickBooks;

public sealed class QuickBooksLedgerCoverageTests
{
    private static readonly QuickBooksOnlineConnection Company = new("", "", "", "company", "sandbox", null);

    [Fact]
    public async Task LedgerPreservesOffsettingNonManualActivityAndCountsManualJournalExactlyOnce()
    {
        using var handler = Reports("ok");
        using var client = new HttpClient(handler);
        var result = await new QuickBooksOnlineHttpClient(client).ReadCompanyEvidenceAsync(
            Company, "synthetic", ExternalGlTestData.Request("quickbooks"));
        result.JournalEntries.Select(j => j.ExternalJournalEntryId).Should().BeEquivalentTo("je", "gl:invoice", "gl:credit");
        result.JournalEntries.Single(j => j.ExternalJournalEntryId == "je").Description.Should().Be("MRD-manual");
        result.JournalEntries.SelectMany(j => j.Lines).Should().OnlyContain(l => l.Currency == "CAD");
        result.TrialBalance.Sum(l => l.Debit).Should().Be(100m);
        result.ChartAccounts.Should().OnlyContain(a => a.Currency == "CAD");
        var coverage = result.JournalCoverage!;
        coverage.Source.Should().Be("quickbooks:general-ledger:v1");
        coverage.JournalCount.Should().Be(3);
        coverage.LineCount.Should().Be(6);
        coverage.TotalDebits.Should().Be(146.012m);
        coverage.TotalCredits.Should().Be(146.012m);
        handler.Requests.Should().ContainSingle(r => r.Uri.AbsolutePath.EndsWith("GeneralLedger") &&
            r.Uri.Query.Contains("accounting_method=Accrual") && r.Method == HttpMethod.Get && r.Authorization == "Bearer");
    }

    [Theory]
    [InlineData("wrong-period")]
    [InlineData("wrong-start")]
    [InlineData("cash-basis")]
    [InlineData("missing-currency")]
    [InlineData("unknown-currency")]
    [InlineData("wrong-currency")]
    [InlineData("minor-unit")]
    [InlineData("unknown-account")]
    [InlineData("missing-ledger-id")]
    [InlineData("short-trial-row")]
    [InlineData("short-ledger-row")]
    [InlineData("missing-ledger-total")]
    [InlineData("wrong-trial-total")]
    [InlineData("missing-ledger-detail")]
    [InlineData("truncated")]
    [InlineData("unbalanced")]
    [InlineData("page-count")]
    [InlineData("more-records")]
    [InlineData("missing-page")]
    [InlineData("malformed-more")]
    [InlineData("contradictory-more")]
    [InlineData("contradictory-last")]
    [InlineData("truncated-option")]
    [InlineData("ambiguous-date")]
    [InlineData("missing-value")]
    [InlineData("misgrouped-number")]
    [InlineData("rounded-amount")]
    [InlineData("missing-dimension-column")]
    [InlineData("manual-changed")]
    [InlineData("manual-omitted")]
    [InlineData("manual-dimension-changed")]
    public async Task PartialOrContradictoryReportsAreNeverCertified(string scenario)
    {
        using var handler = Reports(scenario);
        using var client = new HttpClient(handler);
        var read = () => new QuickBooksOnlineHttpClient(client).ReadCompanyEvidenceAsync(
            Company, "synthetic", ExternalGlTestData.Request("quickbooks"));
        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    private static ExternalGlTestHandler Reports(string scenario) => new((request, _) =>
    {
        var query = Uri.UnescapeDataString(request.RequestUri!.Query);
        if (query.Contains("from Account", StringComparison.Ordinal))
            return ExternalGlTestHandler.Json(new
            {
                QueryResponse = new
                {
                    Account = new[]
            {
                new { Id = "1", Name = "Accounts receivable" }, new { Id = "2", Name = "Income" }
            }
                }
            });
        if (query.Contains("from JournalEntry", StringComparison.Ordinal))
        {
            if (scenario == "missing-page")
                return ExternalGlTestHandler.Json(new { QueryResponse = new { hasMore = true } });
            var amount = scenario == "manual-changed" ? 101m : 100m;
            var line = new[]
            {
                new { Id = "l1", Amount = amount, JournalEntryLineDetail = new { AccountRef = new { value = "1" }, PostingType = "Debit" } },
                new { Id = "l2", Amount = amount, JournalEntryLineDetail = new { AccountRef = new { value = "2" }, PostingType = "Credit" } }
            };
            var page = new Dictionary<string, object>
            {
                ["maxResults"] = scenario == "page-count" ? 2 : 1,
                ["hasMore"] = scenario == "malformed-more" ? "unknown" : scenario is "more-records" or "contradictory-more",
                ["JournalEntry"] = new[] { new { Id = "je", TxnDate = scenario == "ambiguous-date" ? "01/05/2026" : "2026-01-05",
                    PrivateNote = "MRD-manual", Line = line } }
            };
            if (scenario.StartsWith("contradictory-", StringComparison.Ordinal))
                page["totalCount"] = scenario == "contradictory-more" ? 1 : 2;
            return ExternalGlTestHandler.Json(new { QueryResponse = page });
        }

        var ledger = request.RequestUri.AbsolutePath.EndsWith("GeneralLedger", StringComparison.Ordinal);
        var header = new
        {
            ReportName = ledger ? "GeneralLedger" : "TrialBalance",
            ReportBasis = scenario == "cash-basis" ? "Cash" : "Accrual",
            StartPeriod = scenario == "wrong-start" ? "2025-12-01" : "2026-01-01",
            EndPeriod = scenario == "wrong-period" ? "2026-01-30" : "2026-01-31",
            Currency = scenario switch
            {
                "missing-currency" => null,
                "unknown-currency" => "ABC",
                "wrong-currency" when ledger => "USD",
                "minor-unit" => "GBp",
                _ => "CAD"
            },
            Option = new[] { new { Name = "HasMoreData", Value = ledger && scenario == "truncated-option" } },
            Truncated = ledger && scenario == "truncated"
        };
        static object Cell(string value, string? id = null) => new { value, id };
        static object Data(params object[] cells) => new { ColData = cells };
        static object Columns(params string[] keys) => new
        {
            Column = keys.Select(key => new { MetaData = new[] { new { Name = "ColKey", Value = key } } })
        };
        static object Total(object summary) => new { group = "GrandTotal", type = "Section", Summary = summary };
        if (!ledger)
        {
            var rows = new[]
            {
                scenario == "short-trial-row" ? Data(Cell("Receivable", "1")) : Data(Cell("Receivable", "1"), Cell("100"), Cell("")),
                Data(Cell("Income", "2"), scenario == "missing-value" ? new { } : Cell(""),
                    Cell(scenario switch
                    {
                        "misgrouped-number" => "1,00",
                        "rounded-amount" => "100.00000000000000000000000000000001",
                        _ => "100"
                    })),
                Total(Data(Cell("TOTAL"), Cell(scenario == "wrong-trial-total" ? "101" : "100"), Cell("100")))
            };
            return ExternalGlTestHandler.Json(new { Header = header, Columns = Columns("account", "debt_amt", "credit_amt"), Rows = new { Row = rows } });
        }

        object Account(string account, bool first)
        {
            var postings = new List<object>();
            object PostingRow(string name, string id, string amount, bool debit)
                => Data(Cell("2026-01-05"), Cell(name, id), Cell(debit ? amount : ""), Cell(debit ? "" : amount),
                    scenario == "manual-dimension-changed" && id == "je" ? Cell("East", "1") : Cell(""), Cell(""));
            if (scenario != "manual-omitted")
                postings.Add(PostingRow("Journal Entry", "je", "100", first));
            if (scenario != "missing-ledger-detail")
            {
                // Keep the whole ledger balanced while making the individual transactions one-sided.
                postings.Add(PostingRow("Invoice", scenario == "missing-ledger-id" ? "" : "invoice", "23.006", scenario == "unbalanced" || first));
                postings.Add(PostingRow("Credit Memo", "credit", "23.006", scenario != "unbalanced" && !first));
            }
            if (scenario == "short-ledger-row")
                postings.Add(Data(Cell("2026-01-06")));
            return new { type = "Section", Header = Data(Cell("Account", account)), Rows = new { Row = postings } };
        }

        var detail = new List<object> { Account(scenario == "unknown-account" ? "3" : "1", true), Account("2", false) };
        var gross = scenario == "manual-omitted" ? "46.012" : "146.012";
        if (scenario != "missing-ledger-total")
            detail.Add(Total(Data(Cell("TOTAL"), Cell(""), Cell(gross), Cell(gross), Cell(""), Cell(""))));
        return ExternalGlTestHandler.Json(new
        {
            Header = header,
            Columns = Columns("tx_date", "txn_type", "debt_amt", "credit_amt", "klass_name",
                scenario == "missing-dimension-column" ? "memo" : "dept_name"),
            Rows = new { Row = detail }
        });
    });
}
