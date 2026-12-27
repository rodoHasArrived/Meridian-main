using System.Text;
using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewTransferTests
{
    private static AccountingSystemImportDetailDto Empty(AccountingSystemImportDetailDto source) => source with
    {
        Summary = source.Summary with { JournalEntryCount = 0 },
        JournalEntries = [],
        TrialBalance = source.TrialBalance.Select(line => line with { Debit = 0m, Credit = 0m }).ToArray()
    };

    internal static async Task<ExternalGlReviewExportDto> PrepareAsync(ExternalGlReviewFixture f, bool split = false)
    {
        var period = f.Period(1);
        if (split)
        {
            var original = f.Journals[period.PeriodId].Single();
            var entry = original.Entry;
            f.Journals[period.PeriodId][0] = original with
            {
                Entry = new(entry.JournalEntryId, entry.Timestamp, entry.Description,
                    [new(Guid.NewGuid(), entry.JournalEntryId, entry.Timestamp, entry.Lines[0].Account, 100m, 0m, entry.Description),
                        new(Guid.NewGuid(), entry.JournalEntryId, entry.Timestamp, entry.Lines[0].Account, 25.34m, 0m, entry.Description),
                        entry.Lines[1]], entry.Metadata)
            };
        }
        f.Provider.Transform = Empty;
        var draft = await f.DraftRequestAsync();
        await f.CertifyAsync(draft);
        var run = await f.Review.StartAsync(f.Scope, new("transfer", [new(period.PeriodId, draft.ChartRevisionId)]), "maker");
        return await f.Review.PrepareExportAsync(f.Scope, new(run.RunId, period.PeriodId,
            [f.Journals[period.PeriodId].Single().Entry.JournalEntryId], ["support:1"]), "maker");
    }

    internal static async Task<ExternalGlReviewExportDto> ApproveAsync(ExternalGlReviewFixture f, ExternalGlReviewExportDto package)
        => await f.Review.ApproveExportAsync(f.Scope, new(package.PackageId, package.FileHash, "approval:1"), "checker");

    internal static async Task<string> ReimportAsync(ExternalGlReviewFixture f, ExternalGlReviewExportDto package, string scenario)
    {
        var document = package.Documents.Single();
        f.Provider.Transform = source =>
        {
            var journal = source.JournalEntries.Single() with { Description = document.Reference };
            AccountingSystemJournalEntryDto[] entries = scenario switch
            {
                "Missing" => [journal with { Description = document.Reference + "0" }],
                "Duplicate" => [journal, journal with { ExternalJournalEntryId = "extra" }],
                "Unbalanced" => [journal with { Lines = [journal.Lines[0]] }],
                "Partial" => [journal],
                "RepairedSplit" => [journal with { Lines = [journal.Lines[0] with { Debit = 100m },
                    journal.Lines[0] with { Debit = 25.34m, ExternalLineId = "split" }, journal.Lines[1]] }],
                "Amended" => [journal with { AccountingDate = journal.AccountingDate.AddDays(1) }],
                "Dimensions" => [journal with { Lines = [journal.Lines[0] with { ProviderDimensions = new Dictionary<string, string> { ["class"] = "unexpected" } }, journal.Lines[1]] }],
                _ => [journal with { Lines = journal.Lines.Reverse().ToArray() }]
            };
            return source with
            {
                Summary = source.Summary with { JournalEntryCount = entries.Length },
                JournalEntries = entries,
                TrialBalance = scenario == "Residual" ? source.TrialBalance.Select(r =>
                    r with { Debit = r.Debit * 2, Credit = r.Credit * 2 }).ToArray() : source.TrialBalance
            };
        };
        await f.Integration.ImportAsync(f.Provider.Request(f.Scope));
        return f.Integration.ReviewHistory(f.Scope).Revisions.First(r => r.Kind == "Import").RevisionId;
    }

    [Fact]
    public async Task Transfer_RequiresIndependentApprovalOfTheExactFileAndCanBeReproducedAfterRestart()
    {
        using var f = new ExternalGlReviewFixture();
        var package = await PrepareAsync(f);
        package.Debits.Should().Be(125.34m);
        package.Credits.Should().Be(125.34m);
        var early = () => f.Review.DownloadAsync(f.Scope, package.PackageId);
        await early.Should().ThrowAsync<InvalidOperationException>();
        var self = () => f.Review.ApproveExportAsync(f.Scope, new(package.PackageId, package.FileHash, "self"), "MAKER");
        await self.Should().ThrowAsync<InvalidOperationException>();
        var changed = () => f.Review.ApproveExportAsync(f.Scope, new(package.PackageId, "changed", "review"), "checker");
        await changed.Should().ThrowAsync<InvalidOperationException>();
        (await ApproveAsync(f, package)).Status.Should().Be("Approved");
        var contents = await f.Restart().DownloadAsync(f.Scope, package.PackageId);
        Sha256Digest.Compute(contents).Should().Be(package.FileHash);
        var text = Encoding.UTF8.GetString(contents);
        text.Should().Contain(package.Documents.Single().Reference).And.Contain("125.34").And.Contain("2026-01-01");
        text.Should().NotContain("sensitive-provider-status");
        text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(3);
        var again = await f.Review.PrepareExportAsync(f.Scope, new(package.RunId, package.PeriodId,
            [package.Documents.Single().JournalId], ["support:2"]), "maker");
        var duplicate = () => ApproveAsync(f, again);
        await duplicate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already belongs*");
        f.Review.ListTransfers(f.Scope with { TenantId = "other" }).Should().BeEmpty();
        var cross = () => f.Review.DownloadAsync(f.Scope with { CompanyId = "other" }, package.PackageId);
        await cross.Should().ThrowAsync<InvalidOperationException>();
        f.Provider.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("Missing", "Missing")]
    [InlineData("Partial", "Partial")]
    [InlineData("Duplicate", "Duplicate")]
    [InlineData("Amended", "Amended")]
    [InlineData("Dimensions", "Amended")]
    [InlineData("Residual", "Verified")]
    public async Task Verification_RequiresAPostApprovalImportExactLinesAndBalancedClosingEvidence(string scenario, string expected)
    {
        using var f = new ExternalGlReviewFixture();
        var package = await ApproveAsync(f, await PrepareAsync(f, split: scenario == "Partial"));
        var before = () => f.Review.VerifyAsync(f.Scope, new(package.PackageId, package.SourceRevisionId), "checker");
        await before.Should().ThrowAsync<InvalidOperationException>();
        var revision = await ReimportAsync(f, package, scenario);
        var failed = await f.Review.VerifyAsync(f.Scope, new(package.PackageId, revision), "operator");
        failed.Status.Should().Be("ReviewRequired");
        failed.Verification!.Journals.Single().Status.Should().Be(expected);
        var download = () => f.Review.DownloadAsync(f.Scope, package.PackageId);
        await download.Should().ThrowAsync<InvalidOperationException>();
        var repaired = await ReimportAsync(f, package, scenario == "Partial" ? "RepairedSplit" : "Verified");
        var stale = () => f.Review.VerifyAsync(f.Scope, new(package.PackageId, revision), "operator");
        await stale.Should().ThrowAsync<InvalidOperationException>();
        var final = await f.Review.VerifyAsync(f.Scope, new(package.PackageId, repaired), "operator");
        final.Status.Should().Be("Verified");
        final.Verification!.TrialBalanceReconciled.Should().BeTrue();
        (await f.Restart().VerifyAsync(f.Scope, new(package.PackageId, repaired), "operator")).Should().BeEquivalentTo(final);
        f.Restart().VerificationHistory(f.Scope, package.PackageId).Select(v => v.Status).Should().Equal("Verified", "ReviewRequired");
    }

    [Fact]
    public async Task UnbalancedReimport_IsRejectedBeforeItCanReplaceUsableEvidence()
    {
        using var f = new ExternalGlReviewFixture();
        var approved = await ApproveAsync(f, await PrepareAsync(f));
        var malformed = () => ReimportAsync(f, approved, "Unbalanced");
        await malformed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unbalanced journal*");
        f.Integration.ReviewHistory(f.Scope).Revisions.Single().RevisionId.Should().Be(approved.SourceRevisionId);
        f.Restart().VerificationHistory(f.Scope, approved.PackageId).Should().BeEmpty();
    }

    [Fact]
    public async Task NewLedgerActivity_RequiresNewComparisonButCanVerifyTheOriginalDocuments()
    {
        using var f = new ExternalGlReviewFixture();
        var package = await ApproveAsync(f, await PrepareAsync(f));
        var period = f.Periods.Single();
        f.Journals[period.PeriodId].Add(ExternalGlReviewFixture.Entry(period, 4.5m, "Bank", "Capital", 2));
        f.Provider.Transform = source =>
        {
            var original = source.JournalEntries[0] with { Description = package.Documents.Single().Reference };
            var later = original with
            {
                ExternalJournalEntryId = "journal-2",
                Description = "Independent posting",
                TotalDebits = 4.5m,
                TotalCredits = 4.5m,
                Lines = [original.Lines[0] with { Debit = 4.5m }, original.Lines[1] with { Credit = 4.5m }]
            };
            return source with
            {
                Summary = source.Summary with { JournalEntryCount = 2 },
                JournalEntries = [original, later],
                TrialBalance = [source.TrialBalance[0] with { Debit = 129.84m }, source.TrialBalance[1] with { Credit = 129.84m }]
            };
        };
        await f.Integration.ImportAsync(f.Provider.Request(f.Scope));
        var revision = f.Integration.ReviewHistory(f.Scope).Revisions.First().RevisionId;
        var verify = () => f.Review.VerifyAsync(f.Scope, new(package.PackageId, revision), "operator");
        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Ledger activity changed*");
        var run = await f.Review.StartAsync(f.Scope, new("updated", [new(period.PeriodId, revision)]), "operator");
        run.Periods.Single().Comparison!.IsReconciled.Should().BeTrue();
        var result = await verify();
        result.Status.Should().Be("Verified");
        result.FileHash.Should().Be(package.FileHash);
        result.Verification!.LedgerRevision.Should().Be(run.Periods.Single().LedgerRevision).And.NotBe(package.LedgerRevision);
    }

    [Theory]
    [InlineData("ledger")]
    [InlineData("source")]
    [InlineData("company")]
    public async Task ApprovedDownloads_RecheckJournalRevisionCompanyAndRetainedSource(string drift)
    {
        using var f = new ExternalGlReviewFixture();
        var approved = await ApproveAsync(f, await PrepareAsync(f));
        if (drift == "ledger")
            f.Journals[approved.PeriodId].Clear();
        else if (drift == "company")
            f.Provider.ExternalCompany = "replacement";
        else
            await f.Integration.ImportAsync(f.Provider.Request(f.Scope));
        var changed = () => f.Review.DownloadAsync(f.Scope, approved.PackageId);
        await changed.Should().ThrowAsync<InvalidOperationException>();
    }
}
