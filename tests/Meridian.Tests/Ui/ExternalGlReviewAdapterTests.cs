using FluentAssertions;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;
using Meridian.Tests.DataIntegration.AccountingSystem;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewAdapterTests
{
    private static readonly QuickBooksOnlineConnection Company = new("", "", "", "company", "sandbox", null);

    [Theory]
    [InlineData("ok")]
    [InlineData("repeat")]
    [InlineData("gap")]
    [InlineData("truncated")]
    [InlineData("badAmount")]
    [InlineData("badSide")]
    public async Task QuickBooks_ForwardsTheExactJournalReferenceClassAndAmountsAndRejectsIncompletePages(string scenario)
    {
        var pages = 0;
        using var handler = new ExternalGlTestHandler((request, _) =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            if (query.Contains("from Account", StringComparison.Ordinal))
            {
                pages++;
                query.Should().Contain("startposition " + pages).And.Contain("maxresults 1000");
                var id = pages == 1 || scenario == "repeat" ? "1" : "2";
                var accounts = new[] { new { Id = id, Name = "Account " + id, AcctNum = id } };
                return ExternalGlTestHandler.Json(new
                {
                    QueryResponse = new
                    {
                        Account = scenario == "truncated" && pages == 2 ? [] : accounts,
                        startPosition = scenario == "gap" && pages == 2 ? 3 : pages,
                        totalCount = 2
                    }
                });
            }
            if (query.Contains("from JournalEntry", StringComparison.Ordinal))
            {
                var lines = new[]
                {
                    new { Id = "l1", Amount = "125.3499", JournalEntryLineDetail = new { AccountRef = new { value = "1" },
                        PostingType = scenario == "badSide" ? "Unknown" : "Debit", ClassRef = new { value = "desk" } } },
                    new { Id = "l2", Amount = "125.3499", JournalEntryLineDetail = new { AccountRef = new { value = "2" },
                        PostingType = "Credit", ClassRef = new { value = "desk" } } }
                };
                return ExternalGlTestHandler.Json(new
                {
                    QueryResponse = new
                    {
                        JournalEntry = new[] { new { Id = "j1", TxnDate = "2026-01-03", PrivateNote = "MRD-example", Line = lines } }
                    }
                });
            }
            return ExternalGlTestHandler.Json(new
            {
                Rows = new
                {
                    Row = new[] { new { ColData = new object[] { new { id = "1", value = "Total assets account" },
                    new { value = scenario == "badAmount" ? "broken" : "125.3499" }, new { value = "" } } } }
                }
            });
        });
        using var client = new HttpClient(handler);
        var read = () => new QuickBooksOnlineHttpClient(client).ReadCompanyEvidenceAsync(Company, "synthetic", ExternalGlTestData.Request("quickbooks"));
        if (scenario != "ok")
        {
            await read.Should().ThrowAsync<InvalidOperationException>();
            return;
        }
        var snapshot = await read();
        snapshot.ChartAccounts.Select(r => r.ExternalAccountId).Should().Equal("1", "2");
        snapshot.JournalEntries.Single().Description.Should().Be("MRD-example");
        snapshot.JournalEntries.Single().Lines[0].ProviderDimensions!["class"].Should().Be("desk");
        snapshot.JournalEntries.Single().TotalDebits.Should().Be(125.3499m);
        snapshot.TrialBalance.Single().Debit.Should().Be(125.3499m);
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    [Theory]
    [InlineData("xero", "tracking:region")]
    [InlineData("netsuite", "department")]
    public async Task ProviderImports_PreserveTheReviewedDimensions(string id, string dimension)
    {
        using var handler = new ExternalGlTestHandler((request, body) =>
        {
            if (id == "xero" && request.RequestUri!.AbsolutePath.EndsWith("Journals", StringComparison.Ordinal)
                && request.RequestUri.Query.Contains("offset=0", StringComparison.Ordinal))
            {
                var tracking = new[] { new { TrackingCategoryID = "Region", TrackingOptionID = "west" } };
                var entry = new
                {
                    JournalID = "journal-7",
                    JournalNumber = 7,
                    JournalDate = "/Date(1767657600000+0000)/",
                    Reference = "MRD-example",
                    JournalLines = new[]
                    {
                        new { JournalLineID = "1", AccountID = "cash", NetAmount = 100.25m, TrackingCategories = tracking },
                        new { JournalLineID = "2", AccountID = "capital", NetAmount = -100.25m, TrackingCategories = tracking }
                    }
                };
                return ExternalGlTestHandler.Json(new { Journals = new[] { entry } });
            }
            if (id == "netsuite" && body.Contains("AS departmentid", StringComparison.Ordinal))
                return ExternalGlTestHandler.Page([
                    new { journalid = "7", accountingdate = "2026-01-06", lineid = "1", accountid = "cash", debit = "100.25", credit = "0", departmentid = "west" },
                    new { journalid = "7", accountingdate = "2026-01-06", lineid = "2", accountid = "capital", debit = "0", credit = "100.25", departmentid = "west" }
                ]);
            return ExternalGlTestData.Respond(request, body);
        });
        using var client = new HttpClient(handler);
        var provider = ExternalGlTestData.Provider(id, new ExternalGlTestStore(id), client);
        var result = await provider.ImportAsync(ExternalGlTestData.Request(id));
        result.JournalEntries.Single().Lines.Should().OnlyContain(l => l.ProviderDimensions![dimension] == "west");
        result.Summary.ReviewWarnings.Should().BeEmpty();
    }
}
