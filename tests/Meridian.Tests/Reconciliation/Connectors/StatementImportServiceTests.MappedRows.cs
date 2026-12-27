using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class StatementImportServiceTests
{
    [Fact]
    public async Task EquivalentCashMovements_PreserveCanonicalValuesAndSeparateSourceEvidence()
    {
        var csv = new StatementSourceDocument("movement.csv", """
            account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId
            FUND-A-CASH,,0,0,50000.00,trade,2026-06-03,,usd,,B1-20260603-1
            """u8.ToArray());
        var ofx = FixtureDocument("ofx-102-bank.ofx");
        var csvResult = await ParseAndReplayAsync(csv);
        var ofxResult = await ParseAndReplayAsync(ofx);
        var movement = csvResult.Records.Should().ContainSingle().Subject;
        movement.Kind.Should().Be(StatementRecordKind.Transaction);
        movement.CashAmount.Should().Be(50000m);
        movement.Currency.Should().Be("USD");
        movement.TradeDate.Should().Be(new DateOnly(2026, 6, 3));
        movement.Should().BeEquivalentTo(ofxResult.Records.Single(record => record.ExternalTransactionId == "B1-20260603-1"));
        csvResult.ExecutedMappingFingerprint.Should().NotBe(ofxResult.ExecutedMappingFingerprint);
        csvResult.Fingerprint.Sha256.Should().NotBe(ofxResult.Fingerprint.Sha256);
        (await _workflow.ListImportsAsync()).Should().BeEmpty();

        async Task<StatementParseResult> ParseAndReplayAsync(StatementSourceDocument source)
        {
            var parser = _registry.Detect(source)!;
            var parsed = await parser.ParseAsync(source);
            parsed.HasErrors.Should().BeFalse(string.Join(", ", parsed.Issues.Select(issue => issue.Code)));
            parsed.Fingerprint.Sha256.Should().Be(Sha256Digest.Compute(source.Content.Span));
            var profile = await _catalog.FindAsync(parsed.ProfileId);
            parsed.ExecutedMappingFingerprint.Should().Be(
                StatementMappingExecutionEvidence.ForProfile(parser.Descriptor.ConnectorId, profile!));
            var replay = await parser.ParseAsync(source);
            replay.Should().BeEquivalentTo(parsed, options => options.WithStrictOrdering());
            return parsed;
        }
    }

    [Fact]
    public async Task LiveMappingRevision_AffectsTheNextParseButNotAStartupSnapshotOrPriorEvidence()
    {
        var template = await _catalog.FindAsync(StatementMappingProfileRegistry.CanonicalCsvV1ProfileId);
        var profile = await _catalog.UpsertAsync(template! with
        {
            ProfileId = "current-custodian-v1",
            DisplayName = "Current custodian",
            IsBuiltIn = false
        });
        var startup = await _catalog.BuildRegistryAsync();
        var csv = FixtureDocument("csv-mixed-kinds.csv", profile.ProfileId);
        var parser = _registry.Resolve(CsvStatementConnector.ConnectorId);
        var first = await parser.ParseAsync(csv);
        first.HasErrors.Should().BeFalse();
        first.Records[0].Kind.Should().Be(StatementRecordKind.Transaction);

        var revision = await _catalog.UpsertAsync(profile with
        {
            ActivityCodes = profile.ActivityCodes.Select(code => code.SourceCode == "buy"
                ? code with { CanonicalActivityType = "fee" } : code).ToArray()
        });
        var second = await parser.ParseAsync(csv);
        second.HasErrors.Should().BeFalse();
        second.Records[0].Kind.Should().Be(StatementRecordKind.Fee);
        second.Fingerprint.Should().BeEquivalentTo(first.Fingerprint);
        second.ExecutedMappingFingerprint.Should().Be(StatementMappingExecutionEvidence.ForProfile(
            CsvStatementConnector.ConnectorId, revision));
        first.ExecutedMappingFingerprint.Should().Be(StatementMappingExecutionEvidence.ForProfile(
            CsvStatementConnector.ConnectorId, profile)).And.NotBe(second.ExecutedMappingFingerprint);
        startup.Resolve(profile.ProfileId).MapActivityType("BUY").Should().Be("trade");
        (await _catalog.BuildRegistryAsync()).Resolve(profile.ProfileId).MapActivityType("BUY").Should().Be("fee");
    }

    [Theory]
    [InlineData("csv-mixed-kinds.csv", StatementBuiltInProfiles.OfxBankV1ProfileId)]
    [InlineData("ofx-102-bank.ofx", StatementMappingProfileRegistry.CanonicalCsvV1ProfileId)]
    public async Task MappedRows_RefuseWrongProfilesAndRespectCancellationBeforeCommit(string file, string wrongFormat)
    {
        var document = FixtureDocument(file);
        var parser = _registry.Detect(document)!;
        foreach (var (id, code) in new[] { (wrongFormat, "PROFILE_FORMAT_MISMATCH"), ("missing-profile", "PROFILE_NOT_FOUND") })
        {
            var source = document with { MappingProfileId = id };
            var refused = await parser.ParseAsync(source);
            refused.Issues.Should().ContainSingle(issue => issue.Code == code);
            refused.Records.Should().BeEmpty();
            await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(source)));
        }

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parser.ParseAsync(document, cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.CommitAsync(CommitRequest(document), cancel.Token));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }
}
