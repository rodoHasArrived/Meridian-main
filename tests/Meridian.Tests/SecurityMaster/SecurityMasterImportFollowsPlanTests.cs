using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.SecurityMaster.Workbench;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The import and its plan answer from the same rules: only a Create row is created, a mastered row is
/// reported against its owner, and importing one file twice has no failures.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SecurityMasterImportFollowsPlanTests
{
    private const string File = """
        Ticker,Name,AssetClass,Currency,Exchange,ISIN
        SYNA,Synthetic Alpha,Equity,USD,XNYS,US0378331005
        SYNB,Synthetic Beta,Equity,USD,XNYS,
        """;

    [Fact]
    public async Task SecondImportOfTheSameFile_ReportsKnownRowsByOwner_AndHasNoFailures()
    {
        var (importer, _, upserted) = Compose();

        var first = await importer.ImportAsync(File, "csv", "ops.importer");
        var second = await importer.ImportAsync(File, "csv", "ops.importer");

        (first.Imported, first.Skipped, first.Failed).Should().Be((2, 0, 0));
        (second.Imported, second.Skipped, second.Failed).Should().Be((0, 2, 0));
        second.HasFailures.Should().BeFalse();
        second.Errors.Should().BeEmpty();
        second.Rows.Should().OnlyContain(row => row.Outcome == SecurityMasterImportOutcome.AlreadyMastered);
        second.Rows.Select(row => row.SecurityId).Should().Equal(first.Rows.Select(row => row.SecurityId));
        upserted.Should().HaveCount(2);
    }

    [Fact]
    public async Task ARowThatDiffersFromItsOwner_IsNeitherAmendedNorDuplicated()
    {
        var (importer, planner, upserted) = Compose();
        var owner = (await importer.ImportAsync(File, "csv", "ops.importer")).Rows[0].SecurityId;
        var changed = """
            Ticker,Name,AssetClass,Currency,Exchange,ISIN
            SYNZ,Synthetic Alpha Renamed,Equity,USD,XNYS,US0378331005
            """;

        var plan = await planner.PlanAsync(changed, "csv", "ops.importer");
        var result = await importer.ImportAsync(changed, "csv", "ops.importer");

        plan.Rows.Single().Disposition.Should().Be(SecurityMasterImportRowDisposition.AmendProposal);
        var row = result.Rows.Single();
        row.Outcome.Should().Be(SecurityMasterImportOutcome.AmendmentRequired);
        row.SecurityId.Should().Be(owner);
        row.ChangedFields.Should().Contain(["commonTerms.displayName", "identifiers"]);
        row.Message.Should().Contain("governed amendment");
        (result.Imported, result.Skipped, result.Failed, result.AmendmentsRequired).Should().Be((0, 1, 0, 1));
        upserted.Should().HaveCount(2);
    }

    [Fact]
    public async Task RefusedAndRepeatedRows_GetThePlansOutcomeAndReason()
    {
        const string file = """
            [
              {"assetClass":"Bond","commonTerms":{"displayName":"No coupon","currency":"USD"},"assetSpecificTerms":{"maturity":"2034-05-15"},"identifiers":[{"kind":"Ticker","value":"NOCPN","isPrimary":true}]},
              {"assetClass":"Equity","commonTerms":{"displayName":"Gamma","currency":"USD"},"assetSpecificTerms":{},"identifiers":[{"kind":"Ticker","value":"SYNG","isPrimary":true}]},
              {"assetClass":"Equity","commonTerms":{"displayName":"Gamma","currency":"USD"},"assetSpecificTerms":{},"identifiers":[{"kind":"Ticker","value":"SYNG","isPrimary":true}]},
              {"assetClass":"Equity","commonTerms":{"displayName":"Nameless","currency":"USD"},"assetSpecificTerms":{},"identifiers":[]}
            ]
            """;
        var (importer, planner, upserted) = Compose();

        var plan = await planner.PlanAsync(file, "json", "ops.importer");
        var result = await importer.ImportAsync(file, "json", "ops.importer");

        plan.Rows.Select(row => row.Disposition).Should().Equal(SecurityMasterImportRowDisposition.Refused,
            SecurityMasterImportRowDisposition.Create, SecurityMasterImportRowDisposition.Duplicate, SecurityMasterImportRowDisposition.Invalid);
        result.Rows.Select(row => row.Outcome).Should().Equal(SecurityMasterImportOutcome.Refused,
            SecurityMasterImportOutcome.Created, SecurityMasterImportOutcome.DuplicateRow, SecurityMasterImportOutcome.InvalidRow);
        result.Rows[0].Message.Should().Be(plan.Rows[0].Message).And.Contain("couponRate");
        result.Errors[0].Should().Contain("NOCPN").And.Contain("SM_BOND_COUPON_REQUIRED");
        (result.Imported, result.Skipped, result.Failed).Should().Be((1, 1, 2));
        upserted.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Swaption", """{"payerReceiver":"Payer","strike":0.0375,"expirationDate":"2027-03-15","underlyingMaturityDate":"2037-03-17","notionalAmount":25000000,"settlementType":"Physical"}""")]
    [InlineData("StructuredNote", """{"issuer":"Meridian Bank plc","underlying":"S&P 500 Index","maturityDate":"2031-12-15"}""")]
    [InlineData("Bond", """{"maturity":"2034-05-15","couponRate":4.25,"dayCountConvention":"30/360"}""")]
    [InlineData("Bond", """{"assetClassTermsVersion":5,"maturity":"2034-05-15","couponRate":4.25,"dayCount":"ACT/365F","paymentFrequency":"Semi-Annual"}""")]
    [InlineData("Bond", """{"maturity":"2034-05-15","couponType":"Step","stepSchedule":[{"stepDate":"2024-05-15","couponRate":4}]}""")]
    [InlineData("Swap", """{"effectiveDate":"2026-03-17","maturityDate":"2036-03-17","legs":[{"legType":"Fixed","currency":"USD","payReceive":"Pay","notionalAmount":1000000,"fixedRate":4.1},{"legType":"Floating","currency":"USD","payReceive":"Receive","notionalAmount":1000000,"index":"SOFR"}]}""")]
    public async Task AnUnchangedRowThatSpellsATermAnotherWay_IsAlreadyMastered(string assetClass, string terms)
    {
        var file = $$"""
            [{"assetClass":"{{assetClass}}","commonTerms":{"displayName":"Synthetic","currency":"USD"},"assetSpecificTerms":{{terms}},"identifiers":[{"kind":"InternalCode","value":"SYN-ALIAS","isPrimary":true}]}]
            """;
        var (importer, _, upserted) = Compose();
        var first = (await importer.ImportAsync(file, "json", "ops.importer")).Rows.Single();
        first.Outcome.Should().Be(SecurityMasterImportOutcome.Created, "{0}", first.Message);

        var second = (await importer.ImportAsync(file, "json", "ops.importer")).Rows.Single();

        second.Outcome.Should().Be(SecurityMasterImportOutcome.AlreadyMastered, "{0}", string.Join(", ", second.ChangedFields ?? []));
        upserted.Should().ContainSingle();
    }

    [Fact]
    public async Task AChangedTermUnderAnAlias_IsReportedUnderItsStoredName()
    {
        const string row = """
            [{"assetClass":"Bond","commonTerms":{"displayName":"Synthetic","currency":"USD"},"assetSpecificTerms":{"maturity":"2034-05-15","couponRate":4.25,"dayCountConvention":"30/360"},"identifiers":[{"kind":"InternalCode","value":"SYN-ALIAS","isPrimary":true}]}]
            """;
        var (importer, _, _) = Compose();
        await importer.ImportAsync(row, "json", "ops.importer");

        var changed = (await importer.ImportAsync(row.Replace("30/360", "ACT/360", StringComparison.Ordinal), "json", "ops.importer")).Rows.Single();

        changed.Outcome.Should().Be(SecurityMasterImportOutcome.AmendmentRequired);
        changed.ChangedFields.Should().Equal("assetSpecificTerms.dayCount");
    }

    [Fact]
    public async Task AFeedRowIsKnown_OnlyWhenOneActiveSecurityHoldsItNow()
    {
        var (importer, _, upserted, store) = ComposeWithStore();
        var owner = (await importer.ImportAsync(File, "csv", "ops.importer")).Rows[0].SecurityId!.Value;
        var rerun = Feed("SYNA", null);

        (await SecurityMasterFeedOwnerLookup.FindAsync(store, rerun, DateTimeOffset.UtcNow, default)).OwnerId.Should().Be(owner);
        (await SecurityMasterFeedOwnerLookup.FindAsync(store, Feed("NEWCO", null), DateTimeOffset.UtcNow, default))
            .Should().Be(SecurityMasterFeedOwner.None);

        var reused = await SecurityMasterFeedOwnerLookup.FindAsync(store, Feed("SYNA", "US5949181045"), DateTimeOffset.UtcNow, default);
        reused.OwnerId.Should().BeNull();
        reused.Conflict.Should().Contain(owner.ToString("D")).And.Contain("ticker reuse");
        upserted.Should().HaveCount(2);
    }

    private static CreateSecurityRequest Feed(string ticker, string? isin)
    {
        var now = DateTimeOffset.UtcNow;
        List<SecurityIdentifierDto> identifiers = [new(SecurityIdentifierKind.Ticker, ticker, true, now, Provider: "polygon")];
        if (isin is not null)
            identifiers.Add(new(SecurityIdentifierKind.Isin, isin, false, now, Provider: "polygon"));
        return new(Guid.NewGuid(), "Equity", default, default, identifiers, now, "polygon", "feed", ticker, null);
    }

    private static (SecurityMasterImportService Importer, SecurityMasterImportPlanner Planner, List<SecurityProjectionRecord> Upserted) Compose()
    {
        var (importer, planner, upserted, _) = ComposeWithStore();
        return (importer, planner, upserted);
    }

    private static (SecurityMasterImportService, SecurityMasterImportPlanner, List<SecurityProjectionRecord>, ISecurityMasterStore) ComposeWithStore()
    {
        var store = Substitute.For<ISecurityMasterStore>();
        var harness = new CanonicalAmendHarness(store);
        var mastered = harness.Upserted;
        store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => mastered.LastOrDefault(record => record.SecurityId == call.Arg<Guid>()));
        store.FindIdentityClaimsAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => mastered
                .Where(record => record.Identifiers.Any(id => id.Kind == call.Arg<SecurityIdentifierKind>() && id.Value == (string)call[1]))
                .Select(record => new SecurityIdentityClaim(record.SecurityId, true)).Distinct().ToArray());
        var planner = new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), store, new SecurityMasterCreateValidator(harness.Service));
        var importer = new SecurityMasterImportService(harness.Service, new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance, planner: planner);
        return (importer, planner, mastered, store);
    }
}
