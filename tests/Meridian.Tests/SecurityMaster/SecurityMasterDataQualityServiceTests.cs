using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class SecurityMasterDataQualityServiceTests
{
    private static (SecurityMasterDataQualityService Service, ISecurityMasterStore Store) BuildSut()
    {
        var store = Substitute.For<ISecurityMasterStore>();
        var reportStore = Substitute.For<ISecurityMasterQualityReportStore>();
        reportStore.SaveAsync(Arg.Any<SecurityMasterQualityReportDto>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var service = new SecurityMasterDataQualityService(
            store, reportStore, NullLogger<SecurityMasterDataQualityService>.Instance);
        return (service, store);
    }

    [Fact]
    public async Task RunQualityChecksAsync_FlagsInvalidCurrencyCode()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), "Equity", currency: "XXX");
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "TX001"
            && v.Category == DataQualityRuleCategory.TaxonomyCheck
            && v.SecurityId == security.SecurityId);
    }

    [Fact]
    public async Task RunQualityChecksAsync_ListsStoredZeroCoupons_WithoutRepeatingTheMissingCouponFinding()
    {
        var (sut, store) = BuildSut();
        SecurityProjectionRecord Bond(object terms) => MakeSecurity(Guid.NewGuid(), "Bond", currency: "USD") with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(terms)
        };
        var zero = Bond(new { maturity = "2091-06-15", couponType = "Fixed", couponRate = 0m });
        var linker = Bond(new { maturity = "2091-06-15", couponType = "InflationLinked", inflationIndex = "CPURNSA", couponRate = 0m });
        var missing = Bond(new { maturity = "2091-06-15", couponType = "Fixed" });
        var missingReal = Bond(new { maturity = "2091-06-15", couponType = "InflationLinked", inflationIndex = "CPURNSA", couponRate = (decimal?)null });
        var paying = Bond(new { maturity = "2091-06-15", couponType = "Fixed", couponRate = 4.25m });
        var discount = Bond(new { maturity = "2091-06-15", couponType = "ZeroCoupon" });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { zero, linker, missing, missingReal, paying, discount });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Where(v => v.RuleId is "VC004" or "MA002").Select(v => (v.SecurityId, v.RuleId)).Should().BeEquivalentTo(new[]
        {
            (zero.SecurityId, "VC004"), (linker.SecurityId, "VC004"), (missing.SecurityId, "MA002"), (missingReal.SecurityId, "MA002")
        });
        report.Violations.Single(v => v.SecurityId == missingReal.SecurityId && v.RuleId == "MA002").Message.Should().Contain("real coupon rate");
        var finding = report.Violations.Single(v => v.SecurityId == zero.SecurityId && v.RuleId == "VC004");
        finding.Severity.Should().Be(DataQualityRuleSeverity.Info, "a genuine 0% coupon may be correct, so it must not open a case nobody can close");
        finding.Message.Should().Contain("cannot be told apart from a coupon that was missing");
    }

    [Fact]
    public async Task RunQualityChecksAsync_ListsStructuredCreditRecordsWhoseCashFlowsAreRefused()
    {
        var (sut, store) = BuildSut();
        SecurityProjectionRecord Pool(object terms) => MakeSecurity(Guid.NewGuid(), "StructuredCredit", currency: "USD") with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(terms)
        };
        var incomplete = Pool(new { tranche = "A-1", originalFace = 1_000_000m, maturity = "2091-06-15", dayCount = "30/360" });
        var complete = Pool(new { tranche = "A-1", originalFace = 1_000_000m, maturity = "2091-06-15", dayCount = "30/360", paymentFrequency = "Monthly", issueDate = "2026-01-01" });
        var inverse = Pool(new { structuredCreditKind = "InverseInterestOnly", tranche = "S", originalFace = 1_000_000m, maturity = "2091-06-15", dayCount = "30/360", paymentFrequency = "Monthly", issueDate = "2026-01-01" });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { incomplete, complete, inverse });

        var report = await sut.RunQualityChecksAsync();

        var findings = report.Violations.Where(v => v.RuleId.StartsWith("SC", StringComparison.Ordinal)).ToArray();
        findings.Select(v => (v.SecurityId, v.RuleId)).Should().BeEquivalentTo(new[]
        {
            (incomplete.SecurityId, "SC001"),
            (inverse.SecurityId, "SC002")
        });
        findings.Single(v => v.RuleId == "SC001").Message.Should()
            .Contain("issueDate is missing").And.Contain("paymentFrequency is missing").And.NotContain("dayCount is missing");
    }

    [Fact]
    public async Task RunQualityChecksAsync_ReportsAnUnreadableSchedule_AndFinishesTheScan()
    {
        var (sut, store) = BuildSut();
        SecurityProjectionRecord Pool(object terms) => MakeSecurity(Guid.NewGuid(), "StructuredCredit", currency: "USD", terms);
        var unreadable = Pool(new { tranche = "A-1", legs = new object[] { 7 } });
        var incomplete = Pool(new { tranche = "A-1", originalFace = 1_000_000m, maturity = "2091-06-15", dayCount = "30/360" });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { unreadable, incomplete });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Where(v => v.RuleId.StartsWith("SC", StringComparison.Ordinal))
            .Select(v => (v.SecurityId, v.RuleId)).Should().BeEquivalentTo(new[]
            {
                (unreadable.SecurityId, "SC003"),
                (incomplete.SecurityId, "SC001")
            });
        report.Violations.Single(v => v.RuleId == "SC003").Message.Should().Contain("legs[0]");
    }

    [Fact]
    public void AStoredMalformedLeg_DoesNotBlockTheAmendmentThatRepairsIt()
    {
        var stored = MakeSecurity(Guid.NewGuid(), "Swap", "USD",
            new { maturityDate = "2030-01-01", legs = new[] { new { legId = "fixed", notional = 0m } } });
        var repaired = stored with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(
                new { maturityDate = "2031-01-01", legs = new[] { new { legId = "fixed", notional = 5m } } })
        };

        SecurityMasterConflictDetection.ChangedGovernedFieldPaths(stored, repaired)
            .Should().Contain("EconomicTerms.maturityDate");
    }

    [Fact]
    public async Task RunQualityChecksAsync_ReportsListingIdentityInconsistencies_AndNothingForAConsistentRecord()
    {
        var (sut, store) = BuildSut();
        var consistent = MakeSecurity(Guid.NewGuid(), "Equity", currency: "USD") with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { currency = "USD", primaryListingMic = "XNAS", exchange = "NASDAQ" }),
            Identifiers =
            [
                new SecurityIdentifierDto(SecurityIdentifierKind.ListingId, "TEST:XNAS", true, DateTimeOffset.UtcNow.AddDays(-30)),
                new SecurityIdentifierDto(SecurityIdentifierKind.ListingId, "TEST:XLON", false, DateTimeOffset.UtcNow.AddDays(-30))
            ]
        };
        var inconsistent = MakeSecurity(Guid.NewGuid(), "Equity", currency: "USD") with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { currency = "USD", primaryListingMic = "XNAS", exchange = "NYSE" }),
            Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.ListingId, "TEST:XNYS", true, DateTimeOffset.UtcNow.AddDays(-30))]
        };
        var malformed = MakeSecurity(Guid.NewGuid(), "Equity", currency: "USD") with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { currency = "USD", primaryListingMic = "NASDAQ" })
        };
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { consistent, inconsistent, malformed });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Where(v => v.RuleId.StartsWith("LI", StringComparison.Ordinal))
            .Select(v => (v.SecurityId, v.RuleId, v.Category, v.Severity))
            .Should().BeEquivalentTo(new[]
            {
                (inconsistent.SecurityId, "LI002", DataQualityRuleCategory.ValueConsistency, DataQualityRuleSeverity.Warning),
                (inconsistent.SecurityId, "LI003", DataQualityRuleCategory.ValueConsistency, DataQualityRuleSeverity.Error),
                (malformed.SecurityId, "LI001", DataQualityRuleCategory.ValueConsistency, DataQualityRuleSeverity.Error)
            });
    }

    [Fact]
    public async Task RunQualityChecksAsync_FlagsBondMissingMaturity()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), "Bond", currency: "USD");
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "MA001"
            && v.Category == DataQualityRuleCategory.MinimumAttribute
            && v.SecurityId == security.SecurityId);
    }

    [Fact]
    public async Task RunQualityChecksAsync_ReportsMissingMaturity_WhenBondMaturityIsNotAString()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(
            Guid.NewGuid(),
            "Bond",
            currency: "USD",
            assetSpecificTerms: new { maturity = 123 });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "MA001"
            && v.Category == DataQualityRuleCategory.MinimumAttribute
            && v.SecurityId == security.SecurityId);
    }

    [Fact]
    public async Task RunQualityChecksAsync_DoesNotFlagMaturity_ForEquity()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), "Equity", currency: "USD");
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().NotContain(v => v.RuleId == "MA001");
    }

    [Theory]
    [InlineData("FxForward")]
    [InlineData("NonDeliverableForward")]
    public async Task RunQualityChecksAsync_DoesNotFlagMaturity_ForForwardsDatedByValueDate(string assetClass)
    {
        // Forwards are dated by valueDate, which the terms schema already requires; MA001 reads only
        // maturity/maturityDate, so flagging them would raise a false error on every record.
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), assetClass, currency: "USD",
            assetSpecificTerms: new { baseCurrency = "EUR", quoteCurrency = "USD", valueDate = "2026-09-02" });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().NotContain(v => v.RuleId == "MA001");
    }

    [Fact]
    public async Task RunQualityChecksAsync_ReportsMissingMaturity_ForCreditDefaultSwapWithoutMaturityDate()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), "CreditDefaultSwap", currency: "USD",
            assetSpecificTerms: new { referenceEntity = "Meridian Industries Inc", protectionSide = "Buy" });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v => v.RuleId == "MA001" && v.SecurityId == security.SecurityId);
    }

    [Fact]
    public async Task RunQualityChecksAsync_FlagsOptionMissingStrike()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), "Option", currency: "USD",
            assetSpecificTerms: new { expiry = DateTimeOffset.UtcNow.AddDays(30) });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "MA003"
            && v.Category == DataQualityRuleCategory.MinimumAttribute
            && v.FieldPath == "assetSpecificTerms.strike");
        report.Violations.Should().NotContain(v => v.RuleId == "MA003" && v.FieldPath == "assetSpecificTerms.expiry");
    }

    [Fact]
    public async Task RunQualityChecksAsync_RequiredTerms_ComeFromTheSchema_NotFromLegacySpellings()
    {
        // "expirationDate" is not a key the Option schema declares (the canonical mapper writes
        // "expiry"), so a row carrying only that spelling has no expiry as far as the schema is
        // concerned. An Equity row with no asset-specific terms at all declares nothing Required.
        var (sut, store) = BuildSut();
        var option = MakeSecurity(Guid.NewGuid(), "Option", currency: "USD",
            assetSpecificTerms: new { expirationDate = DateTimeOffset.UtcNow.AddDays(30), strike = 100m });
        var equity = MakeSecurity(Guid.NewGuid(), "Equity", currency: "USD");
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { option, equity });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "MA003" && v.SecurityId == option.SecurityId && v.FieldPath == "assetSpecificTerms.expiry");
        report.Violations.Should().NotContain(v =>
            v.RuleId == "MA003" && v.SecurityId == option.SecurityId && v.FieldPath == "assetSpecificTerms.strike");
        report.Violations.Should().NotContain(v => v.RuleId == "MA003" && v.SecurityId == equity.SecurityId);
    }

    [Fact]
    public async Task RunQualityChecksAsync_FlagsExpiredWarrant_UnderTheSchemaExpiryKey()
    {
        // The expiry rule used to be gated on the Option class name, so an expired warrant (whose
        // schema declares the same "expiry" field) was never reported.
        var (sut, store) = BuildSut();
        var warrant = MakeSecurity(Guid.NewGuid(), "Warrant", currency: "USD",
            assetSpecificTerms: new
            {
                underlyingId = Guid.NewGuid(),
                warrantType = "Call",
                expiry = DateTimeOffset.UtcNow.AddDays(-5)
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { warrant });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "VC003"
            && v.Category == DataQualityRuleCategory.ValueConsistency
            && v.SecurityId == warrant.SecurityId
            && v.FieldPath == "assetSpecificTerms.expiry");
        report.Violations.Should().NotContain(v => v.RuleId == "MA003" && v.SecurityId == warrant.SecurityId);
    }

    [Fact]
    public async Task RunQualityChecksAsync_FlagsStaleSecurityTerms()
    {
        var (sut, store) = BuildSut();
        var security = MakeStaleSecurityTerms(Guid.NewGuid());
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "SM001"
            && v.Category == DataQualityRuleCategory.StalenessMonitor);
    }

    [Fact]
    public async Task RunQualityChecksAsync_FlagsEffectiveToBeforeEffectiveFrom()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), "Equity", currency: "USD");
        // Manually override to invalid date range
        var invalid = security with
        {
            EffectiveFrom = DateTimeOffset.UtcNow,
            EffectiveTo = DateTimeOffset.UtcNow.AddDays(-1)
        };
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { invalid });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "VC001"
            && v.Category == DataQualityRuleCategory.ValueConsistency);
    }

    [Fact]
    public async Task RunQualityChecksAsync_SkipsInactiveSecurities()
    {
        var (sut, store) = BuildSut();
        var security = MakeSecurity(Guid.NewGuid(), "Bond", currency: "XXX") with
        {
            Status = SecurityStatusDto.Inactive
        };
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { security });

        var report = await sut.RunQualityChecksAsync();

        report.SecuritiesScanned.Should().Be(0);
        report.Violations.Should().BeEmpty();
    }

    [Fact]
    public async Task RunQualityChecksAsync_ReadsRequiredTermsOfProfileBackedClasses_FromProfileFields()
    {
        // A profile-backed record persists its governed scalar terms beneath profileFields, so the
        // required-term rule must look there before declaring the envelope root incomplete.
        var (sut, store) = BuildSut();
        var complete = MakeSecurity(Guid.NewGuid(), "PrivateFundInterest", currency: "USD",
            assetSpecificTerms: new
            {
                customProfileId = "private-fund",
                profileVersion = 1,
                profileFields = new
                {
                    gpSponsor = "Meridian Capital",
                    strategy = "Buyout",
                    vintage = 2024,
                    commitment = 1_000_000m,
                    navDate = "2026-06-30"
                }
            });
        var incomplete = MakeSecurity(Guid.NewGuid(), "PrivateFundInterest", currency: "USD",
            assetSpecificTerms: new
            {
                customProfileId = "private-fund",
                profileVersion = 1,
                profileFields = new { strategy = "Buyout", vintage = 2024, commitment = 1_000_000m, navDate = "2026-06-30" }
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { complete, incomplete });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().NotContain(v => v.RuleId == "MA003" && v.SecurityId == complete.SecurityId);
        report.Violations.Should().ContainSingle(v => v.RuleId == "MA003" && v.SecurityId == incomplete.SecurityId)
            .Which.FieldPath.Should().Be("assetSpecificTerms.gpSponsor");
    }

    [Fact]
    public async Task RunQualityChecksAsync_ValidatesAnAliasedClass_AgainstItsCanonicalSchema()
    {
        // The schema is keyed by canonical names; a record carrying the PrivateFund alias is held
        // to PrivateFundInterest's required terms rather than escaping validation.
        var (sut, store) = BuildSut();
        var aliased = MakeSecurity(Guid.NewGuid(), "PrivateFund", currency: "USD",
            assetSpecificTerms: new
            {
                profileFields = new { strategy = "Buyout", vintage = 2024, commitment = 1_000_000m, navDate = "2026-06-30" }
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { aliased });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().ContainSingle(v => v.RuleId == "MA003" && v.SecurityId == aliased.SecurityId)
            .Which.FieldPath.Should().Be("assetSpecificTerms.gpSponsor");
    }

    [Fact]
    public async Task RunQualityChecksAsync_ReadsTermsTheWayTheMapperDoes_DeclaredKeyOnly_ProfileFieldsExclusively()
    {
        var (sut, store) = BuildSut();
        // A schema alias is for the tolerant readers; the mapper reads "issuerName" alone.
        var aliasOnly = MakeSecurity(Guid.NewGuid(), "StructuredNote", currency: "USD",
            assetSpecificTerms: new { issuer = "Acme", underlyingDescription = "SPX basket", maturity = "2091-01-01" });
        // When profileFields is an object the mapper reads it exclusively; a root-only term is unread.
        var rootOnlyTerm = MakeSecurity(Guid.NewGuid(), "PrivateFundInterest", currency: "USD",
            assetSpecificTerms: new
            {
                gpSponsor = "Meridian Capital",
                profileFields = new { strategy = "Buyout", vintage = 2024, commitment = 1_000_000m, navDate = "2026-06-30" }
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { aliasOnly, rootOnlyTerm });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "MA003" && v.SecurityId == aliasOnly.SecurityId && v.FieldPath == "assetSpecificTerms.issuerName");
        report.Violations.Should().ContainSingle(v => v.RuleId == "MA003" && v.SecurityId == rootOnlyTerm.SecurityId)
            .Which.FieldPath.Should().Be("assetSpecificTerms.gpSponsor");
    }

    [Fact]
    public async Task RunQualityChecksAsync_MatchesRequiredTermKeys_WithTheMappersExactCasing()
    {
        // The canonical mapper reads keys case-sensitively, so a differently cased key is missing.
        var (sut, store) = BuildSut();
        var option = MakeSecurity(Guid.NewGuid(), "Option", currency: "USD",
            assetSpecificTerms: new Dictionary<string, object?>
            {
                ["underlyingId"] = Guid.NewGuid(),
                ["putCall"] = "Call",
                ["Strike"] = 100m,
                ["expiry"] = "2091-12-19",
                ["contractMultiplier"] = 100m,
                ["exerciseStyle"] = "American"
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { option });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().Contain(v =>
            v.RuleId == "MA003" && v.SecurityId == option.SecurityId && v.FieldPath == "assetSpecificTerms.strike");
    }

    [Fact]
    public async Task RunQualityChecksAsync_RequiresTheProfileEnvelope_AtTheDocumentRoot()
    {
        // customProfileId/profileVersion are the governance envelope the mapper and write validator
        // read at the root; nesting them under profileFields does not satisfy the requirement.
        var (sut, store) = BuildSut();
        var nestedEnvelope = MakeSecurity(Guid.NewGuid(), "CustomAsset", currency: "USD",
            assetSpecificTerms: new
            {
                profileFields = new { customProfileId = "art-collection", profileVersion = 2, appraiser = "Sotheby's" }
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { nestedEnvelope });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Where(v => v.RuleId == "MA003" && v.SecurityId == nestedEnvelope.SecurityId)
            .Select(v => v.FieldPath)
            .Should().BeEquivalentTo("assetSpecificTerms.customProfileId", "assetSpecificTerms.profileVersion");
    }

    [Fact]
    public async Task RunQualityChecksAsync_HoldsNumbersToTheDeclaredNumericType_AndProfileFieldsToProfileBackedClasses()
    {
        var (sut, store) = BuildSut();
        // A fractional integer is unreadable to the canonical mapper's TryGetInt32, so it is missing.
        var fractionalVintage = MakeSecurity(Guid.NewGuid(), "PrivateFundInterest", currency: "USD",
            assetSpecificTerms: new
            {
                profileFields = new { gpSponsor = "Meridian Capital", strategy = "Buyout", vintage = 2024.5, commitment = 1_000_000m, navDate = "2026-06-30" }
            });
        // A Future's mapper reads the envelope root only; terms hidden under profileFields do not count.
        var futureUnderProfileFields = MakeSecurity(Guid.NewGuid(), "Future", currency: "USD",
            assetSpecificTerms: new
            {
                profileFields = new { rootSymbol = "ES", contractMonth = "Z6", multiplier = 50m, expiry = "2091-12-19" }
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { fractionalVintage, futureUnderProfileFields });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().ContainSingle(v => v.RuleId == "MA003" && v.SecurityId == fractionalVintage.SecurityId)
            .Which.FieldPath.Should().Be("assetSpecificTerms.vintage");
        report.Violations.Where(v => v.RuleId == "MA003" && v.SecurityId == futureUnderProfileFields.SecurityId)
            .Select(v => v.FieldPath)
            .Should().BeEquivalentTo(
                "assetSpecificTerms.rootSymbol", "assetSpecificTerms.contractMonth",
                "assetSpecificTerms.expiry", "assetSpecificTerms.multiplier", "assetSpecificTerms.isRollTarget");
    }

    [Fact]
    public async Task RunQualityChecksAsync_DoesNotReportADateOnlyExpiryAsExpired_OnItsOwnDate()
    {
        // The schema's expiry is a date; a date-only value reads as midnight UTC, so comparing it to
        // the current instant would report an instrument expiring today as already expired.
        var (sut, store) = BuildSut();
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var expiresToday = MakeSecurity(Guid.NewGuid(), "Future", currency: "USD",
            assetSpecificTerms: new { rootSymbol = "ES", contractMonth = "Z6", multiplier = 50m, expiry = today });
        var expiredYesterday = MakeSecurity(Guid.NewGuid(), "Future", currency: "USD",
            assetSpecificTerms: new
            {
                rootSymbol = "ES",
                contractMonth = "Z6",
                multiplier = 50m,
                expiry = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1).ToString("yyyy-MM-dd")
            });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { expiresToday, expiredYesterday });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().NotContain(v => v.RuleId == "VC003" && v.SecurityId == expiresToday.SecurityId);
        report.Violations.Should().Contain(v => v.RuleId == "VC003" && v.SecurityId == expiredYesterday.SecurityId);
    }

    private static SecurityProjectionRecord MakeSecurity(
        Guid securityId,
        string assetClass,
        string currency,
        object? assetSpecificTerms = null)
        => new(
            SecurityId: securityId,
            AssetClass: assetClass,
            Status: SecurityStatusDto.Active,
            DisplayName: $"Test {assetClass}",
            Currency: currency,
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: "TEST",
            CommonTerms: JsonSerializer.SerializeToElement(new { currency }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(assetSpecificTerms ?? new { }),
            Provenance: JsonSerializer.SerializeToElement(new { }),
            Version: 1,
            EffectiveFrom: DateTimeOffset.UtcNow.AddDays(-30),
            EffectiveTo: null,
            Identifiers: Array.Empty<SecurityIdentifierDto>(),
            Aliases: Array.Empty<SecurityAliasDto>());

    // ── Terms payload format (ADR-024 decision 5) ───────────────────────────

    [Fact]
    public async Task RunQualityChecksAsync_FlagsUntaggedTermsPayload_AsARegression_WithoutInferringAFamily()
    {
        var (sut, store) = BuildSut();
        var untagged = MakeSecurity(Guid.NewGuid(), "Bond", currency: "USD",
            assetSpecificTerms: new { maturity = "2030-01-01" });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { untagged });

        var report = await sut.RunQualityChecksAsync();

        var violation = report.Violations.Should()
            .ContainSingle(v => v.RuleId == "TX003" && v.SecurityId == untagged.SecurityId).Subject;
        violation.Category.Should().Be(DataQualityRuleCategory.TaxonomyCheck);
        violation.Severity.Should().Be(DataQualityRuleSeverity.Warning);
        violation.FieldPath.Should().Be("assetSpecificTerms.termsFormat");
        // ADR-024 amendment 2026-11-13 step 5: TX003 is a regression monitor; live code never infers
        // the family, so the finding names none.
        violation.Message.Should().Contain("no longer infer").And.Contain("068")
            .And.NotContain("'flat'").And.NotContain("shape rule infers");
    }

    [Fact]
    public async Task RunQualityChecksAsync_UntaggedProfileEnvelope_IsFlagged_WithoutInferringAFamily()
    {
        var (sut, store) = BuildSut();
        var untagged = MakeSecurity(Guid.NewGuid(), "CustomAsset", currency: "USD",
            assetSpecificTerms: new { customProfileId = "profile-1", profileFields = new { notional = 100 } });
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { untagged });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().ContainSingle(v => v.RuleId == "TX003")
            .Which.Message.Should().NotContain("'customProfile'");
    }

    [Fact]
    public async Task RunQualityChecksAsync_TaggedPayload_RaisesNoFormatViolation()
    {
        var (sut, store) = BuildSut();
        var taggedTerms = JsonDocument.Parse(SecurityTermsEnvelope.StampFlat(
            """{"maturity":"2030-01-01"}""", "Bond")).RootElement.Clone();
        var tagged = MakeSecurity(Guid.NewGuid(), "Bond", currency: "USD") with { AssetSpecificTerms = taggedTerms };
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { tagged });

        var report = await sut.RunQualityChecksAsync();

        report.Violations.Should().NotContain(v => v.RuleId == "TX003");
    }

    [Fact]
    public async Task RunQualityChecksAsync_ReportsTheStoreGateCount_BesideTheActiveRowRule()
    {
        var (sut, store) = BuildSut();
        var tagged = JsonDocument.Parse(SecurityTermsEnvelope.StampFlat(
            """{"maturity":"2030-01-01"}""", "Bond")).RootElement.Clone();
        var taggedSecurity = MakeSecurity(Guid.NewGuid(), "Bond", currency: "USD") with { AssetSpecificTerms = tagged };
        var untaggedActive = MakeSecurity(Guid.NewGuid(), "Equity", currency: "USD");
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { taggedSecurity, untaggedActive });
        // The gauge is the store's single aggregate (ADR-024 decision 5), never a projection load:
        // it covers inactive rows the active scan skips, so it can exceed the scan's own findings.
        store.CountUntaggedAssetSpecificTermsAsync(Arg.Any<CancellationToken>()).Returns(2);

        var report = await sut.RunQualityChecksAsync();

        report.UntaggedTermsPayloadCount.Should().Be(2);
        report.Violations.Where(v => v.RuleId == "TX003").Should()
            .ContainSingle(v => v.SecurityId == untaggedActive.SecurityId);
        await store.DidNotReceive().LoadAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunQualityChecksAsync_AllTagged_ReportsZeroUntaggedPayloads()
    {
        var (sut, store) = BuildSut();
        var taggedTerms = JsonDocument.Parse(SecurityTermsEnvelope.StampFlat(
            """{"maturity":"2030-01-01"}""", "Bond")).RootElement.Clone();
        var tagged = MakeSecurity(Guid.NewGuid(), "Bond", currency: "USD") with { AssetSpecificTerms = taggedTerms };
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { tagged });
        store.CountUntaggedAssetSpecificTermsAsync(Arg.Any<CancellationToken>()).Returns(0);

        var report = await sut.RunQualityChecksAsync();

        report.UntaggedTermsPayloadCount.Should().Be(0);
        report.Violations.Should().NotContain(v => v.RuleId == "TX003");
    }

    private static SecurityProjectionRecord MakeStaleSecurityTerms(Guid securityId)
        => new(
            SecurityId: securityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: "Stale Security",
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: "STALE",
            CommonTerms: JsonSerializer.SerializeToElement(new { currency = "USD" }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { }),
            Provenance: JsonSerializer.SerializeToElement(new { }),
            Version: 1,
            EffectiveFrom: DateTimeOffset.UtcNow.AddDays(-200),  // > 180-day staleness threshold
            EffectiveTo: null,
            Identifiers: Array.Empty<SecurityIdentifierDto>(),
            Aliases: Array.Empty<SecurityAliasDto>());
}
