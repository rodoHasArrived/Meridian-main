using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Tests.Extensibility;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;
using Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;
using Meridian.FinancialOperations.Reconciliation.Connectors.Camt;
using Meridian.FinancialOperations.Reconciliation.Connectors.IbFlex;
using Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class StatementImportServiceTests
{
    [Theory]
    [InlineData("csv-mixed-kinds.csv", "mapped.txt", CsvStatementConnector.ConnectorId)]
    [InlineData("ofx-102-bank.ofx", "statement.csv", OfxStatementConnector.ConnectorId)]
    [InlineData("ib-flex-sample.xml", "statement.ofx", IbFlexStatementConnector.ConnectorId)]
    [InlineData("alpaca-combined-snapshot.json", "snapshot.txt", AlpacaActivityStatementConnector.ConnectorId)]
    [InlineData("camt053-sample.xml", "statement.qfx", Camt053StatementConnector.ConnectorId)]
    [InlineData("bai2-sample.bai", "bank.txt", Bai2StatementConnector.ConnectorId)]
    public async Task GoldenFormats_SelectAndParseIndependentlyOfRegistrationOrder(
        string fixture, string alternateName, string expected)
    {
        var source = FixtureDocument(fixture);
        var renamed = source with { FileName = alternateName };
        IStatementConnector[] all =
        [
            new CsvStatementConnector(_catalog),
            new OfxStatementConnector(_catalog),
            new IbFlexStatementConnector(_catalog),
            new AlpacaActivityStatementConnector(_catalog, [], []),
            new Camt053StatementConnector(),
            new Bai2StatementConnector()
        ];
        var parser = all.Single(item => item.Descriptor.ConnectorId == expected);
        var count = 0;
        foreach (var order in Permutations(all))
        {
            var registry = new StatementConnectorRegistry(order);
            registry.Detect(source).Should().BeSameAs(parser);
            registry.Detect(renamed).Should().BeSameAs(parser);
            registry.Resolve($" {expected.ToUpperInvariant()} ").Should().BeSameAs(parser);
            count++;
        }
        count.Should().Be(720);
        await StatementConnectorContract.VerifyAsync(parser, source, renamed, all.Where(item => item != parser).ToArray());
    }

    [Fact]
    public async Task SyntheticConnector_UsesTheSameContractWithoutRegistryChanges()
    {
        var source = FixtureDocument("csv-mixed-kinds.csv");
        var fallback = new CsvStatementConnector(_catalog);
        var parser = new TestParser("synthetic-ledger", fallback);
        await StatementConnectorContract.VerifyAsync(parser, source, source with { FileName = "copy.csv" }, fallback);
    }

    [Fact]
    public async Task EqualStructuralMatches_RequireExplicitChoiceBeforeParsingOrCommitting()
    {
        var source = FixtureDocument("csv-mixed-kinds.csv");
        var csv = new CsvStatementConnector(_catalog);
        var first = new TestParser("ledger-a", csv);
        var second = new TestParser("ledger-b", csv);
        foreach (var registry in new[]
        {
            new StatementConnectorRegistry([csv, first, second]),
            new StatementConnectorRegistry([second, first, csv])
        })
        {
            var service = new StatementImportService(registry, _catalog, _workflow, _root);
            var preview = await service.PreviewAsync(source, null);
            preview.Issues.Should().ContainSingle(issue => issue.Code == "CONNECTOR_AMBIGUOUS"
                && issue.Message.Contains("ledger-a, ledger-b"));
            (await service.ValidateAsync(source, null)).IsValid.Should().BeFalse();
            await Assert.ThrowsAsync<InvalidDataException>(() => service.CommitAsync(CommitRequest(source)));
        }
        first.Parses.Should().Be(0);
        second.Parses.Should().Be(0);
        (await _workflow.ListImportsAsync()).Should().BeEmpty();

        var explicitService = new StatementImportService(
            new StatementConnectorRegistry([second, csv, first]), _catalog, _workflow, _root);
        var chosen = await explicitService.PreviewAsync(source, " LEDGER-B ");
        chosen.ConnectorId.Should().Be("ledger-b");
        chosen.Status.Should().Be("ReadyToImport");
        first.Parses.Should().Be(0);
        second.Parses.Should().Be(1);
    }

    [Fact]
    public async Task ExplicitUnknownAndWrongFormatsNeverFallBackToCsv()
    {
        var document = FixtureDocument("csv-mixed-kinds.csv");
        foreach (var (id, issue) in new[] { ("unknown-id", "CONNECTOR_NOT_FOUND"), (OfxStatementConnector.ConnectorId, "NOT_OFX") })
        {
            var preview = await _service.PreviewAsync(document, id);
            preview.Issues.Should().Contain(item => item.Code == issue);
            (await _service.ValidateAsync(document, id)).IsValid.Should().BeFalse();
            await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document, connectorId: id)));
        }
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ExcessiveInput_IsRefusedBeforeProbingEvenFromDirectCallers()
    {
        var parser = new TestParser("ledger", new CsvStatementConnector(_catalog));
        var limits = StatementIngressLimits.Default with { MaxDocumentBytes = 4 };
        var registry = new StatementConnectorRegistry([parser], limits);
        var document = FixtureDocument("csv-mixed-kinds.csv");
        registry.Detect(document, out var issue).Should().BeNull();
        issue!.Code.Should().Be(limits.DocumentTooLarge(document.Content.Length).Code);
        var service = new StatementImportService(registry, _catalog, _workflow, _root, limits);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CommitAsync(CommitRequest(document)));
        parser.Probes.Should().Be(0);
        parser.Parses.Should().Be(0);
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public void Detection_DoesNotTreatFreeTextAsAStructuredHeader()
    {
        var source = new StatementSourceDocument("notes.csv",
            "account,notes\nFUND-A,camt.053 OFXHEADER <FlexQueryResponse>"u8.ToArray());
        _registry.Detect(source).Should().BeOfType<CsvStatementConnector>();
        _registry.Detect(new StatementSourceDocument("other.json",
            """{"providerId":"other","note":"alpaca"}"""u8.ToArray())).Should().BeNull();
        _registry.Detect(new StatementSourceDocument("nested.json",
            """{"meta":{"providerId":"alpaca"}}"""u8.ToArray())).Should().BeNull();
    }

    [Fact]
    public void List_RetainsExistingOperatorDefaults()
    {
        var registry = new StatementConnectorRegistry([
            new CsvStatementConnector(_catalog), new IbFlexStatementConnector(_catalog),
            new AlpacaActivityStatementConnector(_catalog, [], []), new OfxStatementConnector(_catalog)]);
        registry.List().Select(item => item.ConnectorId).Should().Equal(
            IbFlexStatementConnector.ConnectorId, AlpacaActivityStatementConnector.ConnectorId,
            OfxStatementConnector.ConnectorId, CsvStatementConnector.ConnectorId);
    }

    [Fact]
    public void Registration_RejectsDuplicateOrUnusableIds()
    {
        var csv = new CsvStatementConnector(_catalog);
        var duplicate = () => new StatementConnectorRegistry([csv, new TestParser("CSV-MAPPED", csv)]);
        duplicate.Should().Throw<InvalidOperationException>().WithMessage("*Duplicate*CSV-MAPPED*");
        var blank = () => new StatementConnectorRegistry([new TestParser(" ", csv)]);
        blank.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("ib-flex-sample.xml", "FlexQueryResponse", "camt.053 comparison", IbFlexStatementConnector.ConnectorId)]
    [InlineData("camt053-sample.xml", "Document", "<FlexQueryResponse>", Camt053StatementConnector.ConnectorId)]
    public void XmlSelection_IgnoresCommentsAndAttributeValues(string file, string root, string comment, string id)
    {
        var xml = Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture(file))
            .Replace($"<{root} ", $"<!-- {comment} --><{root} ", StringComparison.Ordinal)
            .Replace("Meridian Daily Statement", "camt.053 comparison", StringComparison.Ordinal);
        _registry.Detect(new StatementSourceDocument(file, Encoding.UTF8.GetBytes(xml)))!
            .Descriptor.ConnectorId.Should().Be(id);
    }

    [Theory]
    [InlineData("other", "", "ALPACA_PROVIDER_MISMATCH")]
    [InlineData("other", "\"providerId\": \"alpaca\",", "ALPACA_PROVIDER_DUPLICATE")]
    [InlineData("alpaca", "\"ProviderId\": \"other\",", "ALPACA_PROVIDER_DUPLICATE")]
    public async Task ExplicitAlpacaImport_RefusesWrongOrDuplicateProvider(string provider, string extra, string code)
    {
        var snapshot = Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"));
        var position = snapshot.IndexOf("\"providerId\": \"alpaca\",", StringComparison.Ordinal);
        position.Should().BePositive();
        var updated = snapshot[..position] + $"\"providerId\": \"{provider}\",{extra}"
            + snapshot[(position + "\"providerId\": \"alpaca\",".Length)..];
        var document = new StatementSourceDocument("snapshot.json", Encoding.UTF8.GetBytes(updated),
            ExternalAccountId: "PA3ALPACA01");
        var id = AlpacaActivityStatementConnector.ConnectorId;
        (await _service.PreviewAsync(document, id)).Issues.Should().Contain(issue => issue.Code == code);
        (await _service.ValidateAsync(document, id)).IsValid.Should().BeFalse();
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(
            CommitRequest(document, externalAccountId: "PA3ALPACA01", connectorId: id)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task CsvInvalidEncoding_NeverChangesAnIdentifierIntoAReplacementCharacter()
    {
        var bytes = StatementConnectorTestData.ReadFixture("csv-mixed-kinds.csv");
        var identifier = bytes.AsSpan().IndexOf("T-1001"u8);
        identifier.Should().BePositive();
        bytes[identifier] = 0xff;
        var source = new StatementSourceDocument("movement.csv", bytes);
        (await _service.PreviewAsync(source, null)).Issues.Should().Contain(issue => issue.Code == "CSV_INVALID_UTF8");
        (await _service.ValidateAsync(source, null)).IsValid.Should().BeFalse();
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(source)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task RetryAfterSidecarPublicationCannotCommitUsingAnotherMapping()
    {
        var document = FixtureDocument("csv-mixed-kinds.csv");
        var first = () => _service.CommitAsync(CommitRequest(document) with { ToleranceProfileId = "missing-profile" });
        await first.Should().ThrowAsync<InvalidOperationException>().WithMessage("*missing-profile*");
        var path = Directory.EnumerateFiles(_root, "canonical-evidence.json", SearchOption.AllDirectories)
            .Should().ContainSingle().Which;
        var original = await File.ReadAllBytesAsync(path);
        var mapping = await _catalog.FindAsync(StatementMappingProfileRegistry.CanonicalCsvV1ProfileId);
        var alias = await _catalog.UpsertAsync(mapping! with { ProfileId = "retry-alias", IsBuiltIn = false });
        var changed = () => _service.CommitAsync(CommitRequest(document with { MappingProfileId = alias.ProfileId }));
        await changed.Should().ThrowAsync<InvalidDataException>().WithMessage("*original source and mapping*");
        (await _workflow.ListImportsAsync()).Should().BeEmpty();

        var committed = await _service.CommitAsync(CommitRequest(document));
        committed.Duplicate.Should().BeFalse();
        var retained = (await _workflow.ListImportsAsync()).Should().ContainSingle().Which;
        var upstream = StatementMappingExecutionEvidence.ForProfile(CsvStatementConnector.ConnectorId, mapping!);
        retained.ExecutedMappingFingerprint.Should().Be(
            StatementExecutedMappingEvidence.ForCanonicalSource(retained.MappingProfileId, upstream));
        (await File.ReadAllBytesAsync(path)).Should().Equal(original);
    }

    [Fact]
    public async Task EvidenceReader_BindsTheUpstreamProfileToTheExecutedCanonicalParser()
    {
        await _service.CommitAsync(CommitRequest(FixtureDocument("csv-mixed-kinds.csv")));
        var import = (await _workflow.ListImportsAsync()).Should().ContainSingle().Which;
        var reader = new StatementCanonicalEvidenceReader(_root);
        var artifact = await reader.ReadImportAsync(import, default);
        artifact!.ExecutedMappingFingerprint.Should().NotBeNullOrWhiteSpace().And.NotBe(import.ExecutedMappingFingerprint);
        var upstreamOnly = import with { ExecutedMappingFingerprint = artifact.ExecutedMappingFingerprint };
        var differentProfile = import with { MappingProfileId = "changed-parser-profile" };
        var missing = import with { ExecutedMappingFingerprint = null };
        foreach (var changed in new[] { upstreamOnly, differentProfile, missing })
        {
            var read = () => reader.ReadImportAsync(changed, default);
            await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*differs*");
        }
    }

    [Fact]
    public async Task IdenticalCanonicalReplay_PreservesTheOriginalProfileAndEvidenceBytes()
    {
        var document = FixtureDocument("csv-mixed-kinds.csv");
        var original = await _service.CommitAsync(CommitRequest(document));
        var path = Path.Combine(_root, original.RetainedCanonicalEvidencePath!);
        var bytes = await File.ReadAllBytesAsync(path);
        var mapping = await _catalog.FindAsync(StatementMappingProfileRegistry.CanonicalCsvV1ProfileId);
        var alias = await _catalog.UpsertAsync(mapping! with { ProfileId = "alias-csv-v1", IsBuiltIn = false });
        var replay = await _service.CommitAsync(CommitRequest(document with { MappingProfileId = alias.ProfileId }));
        replay.Duplicate.Should().BeTrue();
        replay.RunId.Should().Be(original.RunId);
        replay.RetainedCanonicalEvidencePath.Should().Be(original.RetainedCanonicalEvidencePath);
        (await File.ReadAllBytesAsync(path)).Should().Equal(bytes);
        var evidence = JsonSerializer.Deserialize(bytes, StatementCanonicalEvidenceJsonContext.Default.StatementCanonicalEvidenceArtifact)!;
        evidence.ProfileId.Should().Be(mapping!.ProfileId);
        evidence.ExecutedMappingFingerprint.Should().Be(
            StatementMappingExecutionEvidence.ForProfile(CsvStatementConnector.ConnectorId, mapping));
        (await _workflow.ListImportsAsync()).Should().ContainSingle();
    }

    private static IEnumerable<IStatementConnector[]> Permutations(IStatementConnector[] items)
    {
        if (items.Length == 0)
        {
            yield return [];
            yield break;
        }

        foreach (var first in items)
        {
            foreach (var rest in Permutations(items.Where(item => item != first).ToArray()))
                yield return [first, .. rest];
        }
    }

    private sealed class TestParser(string id, IStatementConnector parser) : IStatementConnector
    {
        public int Probes { get; private set; }
        public int Parses { get; private set; }
        public StatementConnectorDescriptor Descriptor { get; } = parser.Descriptor with { ConnectorId = id };
        public bool CanHandle(StatementSourceDocument document) => parser.CanHandle(document);

        public StatementDocumentMatch Match(StatementSourceDocument document)
        {
            Probes++;
            return CanHandle(document) ? StatementDocumentMatch.Structure : StatementDocumentMatch.None;
        }

        public async Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default)
        {
            Parses++;
            return (await parser.ParseAsync(document, ct)) with { ConnectorId = id };
        }
    }
}
