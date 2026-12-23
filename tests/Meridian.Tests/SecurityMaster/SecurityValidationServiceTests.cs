using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.SecurityMaster;
using Meridian.ReferenceData.SecurityMaster;
using Meridian.Storage;
using Meridian.Storage.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Scenario tests for Security Master validation failures that would otherwise flow into
/// run inputs, lots, ledger postings, reconciliation breaks, or report-pack evidence.
/// </summary>
public sealed class SecurityValidationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Scenario_DuplicateCanonicalIdentifier_ProducesCriticalIssueWithEvidenceLink()
    {
        var securityA = Guid.NewGuid();
        var securityB = Guid.NewGuid();
        var duplicateIsin = "US0378331005";

        var first = CreateProjection(
            securityA,
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Isin, duplicateIsin, isPrimary: true)]);
        var second = CreateProjection(
            securityB,
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Isin, duplicateIsin, isPrimary: true)]);

        var store = Substitute.For<ISecurityMasterStore>();
        store.GetProjectionAsync(securityA, Arg.Any<CancellationToken>()).Returns(first);
        store.FindIdentifierCandidatesAsync(
                Arg.Is<IReadOnlyList<SecurityIdentifierDto>>(identifiers => identifiers.Single().Value == duplicateIsin),
                Arg.Is<IReadOnlyCollection<Guid>>(excluded => excluded.Single() == securityA),
                Arg.Any<CancellationToken>())
            .Returns([second]);

        var service = new SecurityValidationService(store, AssetClassValidatorRegistry.CreateDefault());

        var report = await service.ValidateSecurityAsync(securityA);

        report.SecurityId.Should().Be(securityA);
        report.HasBlockingIssues.Should().BeTrue();
        report.CriticalIssueCount.Should().Be(1);

        var issue = report.Issues.Should()
            .ContainSingle(static item => item.Code == "SM_DUPLICATE_CANONICAL_IDENTIFIER")
            .Which;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Critical);
        issue.Title.Should().Contain("Canonical identifier");
        issue.AffectedFields.Should().Contain("identifiers.Isin");
        issue.SuggestedAction.Should().NotBeNullOrWhiteSpace();
        issue.EvidenceLinks.Should().ContainSingle(link =>
            link.EvidenceKind == "SecurityMasterRecord"
            && link.EvidenceId == securityB.ToString()
            && link.Route == $"/api/security-master/{securityB}");
        _ = store.DidNotReceive().LoadAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Scenario_DuplicateFigiAcrossRecords_ProducesCriticalCollisionIssue()
    {
        var securityA = Guid.NewGuid();
        var securityB = Guid.NewGuid();
        const string duplicateFigi = "BBG000B9XRY4"; // Valid FIGI check digit shared by two securities.

        var first = CreateProjection(
            securityA,
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Figi, duplicateFigi, isPrimary: true)]);
        var second = CreateProjection(
            securityB,
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Figi, duplicateFigi, isPrimary: true)]);

        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(first, [first, second], Now);

        var issue = report.Issues.Should()
            .ContainSingle(static item => item.Code == "SM_DUPLICATE_CANONICAL_IDENTIFIER")
            .Which;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Critical);
        issue.AffectedFields.Should().Contain("identifiers.Figi");
        issue.EvidenceLinks.Should().Contain(link => link.EvidenceId == securityB.ToString());
    }

    [Fact]
    public void Scenario_SameCanonicalValueWithDifferentProvidersOnOneRecord_IsFlaggedAsDuplicate()
    {
        // A canonical identifier (ISIN) is provider-independent, so repeating the same value with
        // a different provider annotation on one record must still trip in-record duplicate
        // detection — provider only distinguishes ProviderSymbol identities.
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [
                CreateIdentifier(SecurityIdentifierKind.Isin, "US0378331005", isPrimary: true),
                CreateIdentifier(SecurityIdentifierKind.Isin, "US0378331005", isPrimary: false, provider: "Bloomberg")
            ]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_IDENTIFIER_DUPLICATE_ACTIVE"
            && issue.Severity == SecurityValidationSeverityDto.Error);
    }

    [Fact]
    public void Scenario_InvalidLeiCheckDigit_ProducesStructuredIdentifierFormatIssue()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [
                CreateIdentifier(SecurityIdentifierKind.Isin, "US0378331005", isPrimary: true),
                CreateIdentifier(SecurityIdentifierKind.Lei, "HWUPKR0MPOU8FGXBT395", isPrimary: false)
            ]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_IDENTIFIER_FORMAT_INVALID"
            && issue.Severity == SecurityValidationSeverityDto.Error
            && issue.Message.Contains("Lei", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scenario_InvalidOptionTerms_ProducesStructuredAssetClassIssues()
    {
        var securityId = Guid.NewGuid();
        var record = CreateProjection(
            securityId,
            "Option",
            [CreateIdentifier(SecurityIdentifierKind.ProviderSymbol, "AAPL260620C00100000", isPrimary: true, provider: "OPRA")],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                putCall = "Sideways",
                strike = 0m,
                expiry = "not-a-date",
                multiplier = 0m,
                valuationProfile = new { pricingSource = "OPRA" },
                accountingClassification = "DerivativeAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.SecurityId.Should().Be(securityId);
        report.HasBlockingIssues.Should().BeTrue();
        report.ErrorIssueCount.Should().BeGreaterThanOrEqualTo(5);

        report.Issues.Select(static issue => issue.Code).Should().Contain(
            SchemaTermsAssetClassValidator.RequiredCode,
            "SM_OPTION_PUT_CALL_INVALID",
            "SM_OPTION_STRIKE_INVALID",
            SchemaTermsAssetClassValidator.TypeCode,
            "SM_OPTION_MULTIPLIER_INVALID",
            "__VACUITY_PROBE__");

        report.Issues
            .Where(static issue => issue.Code.StartsWith("SM_OPTION_", StringComparison.Ordinal))
            .Should()
            .OnlyContain(static issue =>
                issue.Severity == SecurityValidationSeverityDto.Error
                && issue.AffectedFields.Count > 0
                && !string.IsNullOrWhiteSpace(issue.SuggestedAction));
    }

    [Fact]
    public void Scenario_OptionTermsHiddenInProfileFields_BlockValidationReadiness()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Option",
            [CreateIdentifier(SecurityIdentifierKind.ProviderSymbol, "AAPL260620C00100000", isPrimary: true, provider: "OPRA")],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                profileFields = new
                {
                    underlyingId = Guid.NewGuid(),
                    putCall = "Call",
                    strike = 100m,
                    expiry = "2026-06-20",
                    multiplier = 100m
                },
                valuationProfile = new { pricingSource = "OPRA" },
                accountingClassification = "DerivativeAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.HasBlockingIssues.Should().BeTrue();
        report.Issues.Select(static issue => issue.Code).Should().Contain(
            SchemaTermsAssetClassValidator.RequiredCode,
            "SM_OPTION_PUT_CALL_INVALID",
            "SM_OPTION_STRIKE_INVALID",
            SchemaTermsAssetClassValidator.TypeCode,
            "SM_OPTION_MULTIPLIER_INVALID");
    }

    [Fact]
    public void Scenario_UnsupportedAssetClass_ProducesActionableRegistryIssue()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "PrivatePlacement",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "PRIVATE-001", isPrimary: true)]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        var issue = report.Issues.Should()
            .ContainSingle(static item => item.Code == "SM_ASSET_CLASS_UNSUPPORTED")
            .Which;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Error);
        issue.Message.Should().Contain("PrivatePlacement");
        issue.SuggestedAction.Should().Contain("Register an asset-class validator");
    }

    [Theory]
    [InlineData("Cmo")]
    [InlineData("Clo")]
    [InlineData("MortgageBacked")]
    [InlineData("AssetBacked")]
    [InlineData("InterestOnly")]
    [InlineData("MBS")]
    [InlineData("ABS")]
    [InlineData("CMBS")]
    [InlineData(" cLo ")]
    [InlineData("Mortgage Backed Security")]
    [InlineData("Agency MBS")]
    public void Scenario_BondWithSecuritizedSubclass_IsRejectedAsNonCanonical(string subclass)
    {
        // ADR-022: StructuredCredit is the one canonical home for securitized products; a Bond
        // classified into a securitized subclass is a label cash-flow/amortization math cannot act
        // on and a second modeling route the partition cannot tolerate.
        var record = CreateProjection(
            Guid.NewGuid(),
            "Bond",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "38259P508", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                maturity = "2049-06-25",
                couponType = "Floating",
                floatingIndex = "SOFR",
                isCallable = false,
                subclass,
                valuationProfile = new { pricingSource = "TestMarks" },
                accountingClassification = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        var issue = report.Issues.Should()
            .ContainSingle(static item => item.Code == "SM_BOND_SECURITIZED_SUBCLASS_NONCANONICAL")
            .Which;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Error);
        issue.Message.Should().Contain(subclass);
        issue.SuggestedAction.Should().Contain("StructuredCredit");
    }

    [Fact]
    public void Scenario_ConventionalBondSubclasses_AreNotFlaggedByCanonicalHomeRule()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Bond",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                maturity = "2031-06-30",
                couponType = "Fixed",
                couponRate = 4.25m,
                isCallable = false,
                subclass = "Corporate",
                valuationProfile = new { pricingSource = "TestMarks" },
                accountingClassification = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().NotContain(static issue =>
            issue.Code == "SM_BOND_SECURITIZED_SUBCLASS_NONCANONICAL");
    }

    [Fact]
    public void Scenario_BondWithBankLoanSubclass_IsRejectedAsNonCanonical()
    {
        var record = CreateProjection(
            Guid.NewGuid(), "Bond",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "LOAN-001", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new { maturity = "2031-06-15", subclass = "BankLoan" }));
        var report = new SecurityValidationService(Substitute.For<ISecurityMasterStore>(), AssetClassValidatorRegistry.CreateDefault())
            .ValidateRecord(record, [record], Now);

        report.Issues.Should().ContainSingle(issue => issue.Code == "SM_BOND_BANK_LOAN_SUBCLASS_NONCANONICAL")
            .Which.Severity.Should().Be(SecurityValidationSeverityDto.Error);
    }

    [Theory]
    [InlineData("CLO")]
    [InlineData("MortgageBacked")]
    public void Scenario_OtherSecurityCannotBypassStructuredCreditHome(string category)
    {
        var record = CreateProjection(
            Guid.NewGuid(), "OtherSecurity",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "STRUCT-001", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new { category }));
        var report = new SecurityValidationService(Substitute.For<ISecurityMasterStore>(), AssetClassValidatorRegistry.CreateDefault())
            .ValidateRecord(record, [record], Now);

        report.Issues.Should().ContainSingle(issue => issue.Code == "SM_OTHER_SECURITY_SECURITIZED_NONCANONICAL")
            .Which.Severity.Should().Be(SecurityValidationSeverityDto.Error);
    }

    [Fact]
    public void Scenario_StableNavInvestmentFund_IsSteeredTowardMoneyMarketFund()
    {
        // ADR-022: MoneyMarketFund is the canonical home for stable-NAV vehicles. Warning severity:
        // the InvestmentFundTerms contract documents the flag, so records are steered, not blocked.
        var record = CreateProjection(
            Guid.NewGuid(),
            "InvestmentFund",
            [CreateIdentifier(SecurityIdentifierKind.Ticker, "GOVXX", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                fundType = "MutualFund",
                isStableNav = true,
                valuationProfile = new { pricingSource = "iMoneyNet" },
                accountingClassification = "CashEquivalent"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        var issue = report.Issues.Should()
            .ContainSingle(static item => item.Code == "SM_INVESTMENT_FUND_STABLE_NAV_NONCANONICAL")
            .Which;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Warning);
        issue.SuggestedAction.Should().Contain("MoneyMarketFund");
        // Adding the InvestmentFund validator also closes the class's registry gap.
        report.Issues.Should().NotContain(static item => item.Code == "SM_ASSET_CLASS_UNSUPPORTED");
    }

    [Fact]
    public void Scenario_CustomAssetWithSecuritizedCategory_IsRejectedAsNonCanonical()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "CustomAsset",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "CLO-2026-A", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                category = "CLO",
                valuationProfile = new { pricingSource = "Dealer" },
                accountingClassification = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        var issue = report.Issues.Should()
            .ContainSingle(static item => item.Code == "SM_CUSTOM_ASSET_SECURITIZED_NONCANONICAL")
            .Which;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Error);
        issue.SuggestedAction.Should().Contain("StructuredCredit");
    }

    [Fact]
    public void Scenario_CustomAssetWithSecuritizedAccountingClassification_IsRejectedAsNonCanonical()
    {
        var record = CreateProjection(
            Guid.NewGuid(), "CustomAsset",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "STRUCT-ACCOUNTING", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new { category = "Private", accountingClassification = "Agency MBS" }));
        var report = new SecurityValidationService(Substitute.For<ISecurityMasterStore>(), AssetClassValidatorRegistry.CreateDefault())
            .ValidateRecord(record, [record], Now);

        report.Issues.Should().ContainSingle(issue => issue.Code == "SM_CUSTOM_ASSET_SECURITIZED_NONCANONICAL")
            .Which.Severity.Should().Be(SecurityValidationSeverityDto.Error);
    }

    [Fact]
    public async Task Scenario_CancelledValidation_StopsBeforeStoreRead()
    {
        var store = Substitute.For<ISecurityMasterStore>();
        var service = new SecurityValidationService(store, AssetClassValidatorRegistry.CreateDefault());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => service.ValidateSecurityAsync(Guid.NewGuid(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Scenario_PendingOperatorOverride_ProducesApprovalIssue()
    {
        var securityId = Guid.NewGuid();
        var record = CreateProjection(
            securityId,
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Ticker, "AAPL", isPrimary: true)]);
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>()).Returns(record);
        var overridesStore = Substitute.For<IOperatorOverridesStore>();
        overridesStore.GetAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(new OperatorOverridesDto(
                securityId,
                new Dictionary<string, string> { ["sector"] = "Technology" },
                "operator",
                Now)
            {
                ApprovalStatus = SecurityOverrideApprovalStatusDto.Pending,
                ReasonCode = "CLASSIFICATION_CORRECTION"
            });
        var service = new SecurityValidationService(
            store,
            AssetClassValidatorRegistry.CreateDefault(),
            overridesStore);

        var report = await service.ValidateSecurityAsync(securityId);

        report.HasBlockingIssues.Should().BeTrue();
        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_OVERRIDE_APPROVAL_REQUIRED"
            && issue.Severity == SecurityValidationSeverityDto.Error
            && issue.EvidenceLinks.Any(link => link.EvidenceKind == "SecurityOperatorOverride"));
        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_OVERRIDE_AUDIT_TRAIL_MISSING"
            && issue.Severity == SecurityValidationSeverityDto.Warning);
        var auditTrailIssue = report.Issues.Single(issue => issue.Code == "SM_OVERRIDE_AUDIT_TRAIL_MISSING");
        auditTrailIssue.SuggestedAction.Should().Contain("operator review");
        auditTrailIssue.SuggestedAction.Should().NotContain("governance review");
    }

    [Fact]
    public async Task Scenario_FileSnapshotStore_AppendsImmutableValidationSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-security-validation-{Guid.NewGuid():N}");
        try
        {
            var store = new FileSecurityValidationSnapshotStore(new StorageOptions { RootPath = root });
            var report = new SecurityValidationReportDto(
                SecurityId: Guid.Parse("33333333-3333-3333-3333-333333333333"),
                Scope: "Security",
                EvaluatedAtUtc: Now,
                HasBlockingIssues: true,
                CriticalIssueCount: 0,
                ErrorIssueCount: 1,
                Issues:
                [
                    SecurityValidationIssueFactoryForTests.Issue(
                        "SM_IDENTIFIER_MISSING",
                        "Active identifier is missing")
                ]);

            var snapshot = await store.RecordAsync(
                report,
                new SecurityValidationSnapshotRequestDto(
                    SecurityValidationWorkflowDto.ReportPackEvidence,
                    "report-1",
                    "reviewer",
                    "Governance report-pack evidence gate.",
                    []));

            snapshot.SnapshotId.Should().NotBe(Guid.Empty);
            snapshot.ReportHashSha256.Should().HaveLength(64);
            var file = Directory.GetFiles(
                Path.Combine(root, "governance", "security-master", "validation-snapshots"),
                "*.jsonl").Should().ContainSingle().Which;
            var line = File.ReadLines(file).Should().ContainSingle().Which;
            line.Should().Contain("SM_IDENTIFIER_MISSING");
            line.Should().Contain("report-1");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void Scenario_InvalidCusip_ProducesStructuredIdentifierFormatIssue()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "03783310X", isPrimary: true)]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_IDENTIFIER_FORMAT_INVALID"
            && issue.Severity == SecurityValidationSeverityDto.Error
            && issue.Message.Contains("CUSIP", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scenario_InvalidOccOptionSymbol_ProducesStructuredIdentifierFormatIssue()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Option",
            [CreateIdentifier(SecurityIdentifierKind.OccOptionSymbol, "AAPL240621X00150000", isPrimary: true)]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_IDENTIFIER_FORMAT_INVALID"
            && issue.Severity == SecurityValidationSeverityDto.Error
            && issue.Message.Contains("OccOptionSymbol", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scenario_IdentifierEffectiveWindowEndsBeforeItBegins_ProducesDateRangeIssue()
    {
        var validFrom = new DateTimeOffset(2026, 5, 20, 0, 0, 0, TimeSpan.Zero);
        var record = CreateProjection(
            Guid.NewGuid(),
            "Bond",
            [
                new SecurityIdentifierDto(
                    SecurityIdentifierKind.Cusip,
                    "037833100",
                    true,
                    validFrom,
                    validFrom.AddDays(-1))
            ]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_IDENTIFIER_EFFECTIVE_WINDOW_INVALID"
            && issue.Severity == SecurityValidationSeverityDto.Error
            && issue.Message.Contains("expires on or before", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scenario_OccOptionSymbolOnBond_ProducesAssetClassMismatchWarning()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Bond",
            [CreateIdentifier(SecurityIdentifierKind.OccOptionSymbol, "AAPL240621C00150000", isPrimary: true)]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_OCC_SYMBOL_ASSET_CLASS_MISMATCH"
            && issue.Severity == SecurityValidationSeverityDto.Warning);
    }

    private const string SyntheticUti = "MERIDIANSYNTH0000183TRADE20261105SWAP0001";

    [Fact]
    public void Scenario_UtiOnEquity_ProducesRegulatoryIdentifierAssetClassMismatchWarning()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [
                CreateIdentifier(SecurityIdentifierKind.Isin, "US0378331005", isPrimary: true),
                CreateIdentifier(SecurityIdentifierKind.Uti, SyntheticUti, isPrimary: false)
            ]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().ContainSingle(issue =>
            issue.Code == "SM_REGULATORY_IDENTIFIER_ASSET_CLASS_MISMATCH"
            && issue.Severity == SecurityValidationSeverityDto.Warning
            && issue.Message.Contains("Swap", StringComparison.Ordinal));
    }

    [Fact]
    public void Scenario_UtiAndUpiOnSwap_ProduceNoAssetClassMismatch()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Swap",
            [
                CreateIdentifier(SecurityIdentifierKind.Uti, SyntheticUti, isPrimary: true),
                CreateIdentifier(SecurityIdentifierKind.Upi, "QZRBG6ZTKS42", isPrimary: false)
            ]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().NotContain(issue =>
            issue.Code == "SM_REGULATORY_IDENTIFIER_ASSET_CLASS_MISMATCH"
            || issue.Code == "SM_SHARED_IDENTIFIER_NOT_PRIMARY"
            || issue.Code == "SM_IDENTIFIER_FORMAT_INVALID");
    }

    [Fact]
    public void Scenario_UpiAsPrimaryIdentifier_IsRefused()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Swap",
            [CreateIdentifier(SecurityIdentifierKind.Upi, "QZRBG6ZTKS42", isPrimary: true)]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().ContainSingle(issue =>
            issue.Code == "SM_SHARED_IDENTIFIER_NOT_PRIMARY"
            && issue.Severity == SecurityValidationSeverityDto.Error);
    }

    [Fact]
    public void Scenario_TwoSwapsSharingAUpi_AreNotDuplicates_ButSharingAUtiIs()
    {
        var securityA = Guid.NewGuid();
        var securityB = Guid.NewGuid();
        var first = CreateProjection(
            securityA,
            "Swap",
            [
                CreateIdentifier(SecurityIdentifierKind.Uti, SyntheticUti, isPrimary: true),
                CreateIdentifier(SecurityIdentifierKind.Upi, "QZRBG6ZTKS42", isPrimary: false)
            ]);
        var second = CreateProjection(
            securityB,
            "Swap",
            [
                CreateIdentifier(SecurityIdentifierKind.Uti, SyntheticUti, isPrimary: true),
                CreateIdentifier(SecurityIdentifierKind.Upi, "QZRBG6ZTKS42", isPrimary: false)
            ]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(first, [first, second], Now);

        var duplicates = report.Issues.Where(static issue => issue.Code == "SM_DUPLICATE_CANONICAL_IDENTIFIER").ToArray();
        duplicates.Should().ContainSingle();
        duplicates[0].AffectedFields.Should().Contain("identifiers.Uti");
    }

    [Fact]
    public void Scenario_NonCanonicalIsinFormatting_ProducesNormalizationWarning()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Isin, "us-0378331005", isPrimary: true)]);
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_IDENTIFIER_NORMALIZATION_RECOMMENDED"
            && issue.Severity == SecurityValidationSeverityDto.Warning
            && issue.Message.Contains("US0378331005", StringComparison.Ordinal));
    }

    [Fact]
    public void Scenario_MissingAssetSpecificSchemaVersion_ProducesCompatibilityWarning()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Ticker, "AAPL", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                classification = "Common",
                accountingClassification = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_ASSET_SPECIFIC_SCHEMA_VERSION_MISSING"
            && issue.Severity == SecurityValidationSeverityDto.Warning
            && issue.AffectedFields.Contains("assetSpecificTerms.schemaVersion"));
    }

    [Fact]
    public void Scenario_MissingTermsFormat_ProducesABlockingErrorThatInfersNoFamily()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Ticker, "AAPL", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                classification = "Common",
                accountingClassification = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        // ADR-024 amendment 2026-11-13 step 5: live readers and the store refuse an untagged
        // payload, so the finding is an error and names no inferred family.
        var issue = report.Issues.Should().ContainSingle(static issue => issue.Code == "SM_ASSET_SPECIFIC_TERMS_FORMAT_MISSING").Subject;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Error);
        issue.AffectedFields.Should().Contain($"assetSpecificTerms.{SecurityTermsEnvelope.FormatKey}");
        issue.Message.Should().Contain("no longer infers").And.NotContain($"'{SecurityTermsFormats.Flat}'");
        issue.SuggestedAction.Should().Contain($"'{SecurityTermsFormats.Flat}' or '{SecurityTermsFormats.CustomProfile}'")
            .And.Contain($"'{SecurityTermsFormats.Economic}' is not accepted on writes",
                "the remediation names only the families a write accepts");
        report.HasBlockingIssues.Should().BeTrue("an untagged payload is refused by every live reader");
    }

    [Fact]
    public void Scenario_DeclaredTermsFormat_ProducesNoFormatIssue()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Ticker, "AAPL", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["schemaVersion"] = 1,
                [SecurityTermsEnvelope.FormatKey] = SecurityTermsFormats.Flat,
                [SecurityTermsEnvelope.AssetClassTermsVersionKey] = SecurityAssetClassCatalog.GetOrDefault("Equity").TermsVersion,
                ["classification"] = "Common",
                ["accountingClassification"] = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().NotContain(static issue => issue.Code.StartsWith("SM_ASSET_SPECIFIC_TERMS_FORMAT_", StringComparison.Ordinal));
    }

    [Fact]
    public void Scenario_UnknownTermsFormat_ProducesError()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [CreateIdentifier(SecurityIdentifierKind.Ticker, "AAPL", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["schemaVersion"] = 1,
                [SecurityTermsEnvelope.FormatKey] = "tabular",
                ["classification"] = "Common",
                ["accountingClassification"] = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        var issue = report.Issues.Should().ContainSingle(static issue => issue.Code == "SM_ASSET_SPECIFIC_TERMS_FORMAT_UNKNOWN").Subject;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Error);
        issue.Message.Should().Contain("'tabular'");
        issue.SuggestedAction.Should().Contain($"'{SecurityTermsFormats.Flat}' or '{SecurityTermsFormats.CustomProfile}'")
            .And.Contain($"'{SecurityTermsFormats.Economic}' is not accepted on writes",
                "the remediation names only the families a write accepts")
            .And.NotContain($"one of {string.Join(", ", SecurityTermsFormats.All)}");
    }

    [Fact]
    public void Scenario_UnsupportedAssetSpecificSchemaVersion_ProducesCompatibilityError()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "Bond",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 7,
                maturity = "2030-01-01",
                accountingClassification = "TradingAsset"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_ASSET_SPECIFIC_SCHEMA_VERSION_UNSUPPORTED"
            && issue.Severity == SecurityValidationSeverityDto.Error
            && issue.Message.Contains("schemaVersion '7'", StringComparison.Ordinal));
    }

    [Fact]
    public void Scenario_PrimaryIdentifierProjectionMismatch_ProducesActionableError()
    {
        var activePrimaryIdentifier = CreateIdentifier(SecurityIdentifierKind.Isin, "US0378331005", isPrimary: true);
        var record = CreateProjection(
            Guid.NewGuid(),
            "Equity",
            [activePrimaryIdentifier]) with
        {
            PrimaryIdentifierKind = SecurityIdentifierKind.Ticker.ToString(),
            PrimaryIdentifierValue = "AAPL"
        };
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_PRIMARY_IDENTIFIER_PROJECTION_MISMATCH"
            && issue.Severity == SecurityValidationSeverityDto.Error
            && issue.AffectedFields.Contains("primaryIdentifierKind")
            && issue.AffectedFields.Contains("primaryIdentifierValue"));
    }

    [Fact]
    public void Scenario_SeededCustomAssetProfiles_AreApprovedAndVersioned()
    {
        var catalog = StaticSecurityAssetProfileCatalog.CreateDefault();

        var profiles = catalog.GetProfiles();

        profiles.Should().HaveCount(5);
        profiles.Should().OnlyContain(static profile =>
            profile.Version == 1
            && profile.Status == SecurityAssetProfileStatusDto.Approved
            && profile.Fields.All(field => !string.IsNullOrWhiteSpace(field.Key)));
        profiles.Select(static profile => profile.ProfileId).Should().Contain(
            "structured-credit-io-po",
            "real-estate-holding",
            "private-fund-interest",
            "private-company-equity",
            "co-invest-spv",
            "__VACUITY_PROBE__");
    }

    [Fact]
    public void Scenario_ProfileBackedCustomAsset_WithApprovedPinnedVersion_PassesCustomProfileValidation()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "CustomAsset",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "PFI-001", isPrimary: true)],
            assetSpecificTerms: CreatePrivateFundProfileTerms(includeNavDate: true));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().NotContain(static issue => issue.Code.StartsWith("SM_CUSTOM_PROFILE_", StringComparison.Ordinal));
        report.Issues.Should().NotContain(static issue => issue.Code == "SM_ASSET_SPECIFIC_SCHEMA_VERSION_UNSUPPORTED");
    }

    [Fact]
    public void Scenario_ProfileBackedCustomAsset_MissingRequiredFieldAndIdentifierCoverage_BlocksReadiness()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "CustomAsset",
            [CreateIdentifier(SecurityIdentifierKind.ProviderSymbol, "PFI-001", isPrimary: true, provider: "manual")],
            assetSpecificTerms: CreatePrivateFundProfileTerms(includeNavDate: false));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.HasBlockingIssues.Should().BeTrue();
        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_CUSTOM_PROFILE_FIELD_REQUIRED"
            && issue.AffectedFields.Contains("assetSpecificTerms.profileFields.navDate"));
        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_CUSTOM_PROFILE_IDENTIFIER_COVERAGE_MISSING"
            && issue.AffectedFields.Contains("identifiers.InternalCode"));
    }

    [Fact]
    public void Scenario_StructuredCreditProfile_InvalidFactorRange_ProducesNoCodeRangeIssue()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "CustomAsset",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.CustomAssetProfileTerms,
                customProfileId = "structured-credit-io-po",
                profileVersion = 1,
                category = "StructuredCredit",
                valuationProfile = new { pricingSource = "Trustee" },
                accountingClassification = "StructuredCredit",
                profileApproval = new
                {
                    approvedBy = "risk-committee",
                    approvedAtUtc = Now,
                    approvalReference = "PROFILE-APPROVAL-1"
                },
                profileFields = new
                {
                    tranche = "IO-A",
                    poolId = "POOL-1",
                    currentFactor = 1.25m,
                    originalFace = 1000000m,
                    couponOrIndex = "WAC",
                    factorSchedule = "monthly-trustee",
                    collateralType = "MBS"
                }
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_CUSTOM_PROFILE_FIELD_RANGE_INVALID"
            && issue.AffectedFields.Contains("assetSpecificTerms.profileFields.currentFactor"));
    }

    [Fact]
    public void Scenario_StructuredCreditDirectTerms_MissingCollateralType_BlocksReadiness()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                tranche = "A-1",
                originalFace = 1000000m,
                currentFactor = 0.98m,
                couponOrIndex = "SOFR+250"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.HasBlockingIssues.Should().BeTrue();
        report.Issues.Should().Contain(issue =>
            issue.Code == SchemaTermsAssetClassValidator.RequiredCode
            && issue.AffectedFields.Contains("assetSpecificTerms.collateralType"));
    }

    [Fact]
    public void Scenario_StructuredCreditTypedTrancheTerms_OutOfRangeValuesBlockReadiness_AndNullsPass()
    {
        // Terms version 2: the typed tranche terms are optional, but when supplied they are
        // governed — the kind against its taxonomy, the attachment/detachment points as fractions.
        var invalid = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1000000m,
                couponOrIndex = "SOFR+250",
                structuredCreditKind = "SyntheticWidget",
                attachmentPoint = 12m,
                detachmentPoint = 0.2m,
                weightedAverageCoupon = -1m
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(invalid, [invalid], Now);

        report.HasBlockingIssues.Should().BeTrue();
        report.Issues.Select(static issue => issue.Code).Should().Contain(new[]
        {
            "SM_STRUCTURED_CREDIT_KIND_INVALID",
            "SM_STRUCTURED_CREDIT_ATTACHMENT_INVALID",
            "SM_STRUCTURED_CREDIT_WAC_INVALID"
        });
        report.Issues.Should().NotContain(static issue => issue.Code == "SM_STRUCTURED_CREDIT_DETACHMENT_INVALID");

        // The canonical serializer writes null for an unset optional term; that is "not supplied".
        var canonicalNulls = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1000000m,
                couponOrIndex = "SOFR+250",
                currentFactor = (decimal?)null,
                structuredCreditKind = (string?)null,
                attachmentPoint = (decimal?)null,
                detachmentPoint = (decimal?)null,
                weightedAverageCoupon = (decimal?)null,
                weightedAverageMaturityMonths = (int?)null,
                weightedAverageLoanAgeMonths = (int?)null,
                reinvestmentPeriodEnd = (string?)null,
                nonCallPeriodEnd = (string?)null
            }));

        service.ValidateRecord(canonicalNulls, [canonicalNulls], Now).Issues
            .Should().NotContain(static issue => issue.Code.StartsWith("SM_STRUCTURED_CREDIT_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("someday", SchemaTermsAssetClassValidator.TypeCode)]
    [InlineData("2037-01-15", "SM_STRUCTURED_CREDIT_ISSUE_DATE_INVALID")]
    public void Scenario_StructuredCreditIssueDate_MustBeADateOnOrBeforeMaturity(string issueDate, string code)
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1000000m,
                couponOrIndex = "SOFR+250",
                maturity = "2036-01-15",
                issueDate
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        service.ValidateRecord(record, [record], Now).Issues.Should().Contain(issue => issue.Code == code);
    }

    [Fact]
    public void Scenario_StructuredCreditMalformedPeriodEndAndSeniority_BlockReadiness()
    {
        // The ordering rule reads an unparseable date as "not supplied", so a malformed period end
        // on an imported or restored row needs its own rule to be reported.
        var malformed = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1000000m,
                couponOrIndex = "SOFR+250",
                maturity = "2036-01-15",
                seniority = 42,
                reinvestmentPeriodEnd = "someday",
                nonCallPeriodEnd = "2028-01-15"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(malformed, [malformed], Now);

        report.HasBlockingIssues.Should().BeTrue();
        report.Issues.Should().ContainSingle(static item => item.Code == SchemaTermsAssetClassValidator.TypeCode
            && item.AffectedFields.Contains("assetSpecificTerms.reinvestmentPeriodEnd"));
        report.Issues.Should().ContainSingle(static item => item.Code == SchemaTermsAssetClassValidator.TypeCode
            && item.AffectedFields.Contains("assetSpecificTerms.seniority"));
        report.Issues.Should().NotContain(static item =>
            item.Code == "SM_STRUCTURED_CREDIT_NON_CALL_END_NOT_A_DATE" || item.Code == "SM_STRUCTURED_CREDIT_REINVESTMENT_END_INVALID");
    }

    [Theory]
    [InlineData(0.05, 0.02, false)]
    [InlineData(0.03, 0.03, false)]
    [InlineData(0.02, 0.05, true)]
    public void Scenario_CollarStrikes_FloorAboveCapIsAnError(double capStrike, double floorStrike, bool expectIssue)
    {
        var collar = CreateProjection(
            Guid.NewGuid(),
            "CapFloor",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "COLLAR-1", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                capFloorType = "Collar",
                referenceIndex = "SOFR",
                capStrike = (decimal)capStrike,
                floorStrike = (decimal)floorStrike,
                notional = 10_000_000m,
                effectiveDate = "2026-04-01",
                maturityDate = "2031-04-01"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(collar, [collar], Now);

        var strikeIssues = report.Issues.Where(static item => item.Code == "SM_CAP_FLOOR_STRIKE_ORDER_INVALID").ToArray();
        strikeIssues.Any().Should().Be(expectIssue);
        strikeIssues.Should().OnlyContain(static item => item.Severity == SecurityValidationSeverityDto.Error);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(-0.0025, false)]
    [InlineData(0.0375, false)]
    public void Scenario_SwaptionStrike_IsRequiredButMayBeNegative(double? strikeRate, bool expectIssue)
    {
        var terms = new Dictionary<string, object?>
        {
            ["schemaVersion"] = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
            ["payerReceiver"] = "Receiver",
            ["expiry"] = "2027-03-15",
            ["underlyingMaturityDate"] = "2037-03-17",
            ["notional"] = 25_000_000m
        };
        if (strikeRate is { } strike)
        {
            terms["strikeRate"] = (decimal)strike;
        }

        var swaption = CreateProjection(
            Guid.NewGuid(),
            "Swaption",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "SWPN-2", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(terms));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(swaption, [swaption], Now);

        report.Issues.Any(static item => item.Code == SchemaTermsAssetClassValidator.RequiredCode && item.AffectedFields.Contains("assetSpecificTerms.strikeRate")).Should().Be(expectIssue);
    }

    [Theory]
    [InlineData("Cap", true, false, null)]
    [InlineData("Cap", false, false, "SM_CAP_FLOOR_CAP_STRIKE_REQUIRED")]
    [InlineData("Floor", false, true, null)]
    [InlineData("Floor", true, false, "SM_CAP_FLOOR_FLOOR_STRIKE_REQUIRED")]
    [InlineData("collar", true, false, "SM_CAP_FLOOR_FLOOR_STRIKE_REQUIRED")]
    [InlineData("Collar", false, true, "SM_CAP_FLOOR_CAP_STRIKE_REQUIRED")]
    public void Scenario_CapFloorStrikes_AreRequiredByType(string capFloorType, bool withCap, bool withFloor, string? expectedCode)
    {
        var terms = new Dictionary<string, object?>
        {
            ["schemaVersion"] = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
            ["capFloorType"] = capFloorType,
            ["referenceIndex"] = "SOFR",
            ["notional"] = 10_000_000m,
            ["effectiveDate"] = "2026-04-01",
            ["maturityDate"] = "2031-04-01"
        };
        if (withCap)
        {
            terms["capStrike"] = 0.05m;
        }

        if (withFloor)
        {
            terms["floorStrike"] = 0.02m;
        }

        var record = CreateProjection(
            Guid.NewGuid(),
            "CapFloor",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "CAPFLOOR-1", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(terms));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var strikeCodes = service.ValidateRecord(record, [record], Now).Issues
            .Select(static item => item.Code)
            .Where(static code => code is "SM_CAP_FLOOR_CAP_STRIKE_REQUIRED" or "SM_CAP_FLOOR_FLOOR_STRIKE_REQUIRED")
            .ToArray();

        if (expectedCode is null)
        {
            strikeCodes.Should().BeEmpty();
        }
        else
        {
            strikeCodes.Should().Equal(expectedCode);
        }
    }

    [Fact]
    public void Scenario_SwaptionUnderlyingEndingOnItsStart_IsBlocking()
    {
        var swaption = CreateProjection(
            Guid.NewGuid(),
            "Swaption",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "SWPN-3", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                payerReceiver = "Payer",
                strikeRate = 0.0375m,
                expiry = "2027-03-15",
                underlyingEffectiveDate = "2037-03-17",
                underlyingMaturityDate = "2037-03-17",
                notional = 25_000_000m
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(swaption, [swaption], Now);

        report.Issues.Should().Contain(static item => item.Code == "SM_SWAPTION_UNDERLYING_DATES_INVALID");
        report.HasBlockingIssues.Should().BeTrue();
    }

    [Fact]
    public void Scenario_SwaptionUnderlyingStartingBeforeExpiry_IsBlocking()
    {
        var swaption = CreateProjection(
            Guid.NewGuid(),
            "Swaption",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "SWPN-1", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                payerReceiver = "Payer",
                strikeRate = 0.0375m,
                expiry = "2027-03-15",
                underlyingEffectiveDate = "2027-01-15",
                underlyingMaturityDate = "2037-03-17",
                notional = 25_000_000m
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(swaption, [swaption], Now);

        report.Issues.Should().Contain(static item => item.Code == "SM_SWAPTION_EFFECTIVE_BEFORE_EXPIRY");
        report.HasBlockingIssues.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(-25.0, true)]
    [InlineData(0.0, false)]
    [InlineData(100.0, false)]
    public void Scenario_CreditDefaultSwapFixedCoupon_IsRequiredAndNonNegative(double? fixedCouponBps, bool expectIssue)
    {
        var terms = new Dictionary<string, object?>
        {
            ["schemaVersion"] = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
            ["referenceEntity"] = "Meridian Industries Inc",
            ["protectionSide"] = "Buy",
            ["notional"] = 10_000_000m,
            ["effectiveDate"] = "2026-03-20",
            ["maturityDate"] = "2031-06-20"
        };
        if (fixedCouponBps is { } coupon)
        {
            terms["fixedCouponBps"] = (decimal)coupon;
        }

        var cds = CreateProjection(
            Guid.NewGuid(),
            "CreditDefaultSwap",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "CDS-1", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(terms));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(cds, [cds], Now);

        var couponIssues = report.Issues.Where(static item => item.AffectedFields.Contains("assetSpecificTerms.fixedCouponBps")).ToArray();
        couponIssues.Any().Should().Be(expectIssue);
        couponIssues.Should().OnlyContain(static item => item.Severity == SecurityValidationSeverityDto.Error);
    }

    [Fact]
    public void Scenario_StructuredCreditFactorSchedulePointerWithoutEntries_WarnsButDoesNotBlock()
    {
        // The free-text factorSchedule is a trustee-report pointer; only dated factorScheduleEntries
        // drive paydown and cash-flow math. A pointer with no entries is steered, not blocked.
        var pointerOnly = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                termsFormat = SecurityTermsFormats.Flat,
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1000000m,
                couponOrIndex = "SOFR+250",
                maturity = "2036-01-15",
                factorSchedule = "monthly-trustee"
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(pointerOnly, [pointerOnly], Now);

        var issue = report.Issues.Should().ContainSingle(static item =>
            item.Code == "SM_STRUCTURED_CREDIT_FACTOR_ENTRIES_MISSING").Subject;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Warning);
        issue.AffectedFields.Should().BeEquivalentTo(new[] { "assetSpecificTerms.factorSchedule", "assetSpecificTerms.factorScheduleEntries" });
        report.HasBlockingIssues.Should().BeFalse();

        var backed = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1000000m,
                couponOrIndex = "SOFR+250",
                maturity = "2036-01-15",
                factorSchedule = "monthly-trustee",
                factorScheduleEntries = new[] { new { asOfDate = "2026-07-01", factor = 0.9825m } }
            }));

        service.ValidateRecord(backed, [backed], Now).Issues
            .Should().NotContain(static item => item.Code == "SM_STRUCTURED_CREDIT_FACTOR_ENTRIES_MISSING");
    }

    [Fact]
    public void Scenario_StructuredCreditAttachmentAboveDetachment_BlocksReadiness()
    {
        // Both points are valid fractions on their own; the loss interval they describe is not. The
        // domain command validator already refuses this on write, and readiness validation of
        // imported or restored rows must agree rather than certify an impossible tranche.
        var inverted = CreateProjection(
            Guid.NewGuid(),
            "StructuredCredit",
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                tranche = "A-1",
                collateralType = "CLO",
                originalFace = 1000000m,
                couponOrIndex = "SOFR+250",
                attachmentPoint = 0.8m,
                detachmentPoint = 0.2m
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(inverted, [inverted], Now);

        report.HasBlockingIssues.Should().BeTrue();
        var issue = report.Issues.Should().ContainSingle(static item =>
            item.Code == "SM_STRUCTURED_CREDIT_ATTACHMENT_ABOVE_DETACHMENT").Subject;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Error);
        issue.AffectedFields.Should().BeEquivalentTo(new[] { "assetSpecificTerms.attachmentPoint", "assetSpecificTerms.detachmentPoint" });
        report.Issues.Should().NotContain(static item =>
            item.Code == "SM_STRUCTURED_CREDIT_ATTACHMENT_INVALID" || item.Code == "SM_STRUCTURED_CREDIT_DETACHMENT_INVALID");
    }

    [Fact]
    public void Scenario_ProfileBackedPrivateFundInterest_AsFirstClass_UsesProfileFieldsForValidation()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "PrivateFundInterest",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "PFI-001", isPrimary: true)],
            assetSpecificTerms: CreatePrivateFundProfileTerms(includeNavDate: true));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().NotContain(static issue => issue.Code.StartsWith("SM_PRIVATE_FUND_", StringComparison.Ordinal));
        report.Issues.Should().NotContain(static issue => issue.Code == "SM_ASSET_SPECIFIC_SCHEMA_VERSION_UNSUPPORTED");
    }

    [Fact]
    public void Scenario_ProfileBackedOtherSecurity_MissingApprovalMetadata_BlocksGovernedUse()
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            "OtherSecurity",
            [CreateIdentifier(SecurityIdentifierKind.InternalCode, "SPV-001", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.CustomAssetProfileTerms,
                category = "PrivateFunds",
                customProfileId = "co-invest-spv",
                profileVersion = 1,
                valuationProfile = new { pricingSource = "SponsorReports" },
                accountingClassification = "PrivateInvestment",
                profileFields = new
                {
                    vehicle = "SPV I",
                    underlyingCompanyOrSecurity = "ExampleCo",
                    sponsor = "GP Capital",
                    commitment = 100000m,
                    economics = "80/20 carry",
                    reportingCadence = "Quarterly"
                }
            }));
        var service = new SecurityValidationService(
            Substitute.For<ISecurityMasterStore>(),
            AssetClassValidatorRegistry.CreateDefault());

        var report = service.ValidateRecord(record, [record], Now);

        report.Issues.Should().Contain(issue =>
            issue.Code == "SM_CUSTOM_PROFILE_APPROVAL_METADATA_REQUIRED"
            && issue.Severity == SecurityValidationSeverityDto.Error);
    }

    // ── Per-class terms version (ADR-024 decision 3) ───────────────────────────────────────────

    private const string TermsVersionBehind = "SM_ASSET_CLASS_TERMS_VERSION_BEHIND";

    private static SecurityProjectionRecord StructuredCreditTerms(string assetClass, IReadOnlyDictionary<string, object?> envelope)
    {
        var terms = new Dictionary<string, object?>(envelope)
        {
            ["tranche"] = "A-1",
            ["collateralType"] = "CLO",
            ["originalFace"] = 1000000m,
            ["couponOrIndex"] = "SOFR+250"
        };
        return CreateProjection(
            Guid.NewGuid(),
            assetClass,
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonSerializer.SerializeToElement(terms));
    }

    private static Dictionary<string, object?> FlatEnvelope(object? assetClassTermsVersion)
        => new()
        {
            ["schemaVersion"] = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
            [SecurityTermsEnvelope.FormatKey] = SecurityTermsFormats.Flat,
            [SecurityTermsEnvelope.AssetClassTermsVersionKey] = assetClassTermsVersion
        };

    private static SecurityValidationReportDto Validate(SecurityProjectionRecord record)
        => new SecurityValidationService(Substitute.For<ISecurityMasterStore>(), AssetClassValidatorRegistry.CreateDefault())
            .ValidateRecord(record, [record], Now);

    [Fact]
    public void Scenario_StructuredCreditStampedVersionOne_ProducesOneInformationalTermsVersionNotice()
    {
        var behind = Validate(StructuredCreditTerms("StructuredCredit", FlatEnvelope(1)));
        var current = Validate(StructuredCreditTerms("StructuredCredit", FlatEnvelope(2)));

        var issue = behind.Issues.Should().ContainSingle(static item => item.Code == TermsVersionBehind).Which;
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Info);
        issue.AffectedFields.Should().Equal($"assetSpecificTerms.{SecurityTermsEnvelope.AssetClassTermsVersionKey}");
        issue.Message.Should().Contain("is 1").And.Contain("terms version 2");
        issue.Title.Should().NotContainAny("conflict", "identifier");
        string.Join(" ", issue.AffectedFields).Should().NotContainAny("conflict", "identifier");

        behind.HasBlockingIssues.Should().Be(current.HasBlockingIssues);
        behind.CriticalIssueCount.Should().Be(current.CriticalIssueCount);
        behind.ErrorIssueCount.Should().Be(current.ErrorIssueCount);
        behind.Issues.Select(static item => item.Code)
            .Should().BeEquivalentTo(current.Issues.Select(static item => item.Code).Append(TermsVersionBehind));
        behind.Issues[^1].Code.Should().Be(TermsVersionBehind, "an informational notice sorts after every warning and error");
    }

    [Fact]
    public void Scenario_UntaggedStructuredCredit_IsRefusedForItsFormat_AndRaisesNoTermsVersionNotice()
    {
        var report = Validate(StructuredCreditTerms("StructuredCredit", new Dictionary<string, object?>
        {
            ["schemaVersion"] = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms
        }));

        // An untagged payload is not the flat codec by declaration (ADR-024 amendment 2026-11-13
        // step 5), so it is never read as an older terms version; its missing format blocks instead.
        report.Issues.Should().NotContain(static item => item.Code == TermsVersionBehind);
        report.Issues.Should().Contain(static item =>
            item.Code == "SM_ASSET_SPECIFIC_TERMS_FORMAT_MISSING" && item.Severity == SecurityValidationSeverityDto.Error);
    }

    [Fact]
    public void Scenario_DeclaredUnversionedStructuredCredit_ReadsAsVersionOne()
    {
        var report = Validate(StructuredCreditTerms("StructuredCredit", new Dictionary<string, object?>
        {
            ["schemaVersion"] = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
            [SecurityTermsEnvelope.FormatKey] = SecurityTermsFormats.Flat
        }));

        report.Issues.Should().ContainSingle(static item => item.Code == TermsVersionBehind)
            .Which.Message.Should().Contain("absent or not an integer");
        report.Issues.Should().NotContain(static item => item.Code == "SM_ASSET_SPECIFIC_TERMS_FORMAT_MISSING");
    }

    [Fact]
    public void Scenario_AliasStampedVersionOne_ProducesTheTermsVersionNotice()
    {
        Validate(StructuredCreditTerms("MBS", FlatEnvelope(1))).Issues
            .Should().ContainSingle(static item => item.Code == TermsVersionBehind);
    }

    public static TheoryData<string, string> PayloadsWithoutATermsVersionNotice() => new()
    {
        { "StructuredCredit", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":2,"tranche":"A-1"}""" },
        { "StructuredCredit", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":3,"tranche":"A-1"}""" },
        { "Bond", """{"schemaVersion":1,"maturity":"2030-01-15"}""" },
        { "StructuredCredit", """{"schemaVersion":3,"customProfileId":"structured-credit-v1","profileVersion":1,"profileFields":{"tranche":"A-1"}}""" },
        { "StructuredCredit", """{"schemaVersion":2,"termsFormat":"economic","maturity":{"maturityDate":"2031-06-15"}}""" },
        { "StructuredCredit", """{"schemaVersion":2,"termsFormat":"flat","assetClassTermsVersion":1,"tranche":"A-1"}""" },
        // Stamped above the write version and within what the node reads (ADR-024, readable before
        // writable): written by a newer node, so not behind. An unstamped version-1 class is current.
        { "Bond", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":2,"maturity":"2030-01-15","isCallable":false,"scheduleConventions":{"stubPolicy":"Short"}}""" },
        { "CertificateOfDeposit", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":2,"issuerName":"First Meridian Bank","maturity":"2027-09-30","scheduleConventions":null}""" },
        { "Swap", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":2,"effectiveDate":"2026-01-15","maturityDate":"2031-01-15","legs":[{"legId":"fixed","legType":"Fixed","scheduleConventions":{"paymentCalendars":["USNY"]}}]}""" },
        { "CertificateOfDeposit", """{"schemaVersion":1,"issuerName":"First Meridian Bank","maturity":"2027-09-30"}""" },
        // At each class's read ceiling, which also declares the call and put schedules: still above
        // the write version, so not behind.
        { "Bond", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":3,"maturity":"2031-06-15","isCallable":true,"callSchedule":[{"callDate":"2030-06-15","callPrice":101}],"putSchedule":[{"putDate":"2029-06-15"}]}""" },
        { "CertificateOfDeposit", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":3,"issuerName":"First Meridian Bank","maturity":"2027-09-30","putSchedule":[{"putDate":"2026-09-30"}]}""" },
        { "StructuredCredit", """{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":4,"tranche":"A-1","callSchedule":[],"putSchedule":null}""" },
    };

    [Theory]
    [MemberData(nameof(PayloadsWithoutATermsVersionNotice))]
    public void Scenario_PayloadsOutsideTheUpgradeDomain_ProduceNoTermsVersionNotice(string assetClass, string terms)
    {
        var record = CreateProjection(
            Guid.NewGuid(),
            assetClass,
            [CreateIdentifier(SecurityIdentifierKind.Cusip, "037833100", isPrimary: true)],
            assetSpecificTerms: JsonDocument.Parse(terms).RootElement.Clone());

        Validate(record).Issues.Should().NotContain(static item => item.Code == TermsVersionBehind);
    }

    [Fact]
    public void Scenario_MissingSchemaVersion_ReportsOnlyTheSchemaVersionWarning_NotTheTermsVersionNotice()
    {
        var report = Validate(StructuredCreditTerms("StructuredCredit", new Dictionary<string, object?>()));

        report.Issues.Should().Contain(static item => item.Code == "SM_ASSET_SPECIFIC_SCHEMA_VERSION_MISSING");
        report.Issues.Should().NotContain(static item => item.Code == TermsVersionBehind);
    }

    private static SecurityProjectionRecord CreateProjection(
        Guid securityId,
        string assetClass,
        IReadOnlyList<SecurityIdentifierDto> identifiers,
        JsonElement? assetSpecificTerms = null)
        => new(
            SecurityId: securityId,
            AssetClass: assetClass,
            Status: SecurityStatusDto.Active,
            DisplayName: $"{assetClass} Test Security",
            Currency: "USD",
            PrimaryIdentifierKind: identifiers.First(static identifier => identifier.IsPrimary).Kind.ToString(),
            PrimaryIdentifierValue: identifiers.First(static identifier => identifier.IsPrimary).Value,
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                displayName = $"{assetClass} Test Security",
                currency = "USD",
                pricingSource = "TestMarks",
                accountingClassification = "TradingAsset"
            }),
            AssetSpecificTerms: assetSpecificTerms ?? JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                classification = "Common",
                valuationProfile = new { pricingSource = "TestMarks" },
                accountingClassification = "TradingAsset"
            }),
            Provenance: JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "test",
                updatedBy = "security-validation-tests",
                asOf = Now
            }),
            Version: 1,
            EffectiveFrom: Now.AddDays(-1),
            EffectiveTo: null,
            Identifiers: identifiers,
            Aliases: Array.Empty<SecurityAliasDto>());

    private static SecurityIdentifierDto CreateIdentifier(
        SecurityIdentifierKind kind,
        string value,
        bool isPrimary,
        string? provider = null)
        => new(
            kind,
            value,
            isPrimary,
            Now.AddDays(-1),
            ValidTo: null,
            Provider: provider);

    private static JsonElement CreatePrivateFundProfileTerms(bool includeNavDate)
        => includeNavDate
            ? JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.CustomAssetProfileTerms,
                customProfileId = "private-fund-interest",
                profileVersion = 1,
                category = "PrivateFunds",
                valuationProfile = new { pricingSource = "AdministratorNAV" },
                accountingClassification = "PrivateInvestment",
                profileApproval = new
                {
                    approvedBy = "risk-committee",
                    approvedAtUtc = Now,
                    approvalReference = "PROFILE-APPROVAL-1"
                },
                profileFields = new
                {
                    gpSponsor = "GP Capital",
                    strategy = "Private Credit",
                    vintage = 2025,
                    commitment = 1000000m,
                    fundedAmount = 250000m,
                    unfundedAmount = 750000m,
                    navDate = "2026-04-30",
                    lockup = "3 years"
                }
            })
            : JsonSerializer.SerializeToElement(new
            {
                schemaVersion = SecurityMasterSchemaVersions.CustomAssetProfileTerms,
                customProfileId = "private-fund-interest",
                profileVersion = 1,
                category = "PrivateFunds",
                valuationProfile = new { pricingSource = "AdministratorNAV" },
                accountingClassification = "PrivateInvestment",
                profileApproval = new
                {
                    approvedBy = "risk-committee",
                    approvedAtUtc = Now,
                    approvalReference = "PROFILE-APPROVAL-1"
                },
                profileFields = new
                {
                    gpSponsor = "GP Capital",
                    strategy = "Private Credit",
                    vintage = 2025,
                    commitment = 1000000m,
                    fundedAmount = 250000m,
                    unfundedAmount = 750000m,
                    lockup = "3 years"
                }
            });

    private static class SecurityValidationIssueFactoryForTests
    {
        public static SecurityValidationIssueDto Issue(string code, string title)
            => new(
                SecurityValidationSeverityDto.Error,
                code,
                title,
                $"{title}.",
                ["identifiers"],
                "Correct the Security Master record.",
                []);
    }
}
