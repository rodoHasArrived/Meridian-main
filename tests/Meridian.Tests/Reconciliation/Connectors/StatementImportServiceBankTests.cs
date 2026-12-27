using System.Text;
using FluentAssertions;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Xunit;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class StatementImportServiceTests
{
    [Fact]
    public async Task BankProfile_RemappingOnlyBalancePreservesBothReviewsAndOriginalEvidence()
    {
        var profile = StatementBuiltInProfiles.All.Single(p => p.ProfileId == StatementBuiltInProfiles.BankCsvV1ProfileId)
            with
        { ProfileId = "local-bank", IsBuiltIn = false };
        await _catalog.UpsertAsync(profile);
        const string csv = """
            transaction_date,amount,currency,transaction_type,description,closing_balance,alternate_balance,statement_date
            2026-06-30,5.50,USD,ach,Deposit,100.00,105.50,2026-06-30
            """;
        var document = new StatementSourceDocument("bank.csv", Encoding.UTF8.GetBytes(csv), profile.ProfileId, "FUND-A");
        var request = CommitRequest(document) with
        {
            TenantId = "tenant",
            CompanyId = "company",
            SourceKind = "custodian",
            AccountingScope = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), new(2026, 6, 30))
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request));
        var firstReview = await _service.PreviewReviewAsync(request);
        firstReview.BankStatement!.ClosingBalance.Should().Be(100m);
        var first = await _service.CommitAsync(request with { ReviewId = firstReview.ReviewId });
        var sidecar = Path.Combine(_root, first.RetainedCanonicalEvidencePath!);
        var original = await File.ReadAllBytesAsync(sidecar);

        await _catalog.UpsertAsync(profile with
        {
            Csv = profile.Csv! with { Bank = profile.Csv.Bank! with { Version = 2 } },
            Fields = profile.Fields.Select(f => f.CanonicalField == "RunningBalance"
                ? f with { SourceColumn = "alternate_balance" } : f).ToArray()
        });
        var nextReview = await _service.PreviewReviewAsync(request);
        nextReview.ReviewId.Should().NotBe(firstReview.ReviewId);
        nextReview.BankStatement!.ClosingBalance.Should().Be(105.50m);
        var next = await _service.CommitAsync(request with { ReviewId = nextReview.ReviewId });
        next.RetainedCanonicalEvidencePath.Should().NotBeNullOrWhiteSpace().And.NotBe(first.RetainedCanonicalEvidencePath);
        (await File.ReadAllBytesAsync(sidecar)).Should().Equal(original);
        var evidence = await new StatementCanonicalEvidenceReader(_root).ListAsync();
        evidence.Select(item => item.Artifact.BankStatement!.ClosingBalance).Should().BeEquivalentTo(new decimal?[] { 100m, 105.50m });
    }

    [Fact]
    public async Task BankStatementImport_EvidenceReaderLocatesReviewKeyedRetainedDirectory()
    {
        var profile = StatementBuiltInProfiles.All.Single(p => p.ProfileId == StatementBuiltInProfiles.BankCsvV1ProfileId)
            with
        { ProfileId = "local-bank-coverage", IsBuiltIn = false };
        await _catalog.UpsertAsync(profile);
        const string csv = """
            transaction_date,amount,currency,transaction_type,description,closing_balance,alternate_balance,statement_date
            2026-06-30,5.50,USD,ach,Deposit,100.00,105.50,2026-06-30
            """;
        var document = new StatementSourceDocument("bank.csv", Encoding.UTF8.GetBytes(csv), profile.ProfileId, "FUND-A");
        var request = CommitRequest(document) with
        {
            TenantId = "tenant",
            CompanyId = "company",
            SourceKind = "custodian",
            AccountingScope = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), new(2026, 6, 30))
        };
        var review = await _service.PreviewReviewAsync(request);
        var committed = await _service.CommitAsync(request with { ReviewId = review.ReviewId });
        var import = (await _workflow.ListImportsAsync()).Single(i => i.ImportId == committed.RunId);

        // Bank imports key the retained directory on a review-scoped owner digest, not the
        // fund-account key the reader can recompute.
        var fundAccountKey = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(
            import.FundAccountId.Trim().ToUpperInvariant())[..16];
        committed.RetainedCanonicalEvidencePath.Should().NotContain(fundAccountKey);

        var artifact = await new StatementCanonicalEvidenceReader(_root).ReadImportAsync(import, default);

        artifact.Should().NotBeNull("source coverage must find the retained evidence of a bank-statement import");
        artifact!.BankStatement!.ClosingBalance.Should().Be(100m);
    }

    [Theory]
    [InlineData("/data/reconciliation/statement-connector-imports/sc-aa-bb-0123456789abcdef0123456789abcdef/source/f.csv", "0123456789abcdef0123456789abcdef")]
    [InlineData(@"C:\data\reconciliation\statement-connector-imports\sc-aa-bb-0123456789abcdef\source\f.csv", "0123456789abcdef")]
    [InlineData("/data/reconciliation/statement-connector-imports/sc-aa-cc-0123456789abcdef/source/f.csv", null)]
    [InlineData("/data/reconciliation/statement-connector-imports/sc-aa-bb-../source/f.csv", null)]
    [InlineData("/data/reconciliation/statement-connector-imports/sc-aa-bb/source/f.csv", null)]
    [InlineData("/elsewhere/sc-aa-bb-0123456789abcdef/f.csv", null)]
    public void RetainedDirectoryFromSourcePath_AcceptsOnlyTheImportsOwnHashPrefixedDirectory(string sourcePath, string? ownerKey)
    {
        StatementCanonicalEvidenceReader.RetainedDirectoryFromSourcePath(sourcePath, "sc-aa-bb")
            .Should().Be(ownerKey is null ? null : $"sc-aa-bb-{ownerKey}");
    }
}
