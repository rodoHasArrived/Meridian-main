using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.SecurityMaster.Workbench;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// A write states only terms the class stores. A key no reader uses is refused by name instead of being
/// dropped after an "ok", and a missing coupon is never recorded as 0%.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SecurityMasterTermAdmissionTests
{
    private const string FixedBond =
        """{"maturity":"2034-05-15","issueDate":"2024-05-15","couponType":"Fixed","couponRate":4.25,"dayCount":"30/360","paymentFrequency":"SemiAnnual","par":1000,"isCallable":false,"subclass":"Corporate"}""";

    [Fact]
    public async Task Create_NamesAMistypedCoupon_AndWritesNothing()
    {
        var harness = new CanonicalAmendHarness(Store());

        var refusal = await Refused(() => harness.Service.CreateAsync(Bond("""{"maturity":"2034-05-15","cpn":4.25}""")));

        refusal.Message.Should().Contain("Bond does not store 'cpn'").And.Contain("Nothing was created");
        refusal.Code.Should().Be("SM_TERM_UNDECLARED");
        refusal.AffectedFields.Should().Equal("assetSpecificTerms.cpn");
        harness.Appended.Should().BeEmpty();
        harness.Upserted.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_KeepsTheCouponUnitStagedByTheCreationForm()
    {
        // What "Start a similar security" posts for a bond: the unit alone inside the conventions block.
        var harness = new CanonicalAmendHarness(Store());

        await harness.Service.CreateAsync(Bond(
            """{"maturity":"2036-06-15","issueDate":"2026-06-15","couponType":"Fixed","couponRate":0.045,"paymentFrequency":"SemiAnnual","dayCount":"30/360","isCallable":false,"subclass":"Corporate","scheduleConventions":{"couponRateUnit":"Fraction"}}"""));

        var stored = harness.Upserted.Should().ContainSingle().Subject;
        SecurityVersionedTerms.ReadDeclaredScheduleConventions("Bond", stored.AssetSpecificTerms).Block.CouponRateUnit
            .Should().Be("Fraction");
        var incomplete = await harness.Service.Invoking(service => service.CreateAsync(Bond(
            """{"maturity":"2036-06-15","couponRate":0.045,"isCallable":false,"subclass":"Corporate","scheduleConventions":{"couponRateUnit":"Fraction"}}""")))
            .Should().ThrowAsync<Exception>();
        incomplete.Which.Message.Should().Contain("issueDate", "the form asks for the issue date first");
    }

    public static TheoryData<string> CatalogClasses()
    {
        var classes = new TheoryData<string>();
        foreach (var assetClass in SecurityAssetClassCatalog.AssetClasses)
            classes.Add(assetClass);
        return classes;
    }

    [Theory]
    [MemberData(nameof(CatalogClasses))]
    public void EveryClass_FindsAnUndeclaredKey_AndHonoursEverySpellingItsSchemaDeclares(string assetClass)
    {
        SecurityUndeclaredTerms.InAssetTerms(assetClass, Parse("""{"vendorNote":"x","emptyNote":null,"blankList":[]}"""))
            .Select(term => term.Path).Should().Equal("vendorNote");

        var declared = new JsonObject { ["schemaVersion"] = 1, ["termsFormat"] = "flat", ["assetClassTermsVersion"] = 1 };
        foreach (var name in SecurityAssetTermsSchema.Fields(assetClass).Where(field => field.Key != "profileFields")
                     .SelectMany(field => field.Aliases.Prepend(field.Key)))
            declared[name] = "stated";
        SecurityUndeclaredTerms.InAssetTerms(assetClass, JsonSerializer.SerializeToElement(declared)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Bond", """{"couponSteps":[{"date":"2027-01-01","couponRate":5}]}""")]
    [InlineData("Bond", """{"StepSchedule":[{"stepDate":"2027-01-01","Rate":5}]}""")]
    [InlineData("StructuredCredit", """{"factorSchedules":[{"factorDate":"2027-01-01","currentFactor":0.9}]}""")]
    [InlineData("Swap", """{"swapLegs":[{"ID":"pay","rateType":"Fixed","currency":"USD","payReceive":"Pay","notionalAmount":1000000,"resetSchedule":[{"fixingDate":"2027-01-01","fixing":4.1}]}]}""")]
    [InlineData("Equity", """{"classification":"Preferred","preferredTerms":{"dividendRate":6.5,"liquidationPreference":{"kind":"Senior","multiple":1}}}""")]
    [InlineData("Bond", """{"coupon":null,"couponType":"Fixed","couponRate":0}""")]
    public void SpellingsTheReadersAccept_StayAccepted(string assetClass, string terms)
        => SecurityUndeclaredTerms.InAssetTerms(assetClass, Parse(terms)).Should().BeEmpty();

    [Theory]
    [InlineData("Bond", """{"CouponRate":4.25}""", "CouponRate")]
    [InlineData("Bond", """{"factorSchedule":[{"date":"2027-01-01","factor":1}]}""", "factorSchedule")]
    [InlineData("Swap", """{"legs":[{"legType":"Fixed","currency":"USD","spred":15}]}""", "legs.0.spred")]
    [InlineData("Equity", """{"preferredTerms":{"divRate":6.5}}""", "preferredTerms.divRate")]
    [InlineData("DirectLoan", """{"covenants":[{"covenantType":"Leverage","threshold":"4.0x","testDate":"2027-03-31"}]}""", "covenants.0.testDate")]
    public void KeysNoReaderUses_AreNamedWithTheirPath(string assetClass, string terms, string path)
        => SecurityUndeclaredTerms.InAssetTerms(assetClass, Parse(terms)).Select(term => term.Path).Should().Equal(path);

    [Fact]
    public async Task Create_NamesAnUndeclaredCommonTerm()
    {
        var harness = new CanonicalAmendHarness(Store());
        var request = Bond(FixedBond) with
        {
            CommonTerms = Parse("""{"displayName":"ACME 4.25% 2034","currency":"USD","exchangeCode":"XNYS"}""")
        };

        (await Refused(() => harness.Service.CreateAsync(request))).AffectedFields.Should().Equal("commonTerms.exchangeCode");
        harness.Upserted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"maturity":"2034-05-15","coupon":{"kind":"Fixed","rate":4.25}}""", "assetSpecificTerms.coupon.rate")]
    [InlineData("""{"maturity":"2034-05-15","couponRate":4.25,"coupon":{"rate":4.25,"stepUp":0.25}}""", "assetSpecificTerms.coupon.stepUp")]
    public async Task Create_NamesTheNestedCouponMemberThatWouldBeLost(string terms, string field)
    {
        var harness = new CanonicalAmendHarness(Store());
        (await Refused(() => harness.Service.CreateAsync(Bond(terms)))).AffectedFields.Should().Equal(field);
    }

    [Fact]
    public async Task Create_AcceptsANestedCouponThatOnlyRepeatsTheFlatKeys()
    {
        var harness = new CanonicalAmendHarness(Store());
        await harness.Service.CreateAsync(Bond("""{"maturity":"2034-05-15","couponType":"Fixed","couponRate":4.25,"coupon":{"kind":"Fixed","rate":4.25}}"""));
        harness.Upserted.Single().AssetSpecificTerms.GetProperty("couponRate").GetDecimal().Should().Be(4.25m);
    }

    [Theory]
    [InlineData("""{"maturity":"2034-05-15"}""")]
    [InlineData("""{"maturity":"2034-05-15","couponType":"Fixed","couponRate":null}""")]
    [InlineData("""{"maturity":"2034-05-15","couponType":"InflationLinked","inflationIndex":"CPURNSA"}""")]
    public async Task Create_RefusesACouponBondThatStatesNoRate(string terms)
    {
        var harness = new CanonicalAmendHarness(Store());

        var refusal = await Refused(() => harness.Service.CreateAsync(Bond(terms)));

        refusal.Code.Should().Be("SM_BOND_COUPON_REQUIRED");
        refusal.AffectedFields.Should().Equal("assetSpecificTerms.couponRate");
        harness.Upserted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"maturity":"2034-05-15","couponType":"Fixed","couponRate":0}""")]
    [InlineData("""{"maturity":"2034-05-15","couponType":"InflationLinked","inflationIndex":"CPURNSA","couponRate":0}""")]
    [InlineData("""{"maturity":"2034-05-15","couponType":"ZeroCoupon"}""")]
    [InlineData("""{"maturity":"2034-05-15","couponType":"Floating","floatingIndex":"SOFR","spreadBps":125}""")]
    [InlineData("""{"maturity":"2034-05-15","couponType":"Step","stepSchedule":[{"effectiveDate":"2024-05-15","rate":4}]}""")]
    public async Task Create_AcceptsAnExplicitZeroAndStructuresWithoutAFixedRate(string terms)
    {
        var harness = new CanonicalAmendHarness(Store());
        await harness.Service.CreateAsync(Bond(terms));
        harness.Upserted.Should().ContainSingle();
    }

    [Fact]
    public async Task DryRun_ReportsTheSameRefusalWithItsFields()
    {
        var harness = new CanonicalAmendHarness(Store());
        var validator = new SecurityMasterCreateValidator(harness.Service);

        var undeclared = (await validator.ValidateAsync(Bond("""{"maturity":"2034-05-15","cpn":4.25,"cusip9":"594918BN3"}"""))).Should().ContainSingle().Which;
        undeclared.Code.Should().Be("SM_TERM_UNDECLARED");
        undeclared.Severity.Should().Be(SecurityValidationSeverityDto.Error);
        undeclared.AffectedFields.Should().Equal("assetSpecificTerms.cpn", "assetSpecificTerms.cusip9");

        var missing = (await validator.ValidateAsync(Bond("""{"maturity":"2034-05-15"}"""))).Should().ContainSingle().Which;
        missing.Code.Should().Be("SM_BOND_COUPON_REQUIRED");
        missing.AffectedFields.Should().Equal("assetSpecificTerms.couponRate");
    }

    [Fact]
    public async Task Amend_NamesAnUndeclaredKey_ButToleratesStoredResidueSubmittedUnchanged()
    {
        var stored = With(FixedBond, "legacyDesk", "NY");
        var (harness, record) = Stored(stored);

        var refusal = await Refused(() => harness.Service.AmendTermsAsync(Amend(record, With(stored, "cpn", 4.5m))));
        refusal.Message.Should().Contain("Nothing was amended");
        refusal.AffectedFields.Should().Equal("assetSpecificTerms.cpn");
        harness.Upserted.Should().BeEmpty();

        await harness.Service.AmendTermsAsync(Amend(record, With(stored, "couponRate", 4.5m)));
        harness.Upserted.Single().AssetSpecificTerms.GetProperty("couponRate").GetDecimal().Should().Be(4.5m);
    }

    [Fact]
    public async Task Amend_RefusesReplacementTermsThatDropTheCoupon()
    {
        var (harness, record) = Stored(FixedBond);
        (await Refused(() => harness.Service.AmendTermsAsync(Amend(record, """{"maturity":"2035-05-15"}"""))))
            .Code.Should().Be("SM_BOND_COUPON_REQUIRED");
    }

    [Fact]
    public async Task ARecordStoredWithoutACoupon_StaysReadable_AndAnUnrelatedWriteDoesNotTurnItIntoZero()
    {
        var (harness, record) = Stored("""{"schemaVersion":1,"termsFormat":"flat","maturity":"2034-05-15","isCallable":false,"subclass":"Corporate"}""");

        await harness.Service.AmendTermsAsync(Amend(record, terms: null) with
        {
            IdentifiersToAdd = [new(SecurityIdentifierKind.Isin, "US0378331005", false, DateTimeOffset.UtcNow)]
        });

        harness.Upserted.Single().AssetSpecificTerms.GetProperty("couponRate").ValueKind.Should().Be(JsonValueKind.Null);
        harness.Upserted.Single().Identifiers.Should().Contain(id => id.Kind == SecurityIdentifierKind.Isin);
    }

    // The domain upper-cases the currency, so "GBp" used to be stored as pounds.
    [Theory]
    [InlineData("GBp", "GBX")]
    [InlineData("GBP", "GBP")]
    [InlineData("usd", "USD")]
    public async Task Create_StoresPenceAsGbx(string stated, string stored)
    {
        var harness = new CanonicalAmendHarness(Store());

        await harness.Service.CreateAsync(Listing(stated));

        var created = harness.Upserted.Should().ContainSingle().Subject;
        created.Currency.Should().Be(stored);
        created.CommonTerms.GetProperty("currency").GetString().Should().Be(stored);
    }

    [Theory]
    [InlineData("ZAc")]
    [InlineData("ZAC")]
    [InlineData("USd")]
    public async Task Create_RefusesAMinorUnitWithoutAnAcceptedCode(string stated)
    {
        var harness = new CanonicalAmendHarness(Store());

        var refusal = await Refused(() => harness.Service.CreateAsync(Listing(stated)));

        refusal.Message.Should().Contain($"'{stated}' names a minor unit").And.Contain("Nothing was created");
        refusal.Code.Should().Be("SM_CURRENCY_MINOR_UNIT");
        refusal.AffectedFields.Should().Equal("commonTerms.currency");
        (await new SecurityMasterCreateValidator(harness.Service).ValidateAsync(Listing(stated)))
            .Should().ContainSingle().Which.AffectedFields.Should().Equal("commonTerms.currency");
        harness.Appended.Should().BeEmpty();
    }

    [Fact]
    public async Task Amend_StoresPenceAsGbx_AndRefusesAMinorUnitWithoutAnAcceptedCode()
    {
        var (harness, record) = Stored(FixedBond);

        var refusal = await Refused(() => harness.Service.AmendTermsAsync(AmendCurrency(record, "ZAc")));
        refusal.Message.Should().Contain("Nothing was amended");
        refusal.Code.Should().Be("SM_CURRENCY_MINOR_UNIT");
        harness.Upserted.Should().BeEmpty();

        await harness.Service.AmendTermsAsync(AmendCurrency(record, "GBp"));
        harness.Upserted.Should().ContainSingle().Which.Currency.Should().Be("GBX");
    }

    [Fact]
    public async Task Amend_AcceptsAStoredMinorUnitResubmittedUnchanged()
    {
        var (harness, record) = Stored(FixedBond, currency: "ZAC");

        await harness.Service.AmendTermsAsync(AmendCurrency(record, "ZAC"));

        harness.Upserted.Should().ContainSingle().Which.Currency.Should().Be("ZAC");
    }

    private static CreateSecurityRequest Listing(string currency)
        => SecurityMasterCreationGateTests.Request("VOD") with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { displayName = "Vodafone Group", currency })
        };

    private static AmendSecurityTermsRequest AmendCurrency(SecurityProjectionRecord record, string currency)
        => Amend(record, terms: null) with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { displayName = "ACME 4.25% 2034 notes", currency })
        };

    private static ISecurityMasterStore Store() => Substitute.For<ISecurityMasterStore>();

    private static (CanonicalAmendHarness Harness, SecurityProjectionRecord Record) Stored(string terms, string currency = "USD")
    {
        var effective = new DateTimeOffset(2024, 5, 15, 0, 0, 0, TimeSpan.Zero);
        var record = new SecurityProjectionRecord(
            Guid.NewGuid(), "Bond", SecurityStatusDto.Active, "ACME 4.25% 2034", currency, "Ticker", "ACME34",
            JsonSerializer.SerializeToElement(new { displayName = "ACME 4.25% 2034", currency }), Parse(With(terms, "termsFormat", "flat")),
            Parse("""{"sourceSystem":"vendor-file","asOf":"2024-05-15T00:00:00Z","updatedBy":"ops"}"""), 1, effective, null,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME34", true, effective)], []);
        var store = Store();
        store.GetProjectionAsync(record.SecurityId, Arg.Any<CancellationToken>()).Returns(record);
        return (new CanonicalAmendHarness(store), record);
    }

    private static AmendSecurityTermsRequest Amend(SecurityProjectionRecord record, string? terms)
        => new(record.SecurityId, record.Version, null, terms is null ? null : Parse(terms), [], [],
            DateTimeOffset.UtcNow, "vendor-file", "ops.steward", null, "Correct terms");

    private static CreateSecurityRequest Bond(string terms)
        => new(Guid.NewGuid(), "Bond", Parse("""{"displayName":"ACME 2034","currency":"USD"}"""), Parse(terms),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME34", true, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow, "vendor-file", "ops.steward", null, "New issue");

    private static async Task<SecurityMasterWriteRefusedException> Refused(Func<Task> write)
        => (await write.Should().ThrowAsync<SecurityMasterWriteRefusedException>()).Which;

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string With(string json, string key, object value)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        node[key] = JsonSerializer.SerializeToNode(value);
        return node.ToJsonString();
    }
}
