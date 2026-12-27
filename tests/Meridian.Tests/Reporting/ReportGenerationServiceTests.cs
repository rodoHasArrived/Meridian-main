using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Tests.TestHelpers;
using NSubstitute;
using Xunit;
using SecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.Reporting;

public sealed class ReportGenerationServiceTests
{
    [Theory]
    [InlineData(".", ".")]
    [InlineData("\r\n", " ")]
    [InlineData("\0\t\u001b\u007f\u0085", " ")]
    [InlineData("\u2028\u2029", " ")]
    public async Task GenerateAsync_UntrustedFundId_RendersOneLogLineAndPreservesReportIdentity(
        string separator, string renderedSeparator)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var query = new StubSecurityMasterQueryService(
            new Dictionary<string, SecurityDetailDto>(),
            new Dictionary<Guid, SecurityEconomicDefinitionRecord>());
        var logger = new RecordingLogger<ReportGenerationService>();
        var service = new ReportGenerationService(query, logger);
        var fundId = $"fund-alpha{separator}approval=forged";
        var request = new ReportRequest(
            fundId,
            new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            BuildLedgerBookWithSymbols(["AAPL"]));

        var report = await service.GenerateAsync(request, timeout.Token);

        report.FundId.Should().Be(fundId);
        request.FundId.Should().Be(fundId);
        report.TrialBalance.Should().NotBeEmpty();
        var log = logger.Entries.Single(entry => entry.Message.StartsWith("Generating ", StringComparison.Ordinal)).Message;
        log.Should().Contain($"report for fund-alpha{renderedSeparator}approval=forged asOf ");
        log.Any(char.IsControl).Should().BeFalse();
        log.Should().NotContain("\u2028").And.NotContain("\u2029");
    }

    [Fact]
    public async Task GenerateAsync_WithEconomicDefinition_MapsGovernanceFieldsAndResolvedQuality()
    {
        var securityId = Guid.NewGuid();
        var query = new StubSecurityMasterQueryService(
            detailsBySymbol: new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = BuildDetail(securityId, "AAPL", "Equity")
            },
            economicsBySecurityId: new Dictionary<Guid, SecurityEconomicDefinitionRecord>
            {
                [securityId] = BuildEconomicDefinition(
                    securityId,
                    assetClass: "Equity",
                    assetFamily: "PublicEquity",
                    subType: "CommonStock",
                    issuerType: "Corporate",
                    riskCountry: "US",
                    primaryKind: SecurityIdentifierKind.Isin,
                    primaryValue: "US0378331005")
            });
        var service = new ReportGenerationService(query);
        var ledgerBook = BuildLedgerBookWithSymbols(["AAPL"]);

        var report = await service.GenerateAsync(new ReportRequest(
            FundId: "fund-1",
            AsOf: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            FundLedger: ledgerBook));

        var row = report.TrialBalance.Single(r => string.Equals(r.Symbol, "AAPL", StringComparison.OrdinalIgnoreCase));
        row.PrimaryIdentifierKind.Should().Be(SecurityIdentifierKind.Isin.ToString());
        row.PrimaryIdentifierValue.Should().Be("US0378331005");
        row.SubType.Should().Be("CommonStock");
        row.AssetFamily.Should().Be("PublicEquity");
        row.IssuerType.Should().Be("Corporate");
        row.RiskCountry.Should().Be("US");
        row.LookupQuality.Should().Be("resolved");
    }

    [Fact]
    public async Task GenerateAsync_WithMissingEconomicDefinition_UsesPartialLookupQuality()
    {
        var securityId = Guid.NewGuid();
        var query = new StubSecurityMasterQueryService(
            detailsBySymbol: new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = BuildDetail(securityId, "AAPL", "Equity")
            },
            economicsBySecurityId: new Dictionary<Guid, SecurityEconomicDefinitionRecord>());
        var service = new ReportGenerationService(query);
        var ledgerBook = BuildLedgerBookWithSymbols(["AAPL"]);

        var report = await service.GenerateAsync(new ReportRequest(
            FundId: "fund-1",
            AsOf: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            FundLedger: ledgerBook));

        var row = report.TrialBalance.Single(r => string.Equals(r.Symbol, "AAPL", StringComparison.OrdinalIgnoreCase));
        row.LookupQuality.Should().Be("partial");
        row.AssetFamily.Should().BeNull();
    }

    [Fact]
    public async Task GenerateAsync_GroupsByAssetFamilyThenAssetClassFallback()
    {
        var equitySecurityId = Guid.NewGuid();
        var creditSecurityId = Guid.NewGuid();
        var query = new StubSecurityMasterQueryService(
            detailsBySymbol: new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = BuildDetail(equitySecurityId, "AAPL", "Equity"),
                ["TLT"] = BuildDetail(creditSecurityId, "TLT", "FixedIncome")
            },
            economicsBySecurityId: new Dictionary<Guid, SecurityEconomicDefinitionRecord>
            {
                [equitySecurityId] = BuildEconomicDefinition(
                    equitySecurityId,
                    assetClass: "Equity",
                    assetFamily: "PublicEquity",
                    subType: "CommonStock",
                    issuerType: "Corporate",
                    riskCountry: "US",
                    primaryKind: SecurityIdentifierKind.Isin,
                    primaryValue: "US0378331005"),
                [creditSecurityId] = BuildEconomicDefinition(
                    creditSecurityId,
                    assetClass: "FixedIncome",
                    assetFamily: null,
                    subType: "Treasury",
                    issuerType: "Sovereign",
                    riskCountry: "US",
                    primaryKind: SecurityIdentifierKind.Isin,
                    primaryValue: "US912810TM09")
            });
        var service = new ReportGenerationService(query);
        var ledgerBook = BuildLedgerBookWithSymbols(["AAPL", "TLT"]);

        var report = await service.GenerateAsync(new ReportRequest(
            FundId: "fund-1",
            AsOf: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            FundLedger: ledgerBook));

        report.AssetClassSections.Select(section => section.AssetClass).Should().Contain("PublicEquity");
        report.AssetClassSections.Select(section => section.AssetClass).Should().Contain("FixedIncome");
    }

    [Fact]
    public async Task GenerateAsync_CanonicalClassificationLabels_GroupExactlyAsBefore()
    {
        // Pins grouping for current canonical labels: label decoding (review slice 3, decision D2)
        // must leave every canonical family, the asset-class fallback and every sub-type unchanged.
        var report = await GenerateClassifiedReportAsync(
            ("PREF", "Equity", "PreferredEquity", "PreferredShare"),
            ("COMM", "Equity", "CommonEquity", "CommonShare"),
            ("BOND", "FixedIncome", null, "CorporateBond"),
            ("COIN", "Other", "Crypto", "Spot"));

        report.AssetClassSections.Select(static section => (section.AssetClass, section.Rows.Count))
            .Should().Equal(
                ("CommonEquity", 1), ("Crypto", 1), ("FixedIncome", 1), ("PreferredEquity", 1), ("Unclassified", 1));
        report.TrialBalance.Where(static row => row.Symbol is not null)
            .Select(static row => (row.Symbol, row.AssetFamily, row.SubType))
            .Should().BeEquivalentTo(new[]
            {
                ("PREF", (string?)"PreferredEquity", (string?)"PreferredShare"),
                ("COMM", "CommonEquity", "CommonShare"),
                ("BOND", null, "CorporateBond"),
                ("COIN", "Crypto", "Spot")
            });
    }

    [Fact]
    public async Task GenerateAsync_LegacyLabelledRecord_GroupsWithItsCanonicalPeers()
    {
        // Decision D2 (review slice 3): a record retained with the retired F# rendering groups and
        // displays under its canonical label instead of forming its own "Some(...)" section.
        var report = await GenerateClassifiedReportAsync(
            ("PREF", "Equity", "PreferredEquity", "PreferredShare"),
            ("OLDPREF", "Equity", "Some(PreferredEquity)", "PreferredShare"),
            ("COIN", "Other", "Crypto", "Spot"),
            ("OLDCOIN", "Other", "Some(OtherFamily \"Crypto\")", "OtherSubType \"Spot\""));

        report.AssetClassSections.Select(static section => (section.AssetClass, section.Rows.Count))
            .Should().Equal(("Crypto", 2), ("PreferredEquity", 2), ("Unclassified", 1));
        report.TrialBalance.Single(static row => row.Symbol == "OLDCOIN").SubType.Should().Be("Spot");
    }

    [Fact]
    public async Task GenerateAsync_LegacyLabelledRecord_ContentHashStillFingerprintsTheRetainedLabels()
    {
        var canonical = await GenerateClassifiedReportAsync(("PREF", "Equity", "PreferredEquity", "PreferredShare"));
        var legacy = await GenerateClassifiedReportAsync(("PREF", "Equity", "Some(PreferredEquity)", "PreferredShare"));

        legacy.AssetClassSections.Select(static section => section.AssetClass)
            .Should().Equal(canonical.AssetClassSections.Select(static section => section.AssetClass));
        legacy.SnapshotReceipt!.ContentHash.Should().NotBe(
            canonical.SnapshotReceipt!.ContentHash,
            "the receipt hashes the economic definition as retained; decoding is a read-side display/grouping repair");
    }

    [Fact]
    public async Task GenerateAsync_LegacyUnionPayload_IsKeptVerbatim_InRowsAndInTheCsvExport()
    {
        // A retained free-text payload is the label itself: OtherSubType "None" reads as the literal
        // None and Some(OtherFamily "Some(Equity)") as Some(Equity). The export must carry the rows'
        // already-decoded labels, not decode them a second time.
        var report = await GenerateClassifiedReportAsync(
            ("ODD", "Other", "Some(OtherFamily \"Some(Equity)\")", "OtherSubType \"None\""));

        var row = report.TrialBalance.Single(static row => row.Symbol == "ODD");
        row.SubType.Should().Be("None");
        row.AssetFamily.Should().Be("Some(Equity)");

        var csv = System.Text.Encoding.UTF8.GetString(
            Meridian.Ui.Shared.Services.FundOperationsWorkspaceReadService.BuildTrialBalanceCsv(report.TrialBalance, CancellationToken.None));
        var exported = csv.Split('\n').Single(static line => line.Contains("ODD", StringComparison.Ordinal));
        exported.Should().Contain("None").And.Contain("Some(Equity)");
    }

    [Fact]
    public async Task GenerateAsync_TwoSecuritiesThatShareATicker_KeepTheirOwnReferenceAndRow()
    {
        var bondId = Guid.NewGuid();
        var equityId = Guid.NewGuid();
        var service = new ReportGenerationService(new StubSecurityMasterQueryService(
            new Dictionary<string, SecurityDetailDto>
            {
                ["OLD"] = BuildDetail(bondId, "OLD", "Bond"),
                ["REUSED"] = BuildDetail(equityId, "REUSED", "Equity")
            },
            new Dictionary<Guid, SecurityEconomicDefinitionRecord>()));
        var posted = new DateTimeOffset(2026, 6, 30, 16, 0, 0, TimeSpan.Zero);
        var fund = new FundLedgerBook("fund-1");
        fund.FundLedger.PostLines(posted, "purchases", new[]
        {
            (new LedgerAccount("Securities", LedgerAccountType.Asset, "REUSED", SecurityId: bondId), 500m, 0m),
            (new LedgerAccount("Securities", LedgerAccountType.Asset, "REUSED", SecurityId: equityId), 200m, 0m),
            (new LedgerAccount("Investor Capital", LedgerAccountType.Equity), 0m, 700m),
        });

        var report = await service.GenerateAsync(new ReportRequest("fund-1", posted.AddHours(1), fund));

        report.TrialBalance.Where(row => row.SecurityId is not null)
            .Select(row => (row.SecurityId, row.AssetClass, row.NetBalance))
            .Should().BeEquivalentTo(new[] { ((Guid?)bondId, "Bond", 500m), ((Guid?)equityId, "Equity", 200m) });
        report.SnapshotReceipt.Should().NotBeNull();
    }

    private static readonly Guid ClassifiedFixtureNamespace = Guid.Parse("4d7f2c1e-9a0b-4c55-8e21-3b6a1f0d9c42");

    private static async Task<ReportPack> GenerateClassifiedReportAsync(
        params (string Symbol, string AssetClass, string? AssetFamily, string SubType)[] securities)
    {
        var details = new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase);
        var economics = new Dictionary<Guid, SecurityEconomicDefinitionRecord>();
        foreach (var (symbol, assetClass, assetFamily, subType) in securities)
        {
            // Deterministic ids keep the content hash comparable across separately built fixtures.
            var securityId = new Guid(System.Security.Cryptography.MD5.HashData(
                ClassifiedFixtureNamespace.ToByteArray().Concat(System.Text.Encoding.UTF8.GetBytes(symbol)).ToArray()));
            details[symbol] = BuildDetail(securityId, symbol, assetClass);
            economics[securityId] = BuildEconomicDefinition(
                securityId, assetClass, assetFamily, subType, "Corporate", "US",
                SecurityIdentifierKind.InternalCode, $"ID-{symbol}");
        }

        var service = new ReportGenerationService(new StubSecurityMasterQueryService(details, economics));
        return await service.GenerateAsync(new ReportRequest(
            FundId: "fund-1",
            AsOf: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            FundLedger: BuildLedgerBookWithSymbols(securities.Select(static security => security.Symbol).ToArray())));
    }

    [Fact]
    public async Task GenerateAsync_WithLineDimensions_RetainsCanonicalLedgerDimensionEnvelope()
    {
        var securityId = Guid.NewGuid();
        var instrumentId = Guid.Parse("0f92e649-013f-4e7f-99bf-2b14396701e8");
        var positionId = Guid.Parse("5e78f0cb-8412-4c6e-9a88-d9a64b5c3f0d");
        var query = new StubSecurityMasterQueryService(
            detailsBySymbol: new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = BuildDetail(securityId, "AAPL", "Equity")
            },
            economicsBySecurityId: new Dictionary<Guid, SecurityEconomicDefinitionRecord>());
        var service = new ReportGenerationService(query);
        var dimensions = new LedgerLineDimensionSet(
            FundId: "fund-1",
            EntityId: "entity-master",
            SleeveId: "sleeve-credit",
            StrategyId: "strategy-income",
            InvestorId: "investor-lp",
            CapitalAccountId: "capital-account-alpha",
            InstrumentId: instrumentId,
            TaxLotId: "tax-lot-alpha",
            CostCenterId: "fund-accounting",
            CounterpartyId: "administrator",
            ExternalGlDimensions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Department"] = "FundAccounting"
            },
            OrganizationId: "organization-alpha",
            PortfolioId: "portfolio-credit",
            BookId: "book-gaap",
            AccountId: "account-investments",
            CustomerId: "customer-alpha",
            VendorId: "vendor-admin",
            ProjectId: "project-close")
        {
            PositionId = positionId
        };
        var ledgerBook = new FundLedgerBook("fund-1");
        ledgerBook.FundLedger.PostLines(
            new DateTimeOffset(2026, 4, 10, 14, 0, 0, TimeSpan.Zero),
            "Dimensioned investment activity",
            [
                (new LedgerAccount("Position AAPL", LedgerAccountType.Asset, "AAPL"), 100m, 0m, dimensions),
                (new LedgerAccount("Capital", LedgerAccountType.Equity), 0m, 100m, dimensions)
            ]);

        var report = await service.GenerateAsync(new ReportRequest(
            FundId: "fund-1",
            AsOf: new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero),
            FundLedger: ledgerBook));

        var row = report.TrialBalance.Single(r => string.Equals(r.Symbol, "AAPL", StringComparison.OrdinalIgnoreCase));
        row.Dimensions.Should().BeEquivalentTo(new LedgerDimensionSetDto(
            FundId: "fund-1",
            EntityId: "entity-master",
            SleeveId: "sleeve-credit",
            StrategyId: "strategy-income",
            InvestorId: "investor-lp",
            CapitalAccountId: "capital-account-alpha",
            InstrumentId: instrumentId,
            TaxLotId: "tax-lot-alpha",
            CostCenterId: "fund-accounting",
            CounterpartyId: "administrator",
            ExternalGlDimensions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Department"] = "FundAccounting"
            },
            OrganizationId: "organization-alpha",
            PortfolioId: "portfolio-credit",
            BookId: "book-gaap",
            AccountId: "account-investments",
            CustomerId: "customer-alpha",
            VendorId: "vendor-admin",
            ProjectId: "project-close")
        {
            PositionId = positionId
        });
    }

    [Fact]
    public async Task GenerateAsync_TotalNetAssets_IsAssetsLessLiabilities()
    {
        var service = new ReportGenerationService(new StubSecurityMasterQueryService(
            new Dictionary<string, SecurityDetailDto>(),
            new Dictionary<Guid, SecurityEconomicDefinitionRecord>()));
        var asOf = new DateTimeOffset(2026, 4, 11, 12, 0, 0, TimeSpan.Zero);
        var cash = new LedgerAccount("Cash", LedgerAccountType.Asset);
        var capital = new LedgerAccount("Capital", LedgerAccountType.Equity);
        var loan = new LedgerAccount("Margin loan", LedgerAccountType.Liability);
        var income = new LedgerAccount("Fee income", LedgerAccountType.Revenue);
        var expense = new LedgerAccount("Interest expense", LedgerAccountType.Expense);
        var ledgerBook = new FundLedgerBook("fund-1");
        var at = asOf.AddHours(-1);
        ledgerBook.FundLedger.PostLines(at, "Contribution", [(cash, 1_000m, 0m), (capital, 0m, 1_000m)]);
        ledgerBook.FundLedger.PostLines(at, "Borrowing", [(cash, 400m, 0m), (loan, 0m, 400m)]);
        ledgerBook.FundLedger.PostLines(at, "Fee earned", [(cash, 50m, 0m), (income, 0m, 50m)]);
        ledgerBook.FundLedger.PostLines(at, "Interest paid", [(expense, 20m, 0m), (cash, 0m, 20m)]);

        var report = await service.GenerateAsync(new ReportRequest("fund-1", asOf, ledgerBook));

        // Assets 1,430 less liabilities 400; equals capital 1,000 plus net income 30.
        report.TotalNetAssets.Should().Be(1_030m);
    }

    [Fact]
    public async Task GenerateAsync_UsesOneAsOfBoundaryForBalancesDimensionsAndReceipt()
    {
        var securityId = Guid.NewGuid();
        var query = new StubSecurityMasterQueryService(
            new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = BuildDetail(securityId, "AAPL", "Equity")
            },
            new Dictionary<Guid, SecurityEconomicDefinitionRecord>
            {
                [securityId] = BuildEconomicDefinition(
                    securityId,
                    "Equity",
                    "PublicEquity",
                    "CommonStock",
                    "Corporate",
                    "US",
                    SecurityIdentifierKind.Isin,
                    "US0378331005")
            });
        var service = new ReportGenerationService(query);
        var asOf = new DateTimeOffset(2026, 4, 11, 12, 0, 0, TimeSpan.Zero);
        var pastDimensions = new LedgerLineDimensionSet(EntityId: "entity-as-of");
        var futureDimensions = new LedgerLineDimensionSet(EntityId: "entity-future");
        var position = new LedgerAccount("Position AAPL", LedgerAccountType.Asset, "AAPL");
        var capital = new LedgerAccount("Capital", LedgerAccountType.Equity);
        var ledgerBook = new FundLedgerBook("fund-1");
        ledgerBook.FundLedger.PostLines(
            asOf.AddHours(-1),
            "As-of activity",
            [
                (position, 100m, 0m, pastDimensions),
                (capital, 0m, 100m, pastDimensions)
            ]);
        ledgerBook.FundLedger.PostLines(
            asOf.AddHours(1),
            "Future activity",
            [
                (position, 75m, 0m, futureDimensions),
                (capital, 0m, 75m, futureDimensions)
            ]);

        var report = await service.GenerateAsync(new ReportRequest(
            "fund-1",
            asOf,
            ledgerBook,
            SnapshotSource: new ReportingSnapshotSourceContext(
                "durable-ledger",
                "global-sequence:17",
                IsAuthoritative: true)));

        var row = report.TrialBalance.Single(item => item.Symbol == "AAPL");
        row.NetBalance.Should().Be(100m);
        row.Dimensions!.EntityId.Should().Be("entity-as-of");
        report.SnapshotReceipt.Should().NotBeNull();
        report.SnapshotReceipt!.LedgerEntryCount.Should().Be(1);
        report.SnapshotReceipt.LedgerLineCount.Should().Be(2);
        report.SnapshotReceipt.CertificationStatus.Should().Be(
            ReportingSnapshotCertificationStatus.Certifiable);
    }

    [Fact]
    public async Task GenerateAsync_FreezesHistoricalReferenceDataAndProducesDeterministicReceipt()
    {
        var securityId = Guid.NewGuid();
        var historicalDetail = BuildDetail(securityId, "AAPL", "Equity") with
        {
            DisplayName = "Apple Historical",
            Currency = "GBP",
            Version = 3
        };
        var historicalEconomic = BuildEconomicDefinition(
            securityId,
            "Equity",
            "HistoricalFamily",
            "HistoricalCommonStock",
            "HistoricalIssuer",
            "GB",
            SecurityIdentifierKind.Isin,
            "GB0000000001") with
        {
            Version = 3
        };
        var asOf = new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero);
        var historicalReference = new SecurityMasterReportingReference(
            historicalDetail,
            historicalEconomic,
            asOf,
            SecurityMasterReportingResolutionMode.HistoricalEvent,
            EventGlobalSequence: 41,
            EventStreamVersion: 3,
            EventTimestamp: asOf.AddDays(-1));
        var query = new StubSecurityMasterQueryService(
            new Dictionary<string, SecurityDetailDto>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = BuildDetail(securityId, "AAPL", "Equity") with
                {
                    DisplayName = "Apple Current",
                    Currency = "USD",
                    Version = 9
                }
            },
            new Dictionary<Guid, SecurityEconomicDefinitionRecord>
            {
                [securityId] = historicalEconomic with
                {
                    AssetFamily = "CurrentFamily",
                    Version = 9
                }
            },
            new Dictionary<string, SecurityMasterReportingReference>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAPL"] = historicalReference
            });
        var service = new ReportGenerationService(query);
        var ledgerBook = BuildLedgerBookWithSymbols(["AAPL"]);
        var request = new ReportRequest(
            "fund-1",
            asOf,
            ledgerBook,
            SnapshotSource: new ReportingSnapshotSourceContext(
                "durable-ledger",
                "global-sequence:41",
                IsAuthoritative: true));

        var first = await service.GenerateAsync(request);
        var second = await service.GenerateAsync(request);

        var row = first.TrialBalance.Single(item => item.Symbol == "AAPL");
        row.DisplayName.Should().Be("Apple Historical");
        row.Currency.Should().Be("GBP");
        row.AssetFamily.Should().Be("HistoricalFamily");
        row.SubType.Should().Be("HistoricalCommonStock");
        row.PrimaryIdentifierValue.Should().Be("GB0000000001");
        first.SnapshotReceipt!.CertificationStatus.Should().Be(
            ReportingSnapshotCertificationStatus.Certifiable);
        first.SnapshotReceipt.ContentHash.Should().Be(second.SnapshotReceipt!.ContentHash);
        first.SnapshotReceipt.SnapshotId.Should().Be(second.SnapshotReceipt.SnapshotId);
        query.ReportingReferenceCalls.Should().Be(2);
        query.LegacyDetailCalls.Should().Be(0);
        query.LegacyEconomicCalls.Should().Be(0);
        query.LastReportingAsOf.Should().Be(asOf);
    }

    [Fact]
    public async Task GenerateAsync_NamedSourceWithoutExplicitAuthorityOrCheckpoint_RemainsNonCertifiable()
    {
        var query = new StubSecurityMasterQueryService(
            new Dictionary<string, SecurityDetailDto>(),
            new Dictionary<Guid, SecurityEconomicDefinitionRecord>());
        var service = new ReportGenerationService(query);
        var asOf = new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero);
        var ledgerBook = new FundLedgerBook("fund-1");
        ledgerBook.FundLedger.PostLines(
            asOf.AddHours(-1),
            "Cash seed",
            [
                (new LedgerAccount("Cash", LedgerAccountType.Asset), 100m, 0m),
                (new LedgerAccount("Capital", LedgerAccountType.Equity), 0m, 100m)
            ]);

        var report = await service.GenerateAsync(new ReportRequest(
            "fund-1",
            asOf,
            ledgerBook,
            SnapshotSource: new ReportingSnapshotSourceContext("named-only")));

        report.SnapshotReceipt!.CertificationStatus.Should().Be(
            ReportingSnapshotCertificationStatus.NonCertifiable);
        report.SnapshotReceipt.CertificationBlockers.Should().Contain(
            "ledger-source-non-authoritative:named-only");
        report.SnapshotReceipt.CertificationBlockers.Should().Contain(
            "ledger-source-checkpoint-missing:named-only");
    }

    [Fact]
    public async Task GenerateAsync_CertifiedDigestUsesTypedEconomicsAndIgnoresLegacyPassthrough()
    {
        var securityId = Guid.NewGuid();
        var asOf = new DateTimeOffset(2026, 4, 11, 0, 0, 0, TimeSpan.Zero);
        var definition = BuildEconomicDefinition(securityId, "Bond", "FixedIncome", "CorporateBond",
            "Corporate", "US", SecurityIdentifierKind.Cusip, "123456789");
        async Task<ReportingSnapshotReceipt> Receipt(SecurityEconomicDefinitionRecord economic)
        {
            var reference = new SecurityMasterReportingReference(BuildDetail(securityId, "BOND", "Bond"),
                economic, asOf, SecurityMasterReportingResolutionMode.HistoricalEvent, 41, 1, asOf.AddDays(-1));
            var query = new StubSecurityMasterQueryService(new Dictionary<string, SecurityDetailDto>(),
                new Dictionary<Guid, SecurityEconomicDefinitionRecord>(),
                new Dictionary<string, SecurityMasterReportingReference> { ["BOND"] = reference });
            var report = await new ReportGenerationService(query).GenerateAsync(new ReportRequest("fund-1", asOf,
                BuildLedgerBookWithSymbols(["BOND"]),
                SnapshotSource: new ReportingSnapshotSourceContext("durable-ledger", "global-sequence:41", true)));
            return report.SnapshotReceipt!;
        }

        var original = await Receipt(definition);
        var contradictoryCopy = await Receipt(definition with
        {
            LegacyAssetClass = "CashSweep",
            LegacyAssetSpecificTerms = JsonSerializer.SerializeToElement(new { couponRate = 999m })
        });
        var changedEconomics = await Receipt(definition with
        {
            EconomicTerms = JsonSerializer.SerializeToElement(new { coupon = new { couponRate = 0.07m } })
        });
        original.SchemaVersion.Should().Be("meridian.reporting.snapshot.v2");
        contradictoryCopy.ContentHash.Should().Be(original.ContentHash);
        changedEconomics.ContentHash.Should().NotBe(original.ContentHash);
    }

    private static FundLedgerBook BuildLedgerBookWithSymbols(IReadOnlyList<string> symbols)
    {
        var ledgerBook = new FundLedgerBook("fund-1");
        var timestamp = new DateTimeOffset(2026, 4, 10, 14, 0, 0, TimeSpan.Zero);

        foreach (var symbol in symbols)
        {
            ledgerBook.FundLedger.PostLines(
                timestamp,
                $"Seed {symbol}",
                [
                    (new LedgerAccount($"Position {symbol}", LedgerAccountType.Asset, symbol), 100m, 0m),
                    (new LedgerAccount("Capital", LedgerAccountType.Equity), 0m, 100m)
                ]);
        }

        return ledgerBook;
    }

    private static SecurityDetailDto BuildDetail(Guid securityId, string symbol, string assetClass)
        => new(
            SecurityId: securityId,
            AssetClass: assetClass,
            Status: SecurityStatusDto.Active,
            DisplayName: symbol,
            Currency: "USD",
            CommonTerms: EmptyJsonElement(),
            AssetSpecificTerms: EmptyJsonElement(),
            Identifiers:
            [
                new SecurityIdentifierDto(
                    Kind: SecurityIdentifierKind.Ticker,
                    Value: symbol,
                    IsPrimary: true,
                    ValidFrom: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))
            ],
            Aliases: [],
            Version: 1,
            EffectiveFrom: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EffectiveTo: null);

    private static SecurityEconomicDefinitionRecord BuildEconomicDefinition(
        Guid securityId,
        string assetClass,
        string? assetFamily,
        string subType,
        string issuerType,
        string riskCountry,
        SecurityIdentifierKind primaryKind,
        string primaryValue)
        => new(
            SecurityId: securityId,
            AssetClass: assetClass,
            AssetFamily: assetFamily,
            SubType: subType,
            TypeName: subType,
            IssuerType: issuerType,
            RiskCountry: riskCountry,
            Status: SecurityStatusDto.Active,
            DisplayName: "Security",
            Currency: "USD",
            Classification: EmptyJsonElement(),
            CommonTerms: EmptyJsonElement(),
            EconomicTerms: EmptyJsonElement(),
            Provenance: EmptyJsonElement(),
            Version: 1,
            EffectiveFrom: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EffectiveTo: null,
            Identifiers:
            [
                new SecurityIdentifierDto(
                    Kind: primaryKind,
                    Value: primaryValue,
                    IsPrimary: true,
                    ValidFrom: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))
            ],
            LegacyAssetClass: null,
            LegacyAssetSpecificTerms: null);

    private static JsonElement EmptyJsonElement() => JsonDocument.Parse("{}").RootElement.Clone();

    private sealed class StubSecurityMasterQueryService :
        SecurityMasterQueryService,
        ISecurityMasterReportingQueryService
    {
        private readonly IReadOnlyDictionary<string, SecurityDetailDto> _detailsBySymbol;
        private readonly IReadOnlyDictionary<Guid, SecurityEconomicDefinitionRecord> _economicsBySecurityId;
        private readonly IReadOnlyDictionary<string, SecurityMasterReportingReference>? _reportingReferencesBySymbol;

        public StubSecurityMasterQueryService(
            IReadOnlyDictionary<string, SecurityDetailDto> detailsBySymbol,
            IReadOnlyDictionary<Guid, SecurityEconomicDefinitionRecord> economicsBySecurityId,
            IReadOnlyDictionary<string, SecurityMasterReportingReference>? reportingReferencesBySymbol = null)
        {
            _detailsBySymbol = detailsBySymbol;
            _economicsBySecurityId = economicsBySecurityId;
            _reportingReferencesBySymbol = reportingReferencesBySymbol;
        }

        public int ReportingReferenceCalls { get; private set; }

        public int LegacyDetailCalls { get; private set; }

        public int LegacyEconomicCalls { get; private set; }

        public DateTimeOffset? LastReportingAsOf { get; private set; }

        public Task<SecurityDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<SecurityDetailDto?>(_detailsBySymbol.Values.FirstOrDefault(detail => detail.SecurityId == securityId));

        public Task<SecurityDetailDto?> GetByIdAsOfAsync(Guid securityId, DateTimeOffset asOfUtc, CancellationToken ct = default)
            => GetByIdAsync(securityId, ct);

        public Task<SecurityDetailDto?> GetByIdentifierAsync(SecurityIdentifierKind identifierKind, string identifierValue, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null)
        {
            LegacyDetailCalls++;
            return Task.FromResult(_detailsBySymbol.TryGetValue(identifierValue, out var detail) ? detail : null);
        }

        public Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecuritySummaryDto>>([]);

        public Task<IReadOnlyList<SecurityMasterEventEnvelope>> GetHistoryAsync(SecurityHistoryRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecurityMasterEventEnvelope>>([]);

        public Task<SecurityEconomicDefinitionRecord?> GetEconomicDefinitionByIdAsync(Guid securityId, CancellationToken ct = default)
        {
            LegacyEconomicCalls++;
            return Task.FromResult(_economicsBySecurityId.TryGetValue(securityId, out var definition) ? definition : null);
        }

        public Task<SecurityMasterReportingReference?> GetReportingReferenceByIdAsOfAsync(
            Guid securityId,
            DateTimeOffset asOfUtc,
            CancellationToken ct = default)
        {
            ReportingReferenceCalls++;
            LastReportingAsOf = asOfUtc;
            var detail = _detailsBySymbol.Values.FirstOrDefault(candidate => candidate.SecurityId == securityId);
            return Task.FromResult(detail is null
                ? null
                : new SecurityMasterReportingReference(detail, _economicsBySecurityId.GetValueOrDefault(securityId),
                    asOfUtc, SecurityMasterReportingResolutionMode.HistoricalEvent, detail.Version, detail.Version, detail.EffectiveFrom));
        }

        public Task<SecurityMasterReportingReference?> GetReportingReferenceByIdentifierAsOfAsync(
            SecurityIdentifierKind identifierKind,
            string identifierValue,
            string? provider,
            DateTimeOffset asOfUtc,
            CancellationToken ct = default)
        {
            ReportingReferenceCalls++;
            LastReportingAsOf = asOfUtc;
            if (_reportingReferencesBySymbol is not null)
            {
                return Task.FromResult(
                    _reportingReferencesBySymbol.TryGetValue(identifierValue, out var reference)
                        ? reference
                        : null);
            }

            if (!_detailsBySymbol.TryGetValue(identifierValue, out var detail))
            {
                return Task.FromResult<SecurityMasterReportingReference?>(null);
            }

            _economicsBySecurityId.TryGetValue(detail.SecurityId, out var economicDefinition);
            return Task.FromResult<SecurityMasterReportingReference?>(new SecurityMasterReportingReference(
                detail,
                economicDefinition,
                asOfUtc,
                SecurityMasterReportingResolutionMode.HistoricalEvent,
                EventGlobalSequence: detail.Version,
                EventStreamVersion: detail.Version,
                EventTimestamp: detail.EffectiveFrom));
        }

        public Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
            => Task.FromResult<TradingParametersDto?>(null);

        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CorporateActionDto>>([]);

        public Task<PreferredEquityTermsDto?> GetPreferredEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<PreferredEquityTermsDto?>(null);

        public Task<ConvertibleEquityTermsDto?> GetConvertibleEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<ConvertibleEquityTermsDto?>(null);
    }
    [Fact]
    public async Task GenerateAsync_WithMissingSecurityMetadata_UsesDeterministicUnclassifiedFallback()
    {
        var securityMaster = Substitute.For<SecurityMasterQueryService>();
        securityMaster
            .GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker,
                "UNKN",
                null,
                Arg.Any<CancellationToken>(),
                Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityDetailDto(
                SecurityId: Guid.NewGuid(),
                AssetClass: null!,
                Status: SecurityStatusDto.Active,
                DisplayName: null!,
                Currency: null!,
                CommonTerms: JsonSerializer.SerializeToElement(new { }),
                AssetSpecificTerms: JsonSerializer.SerializeToElement(new { }),
                Identifiers: [],
                Aliases: [],
                Version: 1,
                EffectiveFrom: DateTimeOffset.UtcNow.AddDays(-10),
                EffectiveTo: null));

        var service = new ReportGenerationService(securityMaster);
        var book = BuildFundLedger("fund-report-1", ("UNKN", 125m));

        var report = await service.GenerateAsync(new ReportRequest(
            FundId: "fund-report-1",
            AsOf: new DateTimeOffset(2026, 4, 20, 0, 0, 0, TimeSpan.Zero),
            FundLedger: book));

        report.TrialBalance.Should().ContainSingle(r => r.Symbol == "UNKN");
        var row = report.TrialBalance.Single(r => r.Symbol == "UNKN");
        row.Symbol.Should().Be("UNKN");
        row.AssetClass.Should().BeNull();
        row.DisplayName.Should().BeNull();
        row.Currency.Should().BeNull();

        report.AssetClassSections.Should().ContainSingle();
        report.AssetClassSections[0].AssetClass.Should().Be("Unclassified");
        report.AssetClassSections[0].Rows.Should().ContainSingle(r => r.Symbol == "UNKN");
        report.SnapshotReceipt!.CertificationStatus.Should().Be(
            ReportingSnapshotCertificationStatus.NonCertifiable);
        report.SnapshotReceipt.CertificationBlockers.Should().Contain(
            "security-master-non-historical:UNKN:LegacyQueryFallback");
    }

    [Fact]
    public async Task GenerateAsync_PreservesIdentifierMappedRows_AndNullHandlingAcrossMultipleSymbols()
    {
        var securityMaster = Substitute.For<SecurityMasterQueryService>();
        securityMaster
            .GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker,
                "AAPL",
                null,
                Arg.Any<CancellationToken>(),
                Arg.Any<DateTimeOffset?>())
            .Returns(BuildDetail("Equity", "Apple Inc.", "USD"));
        securityMaster
            .GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker,
                "CUSIP_037833100",
                null,
                Arg.Any<CancellationToken>(),
                Arg.Any<DateTimeOffset?>())
            .Returns(BuildDetail("Equity", "Apple Legacy Line", null));

        var service = new ReportGenerationService(securityMaster);
        var book = BuildFundLedger(
            "fund-report-2",
            ("AAPL", 300m),
            ("CUSIP_037833100", 50m));

        var report = await service.GenerateAsync(new ReportRequest(
            FundId: "fund-report-2",
            AsOf: new DateTimeOffset(2026, 4, 20, 0, 0, 0, TimeSpan.Zero),
            FundLedger: book));

        report.TrialBalance.Where(row => row.Symbol is not null).Should().HaveCount(2);
        report.TrialBalance.Should().Contain(row =>
            row.Symbol == "AAPL" &&
            row.AssetClass == "Equity" &&
            row.DisplayName == "Apple Inc." &&
            row.Currency == "USD");
        report.TrialBalance.Should().Contain(row =>
            row.Symbol == "CUSIP_037833100" &&
            row.AssetClass == "Equity" &&
            row.DisplayName == "Apple Legacy Line" &&
            row.Currency == null);
    }

    private static FundLedgerBook BuildFundLedger(string fundId, params (string Symbol, decimal Balance)[] rows)
    {
        var book = new FundLedgerBook(fundId);
        var asOf = new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero);

        foreach (var (symbol, balance) in rows)
        {
            var securityAccount = new LedgerAccount($"Security:{symbol}", LedgerAccountType.Asset, symbol);
            var offsetAccount = new LedgerAccount($"Offset:{symbol}", LedgerAccountType.Equity);
            book.FundLedger.PostLines(asOf, $"seed-{symbol}", [(securityAccount, balance, 0m), (offsetAccount, 0m, balance)]);
        }

        return book;
    }

    private static SecurityDetailDto BuildDetail(string assetClass, string displayName, string? currency)
        => new(
            SecurityId: Guid.NewGuid(),
            AssetClass: assetClass,
            Status: SecurityStatusDto.Active,
            DisplayName: displayName,
            Currency: currency!,
            CommonTerms: JsonSerializer.SerializeToElement(new { }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { }),
            Identifiers: [],
            Aliases: [],
            Version: 1,
            EffectiveFrom: DateTimeOffset.UtcNow.AddDays(-5),
            EffectiveTo: null);
}
