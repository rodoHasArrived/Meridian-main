using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Security Master reference-data exchange (<c>meridian.security-master-exchange</c> v1): export,
/// verification, import through the governed path, CSV renderings and migration reconciliation.
/// Expected values are written out from the synthetic fixtures below, never computed by the code
/// under test.
/// </summary>
public sealed class SecurityMasterExchangeTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Listed = new(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Renamed = new(2024, 6, 3, 0, 0, 0, TimeSpan.Zero);

    private static readonly Guid EquityA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    internal static readonly Guid EquityB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid EquityC = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid EquityD = Guid.Parse("00000000-0000-0000-0000-00000000000d");
    private static readonly Guid EquityE = Guid.Parse("00000000-0000-0000-0000-00000000000e");

    // ── Export ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_CarriesOnlyWhatTheImportReproduces_AndTheCrosswalkKeepsEveryIdentity()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", includeInactive: true, AsOf);

        package.Schema.Should().Be("meridian.security-master-exchange");
        package.SchemaVersion.Should().Be(1);
        package.Securities.Select(s => s.SecurityId).Should().Equal(EquityA, EquityB, EquityC);

        var a = package.Securities.Single(s => s.SecurityId == EquityA);
        a.Identifiers.Select(i => $"{i.Kind}:{i.Value}:{i.IsPrimary}").Should().BeEquivalentTo(
            ["Ticker:EXA:True", "Isin:US0000000AA1:False"],
            "the retired ticker and the provider-scoped symbol would be restamped as current or lose their provider");
        a.CommonTerms.GetProperty("currency").GetString().Should().Be("USD");

        package.Omissions.Should().Contain(o => o.SecurityId == EquityA && o.Code == "identifier-not-current" && o.Field == "Ticker:OLDA");
        package.Omissions.Should().Contain(o => o.SecurityId == EquityA && o.Code == "identifier-provider-scoped" && o.Field == "ProviderSymbol:EXA.US");
        package.Omissions.Should().Contain(o => o.SecurityId == EquityA && o.Code == "alias-not-importable");
        package.Omissions.Should().Contain(o => o.SecurityId == EquityD && o.Code == "security-inactive");
        package.Omissions.Should().Contain(o => o.SecurityId == EquityE && o.Code == "no-current-primary-identifier");
        package.Omissions.Should().OnlyContain(o => o.CarriedInCrosswalk);

        var retired = package.Crosswalk.Single(e => e.Value == "OLDA");
        retired.ValidFrom.Should().Be(Listed);
        retired.ValidTo.Should().Be(Renamed);
        retired.IsCurrent.Should().BeFalse();
        retired.CarriedInSecurities.Should().BeFalse();
        package.Crosswalk.Single(e => e.Namespace == "ProviderSymbol").Provider.Should().Be("vendor-x");
        package.Crosswalk.Single(e => e.Source == SecurityMasterCrosswalkSource.Alias).Value.Should().Be("EXAMPLE-EQUITY");
        package.Crosswalk.Where(e => e.SecurityId == EquityD).Select(e => e.Value).Should().Equal("EXD");
        package.Crosswalk.Where(e => e.SecurityId is var id && (id == EquityD || id == EquityE))
            .Should().OnlyContain(e => !e.CarriedInSecurities, "securities that are not exported carry none of their identities");
    }

    [Fact]
    public async Task Export_ControlTotalsKeepEachCurrencyOnItsOwnRow()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", includeInactive: true, AsOf);

        package.ControlTotals.Select(t => $"{t.AssetClass}/{t.Currency}/{t.Status}={t.Count}").Should().Equal(
            "Equity/EUR/Active=1",
            "Equity/USD/Active=3",
            "Equity/USD/Inactive=1");
        package.Scope.SecuritiesInScope.Should().Be(5);
    }

    [Fact]
    public async Task Export_ActiveOnlyByDefault_AndTheContentHashIsDeterministic()
    {
        var exporter = new SecurityMasterExchangeExporter(SourceStore());
        var first = await exporter.ExportAsync("ops.exporter", asOfUtc: AsOf);
        var second = await exporter.ExportAsync("ops.exporter", asOfUtc: AsOf);

        first.Crosswalk.Should().NotContain(e => e.SecurityId == EquityD);
        first.ContentSha256.Should().HaveLength(64).And.Be(second.ContentSha256);
        SecurityMasterExchangePackageReader.Read(SecurityMasterExchangePackageReader.Serialize(first)).IsValid.Should().BeTrue();
    }

    // ── Round trip and migration ─────────────────────────────────────────────

    [Fact]
    public async Task RoundTrip_PlansCreatesOnAnEmptyInstallation_UnchangedOnTheSource_AndReconcilesCompleteAfterMigration()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var json = SecurityMasterExchangePackageReader.Serialize(package);

        var empty = new ExchangeFakeStore([]);
        var intoEmpty = await new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), empty).PlanAsync(json, "json", "ops.importer");
        intoEmpty.ParseErrors.Should().BeEmpty();
        intoEmpty.Rows.Should().HaveCount(3).And.OnlyContain(r => r.Disposition == SecurityMasterImportRowDisposition.Create);

        var intoSource = await new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), SourceStore()).PlanAsync(json, "json", "ops.importer");
        intoSource.Rows.Should().OnlyContain(r => r.Disposition == SecurityMasterImportRowDisposition.Unchanged);
        intoSource.Rows.Select(r => r.MatchedSecurityId).Should().Equal(EquityA, EquityB, EquityC);

        // Import through the governed import service; capture what it would create.
        var created = new List<CreateSecurityRequest>();
        var service = Substitute.For<ISecurityMasterService>();
        service.CreateAsync(Arg.Do<CreateSecurityRequest>(created.Add), Arg.Any<CancellationToken>())
            .Returns(call => SecurityMasterMapping.ToDetail(ProjectionOf(call.Arg<CreateSecurityRequest>())));
        var import = await new SecurityMasterImportService(service, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance)
            .ImportAsync(json, ".json", "ops.importer");

        import.Imported.Should().Be(3);
        import.Rows.Select(r => r.SecurityId).Should().Equal(EquityA, EquityB, EquityC);
        import.Rows.Should().OnlyContain(r => r.StreamVersion == 1);
        import.Errors.Should().BeEmpty();
        created.Select(c => c.SecurityId).Should().Equal(EquityA, EquityB, EquityC);
        created.Should().OnlyContain(c => c.UpdatedBy == "ops.importer" && c.SourceSystem == "SecurityMasterImport");
        created.SelectMany(c => c.Identifiers).Should().OnlyContain(i => i.ValidTo == null && i.ValidFrom > AsOf);

        // The receiver now holds what the import created: reconciliation shows a complete migration.
        var destination = new ExchangeFakeStore(created.Select(ProjectionOf).ToList());
        var reconciliation = await new SecurityMasterExchangeReconciler(destination).ReconcileAsync(package);
        reconciliation.Rows.Should().OnlyContain(r => r.Outcome == SecurityMasterExchangeOutcome.Matched);
        reconciliation.ControlTotals.Should().OnlyContain(t => t.Agrees);
        reconciliation.IsComplete.Should().BeTrue();
        reconciliation.OmissionsCarried.Should().Be(package.Omissions.Count);
    }

    [Fact]
    public async Task ImportingTheSamePackageTwice_PlansTheSecondPassUnchanged()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var created = package.Securities.Select(s => ProjectionOf(SecurityMasterImportService.StampImportAuthority(s, "ops.importer", DateTimeOffset.UtcNow))).ToList();

        var plan = await new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), new ExchangeFakeStore(created))
            .PlanAsync(SecurityMasterExchangePackageReader.Serialize(package), "json", "ops.importer");

        plan.Rows.Should().OnlyContain(r => r.Disposition == SecurityMasterImportRowDisposition.Unchanged,
            "a repeated import must not create the instruments a second time");
    }

    // ── Verification ─────────────────────────────────────────────────────────

    [Fact]
    public async Task AlteredPackage_IsRefusedEverywhere_AndImportsNothing()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var tampered = SecurityMasterExchangePackageReader.Serialize(package).Replace("\"currency\":\"EUR\"", "\"currency\":\"USD\"", StringComparison.Ordinal);
        tampered.Should().NotBe(SecurityMasterExchangePackageReader.Serialize(package));

        var read = SecurityMasterExchangePackageReader.Read(tampered);
        read.IsValid.Should().BeFalse();
        read.Errors.Should().ContainSingle().Which.Should().Contain("Content hash mismatch");

        var plan = await new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), new ExchangeFakeStore([])).PlanAsync(tampered, "json", "ops.importer");
        plan.Rows.Should().BeEmpty();
        plan.ParseErrors.Should().ContainSingle().Which.Should().Contain("Content hash mismatch");

        var service = Substitute.For<ISecurityMasterService>();
        var result = await new SecurityMasterImportService(service, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance)
            .ImportAsync(tampered, ".json", "ops.importer");
        result.Imported.Should().Be(0);
        result.Errors.Should().ContainSingle().Which.Should().Contain("Content hash mismatch");
        await service.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);

        var review = await new SecurityMasterExchangeReviewer(
                new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), new ExchangeFakeStore([])),
                new SecurityMasterExchangeReconciler(new ExchangeFakeStore([])))
            .ReviewAsync(tampered, "ops.reviewer");
        review.Verified.Should().BeFalse();
        review.ImportPlan.Should().BeNull();
        review.Reconciliation.Should().BeNull();
    }

    [Fact]
    public async Task ContradictoryPackage_PreservesEachFileDiagnosticWithoutCountingFailedRows()
    {
        var exported = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var inconsistent = exported with { Securities = [] };
        inconsistent = inconsistent with { ContentSha256 = SecurityMasterExchangeExporter.ComputeContentHash(inconsistent) };
        var json = SecurityMasterExchangePackageReader.Serialize(inconsistent);
        var errors = SecurityMasterExchangePackageReader.Read(json).Errors;
        errors.Count.Should().BeGreaterThan(1);

        var plan = await new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), new ExchangeFakeStore([]))
            .PlanAsync(json, "json", "ops.importer");
        plan.ParseErrors.Should().Equal(errors);
        plan.Rows.Should().BeEmpty();
        var service = Substitute.For<ISecurityMasterService>();
        var importer = new SecurityMasterImportService(service, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance);
        var result = await importer.ImportAsync(json, "json", "ops.importer");
        result.Errors.Should().Equal(errors);
        result.FileError.Should().NotBeNullOrEmpty();
        result.Failed.Should().Be(0);
        importer.GetSnapshot().LastCompleted!.ErrorCount.Should().Be(errors.Count);
        await service.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidPackageEntries_RefuseImportAndCompleteStatus(bool emptyEntry)
    {
        var exported = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var malformed = emptyEntry
            ? exported with { Securities = [null!] }
            : exported with
            {
                ControlTotals =
                [
                    new("Equity", "USD", nameof(SecurityStatusDto.Active), int.MaxValue),
                    new("Equity", "EUR", nameof(SecurityStatusDto.Active), 1)
                ]
            };
        malformed = malformed with { ContentSha256 = SecurityMasterExchangeExporter.ComputeContentHash(malformed) };
        var json = SecurityMasterExchangePackageReader.Serialize(malformed);
        var service = Substitute.For<ISecurityMasterService>();
        var importer = new SecurityMasterImportService(service, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance);

        var result = await importer.ImportAsync(json, ".json", "ops.importer");

        result.FileError.Should().NotBeNullOrEmpty();
        result.Errors.Should().ContainSingle().Which.Should().Contain(emptyEntry ? "empty entry" : "2147483648");
        importer.GetSnapshot().LastCompleted!.ErrorCount.Should().Be(1);
        await service.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    [Theory]
    [InlineData(2, "newer Meridian")]
    [InlineData(0, "not supported")]
    public async Task UnsupportedSchemaVersion_IsRefusedWithoutInterpretation(int version, string expected)
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var other = SecurityMasterExchangePackageReader.Serialize(package).Replace("\"schemaVersion\":1", $"\"schemaVersion\":{version}", StringComparison.Ordinal);

        var read = SecurityMasterExchangePackageReader.Read(other);

        read.IsValid.Should().BeFalse();
        read.Errors.Should().ContainSingle().Which.Should().Contain(expected);
    }

    [Fact]
    public void LegacyBareArray_IsNotMistakenForAPackage()
    {
        SecurityMasterExchangePackageReader.IsPackageDocument("[]").Should().BeFalse();
        SecurityMasterExchangePackageReader.IsPackageDocument("{\"schema\":\"something-else\"}").Should().BeFalse();
        SecurityMasterExchangePackageReader.IsPackageDocument("{\"schema\":\"meridian.security-master-exchange\"}").Should().BeTrue();
    }

    // ── Reconciliation ───────────────────────────────────────────────────────

    [Fact]
    public async Task Reconcile_SameRecordCountButDifferentCurrency_IsNotAComplete()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        // Three securities on each side; B was migrated in USD instead of EUR.
        var destination = new ExchangeFakeStore(
        [
            Projection(EquityA, "Example A Common", "USD", [Id(SecurityIdentifierKind.Ticker, "EXA", true), Id(SecurityIdentifierKind.Isin, "US0000000AA1")]),
            Projection(EquityB, "Example B Ordinary", "USD", [Id(SecurityIdentifierKind.Ticker, "EXB", true), Id(SecurityIdentifierKind.Isin, "DE0000000BB2"), Id(SecurityIdentifierKind.Figi, "BBG000000BB2")]),
            Projection(EquityC, "=HYPERLINK(\"http://example.invalid\")", "USD", [Id(SecurityIdentifierKind.Ticker, "EXC", true)])
        ]);

        var reconciliation = await new SecurityMasterExchangeReconciler(destination).ReconcileAsync(package);

        reconciliation.SecuritiesCompared.Should().Be(3);
        var b = reconciliation.Rows.Single(r => r.SourceSecurityId == EquityB);
        b.Outcome.Should().Be(SecurityMasterExchangeOutcome.Differs);
        b.DifferingFields.Should().Equal("commonTerms.currency");
        reconciliation.ControlTotals.Select(t => $"{t.Currency}:{t.SourceCount}->{t.DestinationCount}").Should().Equal("EUR:1->0", "USD:2->3");
        reconciliation.IsComplete.Should().BeFalse("matching record counts do not make a migration complete");
    }

    [Fact]
    public async Task Reconcile_ReportsMissingIdentifiers_OtherIdentities_Ambiguity_AndAbsence()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var otherB = Guid.Parse("00000000-0000-0000-0000-0000000000bb");
        var rivalC1 = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
        var rivalC2 = Guid.Parse("00000000-0000-0000-0000-0000000000c2");
        var destination = new ExchangeFakeStore(
        [
            // A: same identity and terms, but the ISIN was never established on the receiver.
            Projection(EquityA, "Example A Common", "USD", [Id(SecurityIdentifierKind.Ticker, "EXA", true)]),
            // B: created independently on the receiver under its own id.
            Projection(otherB, "Example B Ordinary", "EUR", [Id(SecurityIdentifierKind.Ticker, "EXB", true), Id(SecurityIdentifierKind.Isin, "DE0000000BB2"), Id(SecurityIdentifierKind.Figi, "BBG000000BB2")]),
            // C: two unrelated receiver securities share the exported ticker — never picked between.
            Projection(rivalC1, "Rival One", "USD", [Id(SecurityIdentifierKind.Ticker, "EXC", true)]),
            Projection(rivalC2, "Rival Two", "USD", [Id(SecurityIdentifierKind.Ticker, "EXC", true)])
        ]);

        var rows = (await new SecurityMasterExchangeReconciler(destination).ReconcileAsync(package)).Rows;

        var a = rows.Single(r => r.SourceSecurityId == EquityA);
        a.Outcome.Should().Be(SecurityMasterExchangeOutcome.Differs);
        a.MissingIdentifiers.Should().Equal("Isin:US0000000AA1");
        a.DifferingFields.Should().BeEmpty();

        var b = rows.Single(r => r.SourceSecurityId == EquityB);
        b.Outcome.Should().Be(SecurityMasterExchangeOutcome.MatchedUnderDifferentId);
        b.DestinationSecurityId.Should().Be(otherB);

        var c = rows.Single(r => r.SourceSecurityId == EquityC);
        c.Outcome.Should().Be(SecurityMasterExchangeOutcome.Ambiguous);
        c.DestinationSecurityId.Should().BeNull();
        c.CandidateSecurityIds.Should().BeEquivalentTo([rivalC1, rivalC2]);

        var none = await new SecurityMasterExchangeReconciler(new ExchangeFakeStore([])).ReconcileAsync(package);
        none.Rows.Should().OnlyContain(r => r.Outcome == SecurityMasterExchangeOutcome.Missing);
        none.OutcomeCounts[SecurityMasterExchangeOutcome.Missing].Should().Be(3);
    }

    [Fact]
    public async Task Review_ClaimWithoutProjection_PreservesCandidateAndBlocksCreation()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var store = Substitute.For<ISecurityMasterStore>();
        store.FindIdentityClaimsAsync(SecurityIdentifierKind.Ticker, "EXA", null, Arg.Any<DateTimeOffset>(),
                Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns([new SecurityIdentityClaim(EquityA, true)]);
        var planner = new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store);
        var content = SecurityMasterExchangePackageReader.Serialize(package);
        var review = await new SecurityMasterExchangeReviewer(planner, new SecurityMasterExchangeReconciler(store))
            .ReviewAsync(content, "ops.importer");

        review.Verified.Should().BeTrue();
        var claim = review.Reconciliation!.Rows.Single(r => r.SourceSecurityId == EquityA);
        claim.Outcome.Should().Be(SecurityMasterExchangeOutcome.ProjectionUnavailable);
        claim.CandidateSecurityIds.Should().Equal(EquityA);
        var row = review.ImportPlan!.Rows.Single(r => r.PrimaryIdentifier == "EXA");
        row.Disposition.Should().Be(SecurityMasterImportRowDisposition.Refused);
        row.CandidateSecurityIds.Should().Equal(EquityA);
        row.Issues.Should().ContainSingle().Which.Code.Should().Be("identity_projection_unavailable");
        review.Reconciliation.IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_TwoExportedSecuritiesPointToOneReceiver_CountsItOnceAndShowsPrimaryChange()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);
        var destination = new ExchangeFakeStore([Projection(EquityA, "Example A Common", "USD",
            [Id(SecurityIdentifierKind.Ticker, "EXA"), Id(SecurityIdentifierKind.Ticker, "EXC"),
             Id(SecurityIdentifierKind.Isin, "US0000000AA1", true)])]);

        var report = await new SecurityMasterExchangeReconciler(destination).ReconcileAsync(package);

        var first = report.Rows.Single(r => r.SourceSecurityId == EquityA);
        first.DifferingFields.Should().Equal("identifiers.primary");
        first.MissingIdentifiers.Should().BeEmpty();
        first.Outcome.Should().Be(SecurityMasterExchangeOutcome.Differs);
        report.Rows.Single(r => r.SourceSecurityId == EquityC).DestinationSecurityId.Should().Be(EquityA);
        report.ControlTotals.Single(t => t.Currency == "USD").DestinationCount.Should().Be(1);
        report.IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task Review_StableIdSurvivesTickerReplacement_AndReceiverOnlyTermsRemainVisible()
    {
        var source = Projection(EquityA, "Example A", "EUR", [Id(SecurityIdentifierKind.Ticker, "NEW", true)]);
        var package = await new SecurityMasterExchangeExporter(new ExchangeFakeStore([source])).ExportAsync("export", asOfUtc: AsOf);
        var receiver = Projection(EquityA, "Example A", "EUR", [Id(SecurityIdentifierKind.Ticker, "OLD", true)])
            with
        { CommonTerms = JsonSerializer.SerializeToElement(new { displayName = "Example A", currency = "EUR", lotSize = 100 }) };
        var store = new ExchangeFakeStore([receiver]);
        var reviewer = new SecurityMasterExchangeReviewer(new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store),
            new SecurityMasterExchangeReconciler(store));

        var result = await reviewer.ReviewAsync(SecurityMasterExchangePackageReader.Serialize(package), "import");
        var planned = result.ImportPlan!.Rows.Single();
        planned.Disposition.Should().Be(SecurityMasterImportRowDisposition.AmendProposal);
        planned.MatchedSecurityId.Should().Be(EquityA);
        planned.ChangedFields.Should().Equal("identifiers", "identifiers.primary");
        var compared = result.Reconciliation!.Rows.Single();
        compared.DifferingFields.Should().Equal("commonTerms.lotSize", "identifiers.primary");
        compared.MissingIdentifiers.Should().Equal("Ticker:NEW");
        result.Reconciliation.IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task Review_StableIdAndTickerPointToDifferentRecords_SelectsNeither()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("export", asOfUtc: AsOf);
        var store = new ExchangeFakeStore([
            Projection(EquityA, "Original", "USD", [Id(SecurityIdentifierKind.Ticker, "OLD", true)]),
            Projection(EquityB, "Other", "EUR", [Id(SecurityIdentifierKind.Ticker, "EXA", true)])]);
        var reviewer = new SecurityMasterExchangeReviewer(new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store),
            new SecurityMasterExchangeReconciler(store));

        var result = await reviewer.ReviewAsync(SecurityMasterExchangePackageReader.Serialize(package), "import");
        var plan = result.ImportPlan!.Rows.Single(r => r.PrimaryIdentifier == "EXA");
        plan.Disposition.Should().Be(SecurityMasterImportRowDisposition.Ambiguous);
        plan.CandidateSecurityIds.Should().Equal(EquityA, EquityB);
        result.Reconciliation!.Rows.Single(r => r.SourceSecurityId == EquityA).Outcome.Should().Be(SecurityMasterExchangeOutcome.Ambiguous);
    }

    // ── CSV renderings ───────────────────────────────────────────────────────

    [Fact]
    public async Task ImportCsv_RoundTripsThroughTheCsvImporter_AndLeavesFormulaRowsOutRatherThanAlteringThem()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", asOfUtc: AsOf);

        var rendering = SecurityMasterExchangeCsv.RenderImportCsv(package);

        rendering.RowsWritten.Should().Be(2);
        rendering.Omissions.Should().ContainSingle().Which.Should().Match<SecurityMasterExchangeOmission>(
            o => o.SecurityId == EquityC && o.Code == "csv-formula-text");
        rendering.Csv.Should().NotContain("HYPERLINK");

        var parsed = new SecurityMasterCsvParser().Parse(rendering.Csv, out var errors, "ops.importer", AsOf);
        errors.Should().BeEmpty();
        parsed.Select(p => $"{p.Identifiers[0].Value}|{p.CommonTerms.GetProperty("displayName").GetString()}|{p.CommonTerms.GetProperty("currency").GetString()}|{string.Join(";", p.Identifiers.Skip(1).Select(i => $"{i.Kind}={i.Value}"))}")
            .Should().Equal(
                "EXA|Example A Common|USD|Isin=US0000000AA1",
                "EXB|Example B Ordinary|EUR|Isin=DE0000000BB2;Figi=BBG000000BB2");
    }

    [Fact]
    public async Task CrosswalkCsv_KeepsRetiredAndProviderScopedIdentities()
    {
        var package = await new SecurityMasterExchangeExporter(SourceStore()).ExportAsync("ops.exporter", includeInactive: true, AsOf);

        var rendering = SecurityMasterExchangeCsv.RenderCrosswalkCsv(package);
        var lines = rendering.Csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        lines[0].Should().Be(SecurityMasterExchangeCsv.CrosswalkHeader);
        lines.Should().Contain($"{EquityA:D},Identifier,Ticker,OLDA,,true,2020-01-02T00:00:00.0000000+00:00,2024-06-03T00:00:00.0000000+00:00,false,false");
        lines.Should().Contain(l => l.Contains(",ProviderSymbol,EXA.US,vendor-x,", StringComparison.Ordinal));
        rendering.RowsWritten.Should().Be(lines.Length - 1);
    }

    [Theory]
    [InlineData("=1+1", true)]
    [InlineData("+CMD", true)]
    [InlineData("@SUM(A1)", true)]
    [InlineData("-cmd|' /C calc'!A0", true)]
    [InlineData("-", true)]
    [InlineData("-5.25", false)]
    [InlineData("-.5", false)]
    [InlineData("US0000000AA1", false)]
    [InlineData("", false)]
    public void FormulaTriggers_AreRecognised_WithoutRejectingSignedNumbers(string value, bool expected)
        => SecurityMasterExchangeCsv.IsFormulaText(value).Should().Be(expected);

    // ── Fixtures ─────────────────────────────────────────────────────────────

    internal static ExchangeFakeStore SourceStore() => new(
    [
        Projection(EquityA, "Example A Common", "USD",
            [
                Id(SecurityIdentifierKind.Ticker, "EXA", true, Renamed),
                Id(SecurityIdentifierKind.Ticker, "OLDA", true, Listed, Renamed),
                Id(SecurityIdentifierKind.Isin, "US0000000AA1"),
                new SecurityIdentifierDto(SecurityIdentifierKind.ProviderSymbol, "EXA.US", false, Listed, null, "vendor-x")
            ],
            aliases: [new SecurityAliasDto(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), EquityA, "OperatorAlias", "EXAMPLE-EQUITY",
                null, SecurityAliasScope.Operations, "desk shorthand", "ops.desk", Listed, Listed, null, true)]),
        Projection(EquityB, "Example B Ordinary", "EUR",
            [Id(SecurityIdentifierKind.Ticker, "EXB", true), Id(SecurityIdentifierKind.Isin, "DE0000000BB2"), Id(SecurityIdentifierKind.Figi, "BBG000000BB2")]),
        Projection(EquityC, "=HYPERLINK(\"http://example.invalid\")", "USD", [Id(SecurityIdentifierKind.Ticker, "EXC", true)]),
        Projection(EquityD, "Example D Delisted", "USD", [Id(SecurityIdentifierKind.Ticker, "EXD", true)], status: SecurityStatusDto.Inactive),
        Projection(EquityE, "Example E Renamed", "USD",
            [Id(SecurityIdentifierKind.Ticker, "EXE", true, Listed, Renamed), Id(SecurityIdentifierKind.Isin, "US0000000EE5")])
    ]);

    private static SecurityIdentifierDto Id(SecurityIdentifierKind kind, string value, bool primary = false, DateTimeOffset? from = null, DateTimeOffset? to = null)
        => new(kind, value, primary, from ?? Listed, to);

    private static SecurityProjectionRecord Projection(
        Guid id,
        string name,
        string currency,
        IReadOnlyList<SecurityIdentifierDto> identifiers,
        IReadOnlyList<SecurityAliasDto>? aliases = null,
        SecurityStatusDto status = SecurityStatusDto.Active)
    {
        var primary = identifiers.FirstOrDefault(i => i.IsPrimary && i.ValidTo is null) ?? identifiers[0];
        return new SecurityProjectionRecord(
            id, "Equity", status, name, currency, primary.Kind.ToString(), primary.Value,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["displayName"] = name, ["currency"] = currency }),
            JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["schemaVersion"] = 1, ["termsFormat"] = "flat", ["assetClassTermsVersion"] = 1 }),
            JsonSerializer.SerializeToElement(new { }),
            Version: 3, Listed, null, identifiers, aliases ?? []);
    }

    private static SecurityProjectionRecord ProjectionOf(CreateSecurityRequest request)
    {
        var primary = request.Identifiers.First(i => i.IsPrimary);
        return new SecurityProjectionRecord(
            request.SecurityId, request.AssetClass, SecurityStatusDto.Active,
            request.CommonTerms.GetProperty("displayName").GetString()!, request.CommonTerms.GetProperty("currency").GetString()!,
            primary.Kind.ToString(), primary.Value, request.CommonTerms, request.AssetSpecificTerms,
            JsonSerializer.SerializeToElement(new { }), 1, request.EffectiveFrom, null, request.Identifiers, []);
    }

    /// <summary>An in-memory Security Master store over fixed projections; identity claims match on normalized values.</summary>
    internal sealed class ExchangeFakeStore(IReadOnlyList<SecurityProjectionRecord> projections) : ISecurityMasterStore
    {
        public Task<IReadOnlyList<SecurityIdentityClaim>> FindIdentityClaimsAsync(
            SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset asOfUtc, bool ignoreValidityWindow = false, CancellationToken ct = default)
        {
            var normalized = SecurityIdentifierNormalizer.NormalizeValue(kind, value);
            IReadOnlyList<SecurityIdentityClaim> claims = projections
                .Where(p => p.Identifiers.Any(i => i.Kind == kind
                    && SecurityIdentifierNormalizer.NormalizeValue(i.Kind, i.Value) == normalized
                    && (ignoreValidityWindow || (i.ValidFrom <= asOfUtc && (i.ValidTo is null || i.ValidTo > asOfUtc)))))
                .Select(p => new SecurityIdentityClaim(p.SecurityId, p.Status == SecurityStatusDto.Active))
                .ToArray();
            return Task.FromResult(claims);
        }

        public Task<SecurityProjectionRecord?> GetProjectionAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult(projections.FirstOrDefault(p => p.SecurityId == securityId));

        public Task<IReadOnlyList<SecurityProjectionRecord>> LoadAllAsync(CancellationToken ct = default)
            => Task.FromResult(projections);

        public Task<IReadOnlyList<SecurityProjectionRecord>> LoadActiveAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecurityProjectionRecord>>(projections.Where(p => p.Status == SecurityStatusDto.Active).ToArray());

        public Task UpsertProjectionAsync(SecurityProjectionRecord record, CancellationToken ct = default) => throw Unexpected();
        public Task PersistProjectionBatchAsync(string projectionName, long lastGlobalSequence, IReadOnlyList<SecurityProjectionRecord> records, CancellationToken ct = default) => throw Unexpected();
        public Task<SecurityAliasDto?> UpsertAliasAsync(SecurityAliasDto alias, CancellationToken ct = default) => throw Unexpected();
        public Task<IReadOnlyList<SecurityAliasDto>> GetAliasesRecordedAsOfAsync(Guid securityId, DateTimeOffset recordedAsOfUtc, CancellationToken ct = default) => throw Unexpected();
        public Task DeactivateProjectionAsync(Guid securityId, DateTimeOffset effectiveTo, long version, CancellationToken ct = default) => throw Unexpected();
        public Task<SecurityDetailDto?> GetDetailAsync(Guid securityId, CancellationToken ct = default) => throw Unexpected();
        public Task<SecurityProjectionRecord?> GetByIdentifierAsync(SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset asOfUtc, bool includeInactive, CancellationToken ct = default) => throw Unexpected();
        public Task<IReadOnlyList<SecurityProjectionRecord>> FindIdentifierCandidatesAsync(IReadOnlyList<SecurityIdentifierDto> identifiers, IReadOnlyCollection<Guid> excludedSecurityIds, CancellationToken ct = default) => throw Unexpected();
        public Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default) => throw Unexpected();
        public Task<int> CountUntaggedAssetSpecificTermsAsync(CancellationToken ct = default) => throw Unexpected();
        public Task<long?> GetCheckpointAsync(string projectionName, CancellationToken ct = default) => throw Unexpected();
        public Task SaveCheckpointAsync(string projectionName, long lastGlobalSequence, CancellationToken ct = default) => throw Unexpected();

        private static InvalidOperationException Unexpected() => new("Exchange paths are read-only and must not call this store member.");
    }
}
