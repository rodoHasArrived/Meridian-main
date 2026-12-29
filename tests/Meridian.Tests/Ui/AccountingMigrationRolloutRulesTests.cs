using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Pins the rollout rules that the migration artifact store and production readiness both apply.
/// The dimension names and kind codes are retained in messages, issue codes, run identifiers and
/// evidence references, so a change here changes persisted values.
/// </summary>
public sealed class AccountingMigrationRolloutRulesTests
{
    private static readonly string[] AllCanonicalDimensions =
    [
        "fund",
        "ledger book",
        "entity",
        "sleeve",
        "strategy",
        "investor",
        "capital account",
        "instrument",
        "tax lot",
        "cost center",
        "counterparty",
        "organization",
        "portfolio",
        "account",
        "customer",
        "vendor",
        "project",
        "external GL",
    ];

    private static LedgerDimensionSetDto FullCoverage()
        => new(
            FundId: "fund-1",
            EntityId: "entity-1",
            SleeveId: "sleeve-1",
            StrategyId: "strategy-1",
            InvestorId: "investor-1",
            CapitalAccountId: "capital-1",
            InstrumentId: Guid.Parse("11111111-1111-1111-1111-111111111111"),
            TaxLotId: "lot-1",
            CostCenterId: "cc-1",
            CounterpartyId: "cp-1",
            ExternalGlDimensions: new Dictionary<string, string> { ["segment"] = "100" },
            OrganizationId: "org-1",
            PortfolioId: "portfolio-1",
            BookId: "22222222-2222-2222-2222-222222222222",
            AccountId: "account-1",
            CustomerId: "customer-1",
            VendorId: "vendor-1",
            ProjectId: "project-1");

    [Fact]
    public void MissingCanonicalProductionDimensions_EmptySet_NamesEveryDimensionInRetainedOrder()
    {
        AccountingMigrationRolloutRules.MissingCanonicalProductionDimensions(new LedgerDimensionSetDto())
            .Should().Equal(AllCanonicalDimensions);
    }

    [Fact]
    public void MissingCanonicalProductionDimensions_FullCoverage_IsEmpty()
    {
        AccountingMigrationRolloutRules.MissingCanonicalProductionDimensions(FullCoverage())
            .Should().BeEmpty();
    }

    [Fact]
    public void MissingCanonicalProductionDimensions_WhitespaceCountsAsMissing()
    {
        var dimensions = FullCoverage() with { SleeveId = "  ", TaxLotId = "" };

        AccountingMigrationRolloutRules.MissingCanonicalProductionDimensions(dimensions)
            .Should().Equal("sleeve", "tax lot");
    }

    [Theory]
    [InlineData("", "100")]
    [InlineData("segment", " ")]
    public void MissingCanonicalProductionDimensions_BlankExternalGlKeyOrValue_ReportsExternalGl(string key, string value)
    {
        var dimensions = FullCoverage() with
        {
            ExternalGlDimensions = new Dictionary<string, string> { ["segment"] = "100", [key] = value },
        };

        AccountingMigrationRolloutRules.MissingCanonicalProductionDimensions(dimensions)
            .Should().Equal("external GL");
    }

    [Theory]
    [InlineData(AccountingMigrationRunKindDto.LedgerBookScope, "ledger-book-scope")]
    [InlineData(AccountingMigrationRunKindDto.HistoricalJournalBackfill, "historical-journal-backfill")]
    [InlineData(AccountingMigrationRunKindDto.DimensionalBackfill, "dimensional-backfill")]
    [InlineData(AccountingMigrationRunKindDto.AccountingConfigurationPromotion, "configuration-promotion")]
    [InlineData(AccountingMigrationRunKindDto.CloseReportingEvidence, "close-reporting-evidence")]
    public void KindCode_IsTheRetainedCodeForEachKind(AccountingMigrationRunKindDto kind, string expected)
    {
        AccountingMigrationRolloutRules.KindCode(kind).Should().Be(expected);
    }

    [Fact]
    public void KindCode_CoversEveryDeclaredKind()
    {
        // A new kind must get an explicit code; the lower-cased enum name is only a fallback.
        var codes = Enum.GetValues<AccountingMigrationRunKindDto>()
            .Select(AccountingMigrationRolloutRules.KindCode)
            .ToArray();

        codes.Should().OnlyHaveUniqueItems();
        codes.Should().OnlyContain(code => code.Contains('-'));
    }

    [Fact]
    public void KindCode_UndeclaredKind_FallsBackToTheLowerCasedValue()
    {
        AccountingMigrationRolloutRules.KindCode((AccountingMigrationRunKindDto)99).Should().Be("99");
    }
}
