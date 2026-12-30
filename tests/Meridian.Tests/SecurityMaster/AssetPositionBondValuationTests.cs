using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Protects the difference between a dirty valuation and a comparable posted carrying balance.</summary>
[Trait("Category", "Unit")]
public sealed class AssetPositionBondValuationTests
{
    [Fact]
    public async Task ValueAsync_OneMillionFaceThirtyE360Bullet_ExplainsTenThousandComparableDifference()
    {
        using var fixture = new AssetBondValuationFixture();

        var result = await fixture.ValueAsync();

        // Jan 1 -> Apr 1 is 90/360. 1,000,000 * 6% * .25 = 15,000.
        // Clean = 1,000,000 * 98/100. Dirty = 980,000 + 15,000.
        // Book = 970,000 principal + 15,000 recorded accrued, so difference is 10,000.
        result.Status.Should().Be("Ready", string.Join("; ", result.Blockers.Select(blocker => blocker.Reason)));
        result.BondExplanation.Should().NotBeNull();
        var bond = result.BondExplanation!;
        bond.Completeness.Should().Be("Complete");
        bond.OriginalFace.Should().Be(1_000_000m, "the unrelated quantity of seven is not face");
        bond.AnnualCouponRate.Should().Be(.06m);
        bond.AccrualStart.Should().Be(new DateOnly(2026, 1, 1));
        bond.AccrualEnd.Should().Be(new DateOnly(2026, 7, 1));
        bond.NextPaymentDate.Should().Be(new DateOnly(2026, 7, 1));
        bond.AccruedInterestPer100.Should().Be(1.5m);
        bond.CleanMarketValue.Should().Be(980_000m);
        bond.SettlementAccruedInterest.Should().Be(15_000m);
        bond.DirtyMarketValue.Should().Be(995_000m);
        bond.PrincipalCarryingAmount.Should().Be(970_000m);
        bond.AccruedInterestCarryingAmount.Should().Be(15_000m);
        bond.ComparableCarryingValue.Should().Be(985_000m);
        bond.MarketOverBookDifference.Should().Be(10_000m).And.NotBe(25_000m);
        result.MarketValue.Should().Be(995_000m);
        result.CarryingAmount.Should().Be(970_000m);
        result.UnrealizedPnl.Should().Be(10_000m);
        result.Currency.Should().Be("USD");
        result.CalculationId.Should().MatchRegex("^[0-9a-f]{64}$");
        bond.AccountingContributions.Should().HaveCount(2);
        bond.AccountingContributions.Select(line => line.EntryId).Should().BeEquivalentTo(
            fixture.Journals.Select(journal => journal.Entry.Lines[0].EntryId));
        bond.AccountingContributions.Should().OnlyContain(line => line.Currency == "USD");
        bond.Quotation.Should().Be(fixture.Selection!.Quotation);
        bond.PriceSelectionContentSha256.Should().MatchRegex("^[0-9a-f]{64}$");
        bond.SecurityVersion.Should().Be(7);
        bond.InputEvidence.Should().NotBeNull();
        await fixture.Ledger.Received(1).QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query =>
            query.LedgerBookId == AssetBondValuationFixture.BookId && query.EffectiveTo == fixture.Date),
            Arg.Any<CancellationToken>());
        await fixture.Ledger.DidNotReceive().AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>());
        var json = JsonSerializer.SerializeToElement(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.GetProperty("bondExplanation").GetProperty("marketOverBookDifference").ValueKind.Should().Be(JsonValueKind.String);
        json.GetProperty("bondExplanation").GetProperty("marketOverBookDifference").GetString().Should().Be("10000.00");
    }

    [Fact]
    public async Task ValueAsync_ReserializedNativeTerms_PreservesCompatibleEconomicsAndOriginalEvidence()
    {
        using var fixture = new AssetBondValuationFixture();
        using var common = JsonDocument.Parse("{ \"currency\": \"USD\", \"displayName\": \"Synthetic six-percent bullet bond\" }");
        using var terms = JsonDocument.Parse(JsonSerializer.Serialize(fixture.Security.AssetSpecificTerms,
            new JsonSerializerOptions { WriteIndented = true }));
        fixture.Security = fixture.Security with
        { CommonTerms = common.RootElement.Clone(), AssetSpecificTerms = terms.RootElement.Clone() };
        await fixture.PrepareAccountingEvidenceAsync();
        var sourcePath = Directory.EnumerateFiles(fixture.IncomeEvidenceDirectory, "*.json", SearchOption.AllDirectories).Single();
        var originalBytes = await File.ReadAllBytesAsync(sourcePath);
        using var envelope = JsonDocument.Parse(originalBytes);
        var retained = envelope.RootElement.GetProperty("Artifact").Deserialize<BondIncomePreparationArtifactDto>()!;
        var retainedSecurity = retained.Instruction.Security;
        BondSecurityTermsDigest.Compute(retainedSecurity.CommonTerms, retainedSecurity.AssetSpecificTerms)
            .Should().NotBe(BondSecurityTermsDigest.Compute(fixture.Security.CommonTerms, fixture.Security.AssetSpecificTerms),
                "the original raw-text digest contract preserves storage whitespace");
        JsonElement.DeepEquals(retainedSecurity.CommonTerms, fixture.Security.CommonTerms).Should().BeTrue();
        JsonElement.DeepEquals(retainedSecurity.AssetSpecificTerms, fixture.Security.AssetSpecificTerms).Should().BeTrue();
        _ = OpenLotAmortization.Project(retained.Instruction);

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Ready", string.Join("; ", result.Blockers.Select(blocker => blocker.Reason)));
        result.BondExplanation!.CleanMarketValue.Should().Be(980_000m);
        result.BondExplanation.SettlementAccruedInterest.Should().Be(15_000m);
        result.BondExplanation.DirtyMarketValue.Should().Be(995_000m);
        result.BondExplanation.ComparableCarryingValue.Should().Be(985_000m);
        result.UnrealizedPnl.Should().Be(10_000m);
        (await File.ReadAllBytesAsync(sourcePath)).Should().Equal(originalBytes);
    }

    [Theory]
    [InlineData("coupon")]
    [InlineData("schema")]
    [InlineData("nested-convention")]
    public async Task ValueAsync_SameVersionChangedTerms_RefusesComparisonWithoutRewritingNativeProof(string change)
    {
        using var fixture = new AssetBondValuationFixture();
        await fixture.PrepareAccountingEvidenceAsync();
        var sourcePath = Directory.EnumerateFiles(fixture.IncomeEvidenceDirectory, "*.json", SearchOption.AllDirectories).Single();
        var originalBytes = await File.ReadAllBytesAsync(sourcePath);
        var originalSourceHash = fixture.Journals[1].Entry.Metadata.EvidenceReferences.Single().ContentHash;
        var changed = JsonNode.Parse(fixture.Security.AssetSpecificTerms.GetRawText())!;
        if (change == "coupon")
            changed["couponRate"] = 7m;
        else if (change == "schema")
            changed["schemaVersion"] = 1;
        else
            changed["scheduleConventions"]!["couponCashBasis"] = "Level";
        fixture.Security = fixture.Security with { AssetSpecificTerms = JsonSerializer.SerializeToElement(changed) };
        fixture.Security.Version.Should().Be(fixture.PreparedIncome!.Security.Version);

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Partial");
        result.BondExplanation!.Completeness.Should().Be("Partial");
        result.BondExplanation.CleanMarketValue.Should().Be(980_000m);
        // A seven-percent coupon earns 1,000,000 * .07 * 90/360 = 17,500.
        result.BondExplanation.SettlementAccruedInterest.Should().Be(change == "coupon" ? 17_500m : 15_000m);
        result.BondExplanation.DirtyMarketValue.Should().Be(change == "coupon" ? 997_500m : 995_000m);
        result.BondExplanation.PrincipalCarryingAmount.Should().Be(970_000m);
        result.BondExplanation.AccruedInterestCarryingAmount.Should().Be(15_000m);
        result.BondExplanation.ComparableCarryingValue.Should().BeNull();
        result.UnrealizedPnl.Should().BeNull();
        result.Blockers.Should().Contain(blocker => blocker.Code == "AccruedBasisUnavailable");
        fixture.Journals[1].Entry.Metadata.EvidenceReferences.Single().ContentHash.Should().Be(originalSourceHash);
        (await File.ReadAllBytesAsync(sourcePath)).Should().Equal(originalBytes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ValueAsync_MissingPostedBalance_DoesNotTurnMissingIntoZero(bool missingPrincipal, bool missingAccrued)
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Journals.RemoveAll(journal =>
            missingPrincipal && journal.Entry.Lines[0].Account.Name == LedgerAccounts.SecuritiesAccountName
            || missingAccrued && journal.Entry.Lines[0].Account.Name == LedgerAccounts.AccruedInterestReceivableAccountName);

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Partial");
        result.MarketValue.Should().Be(995_000m);
        result.UnrealizedPnl.Should().BeNull();
        var bond = result.BondExplanation!;
        bond.Completeness.Should().Be("Partial");
        bond.PrincipalCarryingAmount.Should().Be(missingPrincipal ? null : 970_000m);
        bond.AccruedInterestCarryingAmount.Should().Be(missingAccrued ? null : 15_000m);
        bond.ComparableCarryingValue.Should().BeNull();
        bond.MarketOverBookDifference.Should().BeNull();
        result.Blockers.Should().NotBeEmpty().And.OnlyContain(blocker => !string.IsNullOrWhiteSpace(blocker.Reason));
    }

    [Fact]
    public async Task ValueAsync_CouponDateWithOffsettingRecordedAccrual_PreservesMeasuredZero()
    {
        using var fixture = new AssetBondValuationFixture(new(2026, 1, 1));
        fixture.Journals.Add(fixture.CreateJournal(3, LedgerAccounts.AccruedInterestReceivableAccountName, -15_000m));

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Partial", "legacy offsetting entries measure zero but have no current-period recognition proof");
        var bond = result.BondExplanation!;
        bond.SettlementAccruedInterest.Should().Be(0m);
        bond.AccruedInterestCarryingAmount.Should().Be(0m);
        bond.CleanMarketValue.Should().Be(980_000m);
        bond.DirtyMarketValue.Should().Be(980_000m);
        bond.ComparableCarryingValue.Should().BeNull();
        bond.MarketOverBookDifference.Should().BeNull();
        bond.AccountingContributions.Should().HaveCount(3, "zero is supported by two offsetting accrued entries");
    }

    [Fact]
    public async Task ValueAsync_EligibleObservedZeroCleanPrice_PreservesZeroWithoutYieldSolver()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Selection = fixture.Selection! with { GoldenCopyPrice = 0m };

        var result = await fixture.ValueAsync();

        result.BondExplanation!.CleanMarketValue.Should().Be(0m);
        result.BondExplanation.SettlementAccruedInterest.Should().Be(15_000m);
        result.BondExplanation.DirtyMarketValue.Should().Be(15_000m);
        result.BondExplanation.MarketOverBookDifference.Should().Be(-970_000m);
        result.Price.Should().Be(0m);
    }

    [Fact]
    public async Task ValueAsync_ProjectionCarryingMissing_UsesObservedPostedPrincipalWithoutInventingProjectionEvidence()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.ReplaceState(fixture.Snapshot.PositionEconomicStates.Single() with { CarryingAmount = null });

        var result = await fixture.ValueAsync();

        result.BondExplanation!.PrincipalCarryingAmount.Should().Be(970_000m);
        result.BondExplanation.ComparableCarryingValue.Should().Be(985_000m);
        result.UnrealizedPnl.Should().Be(10_000m);
    }

    [Fact]
    public async Task ValueAsync_ProjectionDisagreesWithPostedPrincipal_WithholdsComparableDifference()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.ReplaceState(fixture.Snapshot.PositionEconomicStates.Single() with { CarryingAmount = 960_000m });

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(995_000m);
        result.UnrealizedPnl.Should().BeNull();
        result.BondExplanation!.PrincipalCarryingAmount.Should().Be(970_000m);
        result.Blockers.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("EUR")]
    public async Task ValueAsync_SameCurrencyEvidence_PreservesNativeCurrencyWithoutTranslation(string currency)
    {
        using var fixture = new AssetBondValuationFixture(currency: currency);

        var result = await fixture.ValueAsync();

        result.Currency.Should().Be(currency);
        result.MarketValue.Should().Be(995_000m);
        result.BondExplanation!.ComparableCarryingValue.Should().Be(985_000m);
        result.UnrealizedPnl.Should().Be(10_000m);
        result.BondExplanation.AccountingContributions.Should().OnlyContain(line => line.Currency == currency);
        result.Inputs.Should().NotContain(input => input.Kind == "FxTranslation");
    }

    [Theory]
    [InlineData("USD", true)]
    [InlineData("EUR", false)]
    public async Task ValueAsync_StatedQuoteCurrency_MustBeTheBondCurrency(string quoteCurrency, bool valued)
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Selection = fixture.Selection! with { QuoteCurrency = quoteCurrency };

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(valued ? 995_000m : null);
        result.Blockers.Any(blocker => blocker.Code == SecurityPriceCurrency.MismatchCode).Should().Be(!valued);
    }

    [Theory]
    [InlineData("dirty")]
    [InlineData("currency-per-unit")]
    [InlineData("unspecified")]
    [InlineData("settlement")]
    [InlineData("stale")]
    [InlineData("missing")]
    public async Task ValueAsync_IncompatiblePriceEvidence_ProvidesActionableUnavailableResult(string failure)
    {
        using var fixture = new AssetBondValuationFixture();
        var selection = fixture.Selection!;
        var quote = selection.Quotation!;
        fixture.Selection = failure switch
        {
            "dirty" => selection with { Quotation = quote with { Basis = SecurityPriceBasis.Dirty } },
            "currency-per-unit" => selection with
            {
                Unit = SecurityPriceUnit.CurrencyPerUnit,
                Quotation = quote with { Convention = SecurityQuotationConvention.CurrencyPerUnit }
            },
            "unspecified" => selection with { Quotation = null },
            "settlement" => selection with { Quotation = quote with { SettlementDate = fixture.Date.AddDays(1) } },
            "stale" => selection with { IsStaleFallback = true, DaysStale = 10 },
            _ => null
        };

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Blocked");
        result.MarketValue.Should().BeNull();
        result.UnrealizedPnl.Should().BeNull();
        result.Blockers.Should().NotBeEmpty().And.OnlyContain(blocker => !string.IsNullOrWhiteSpace(blocker.Code)
            && !string.IsNullOrWhiteSpace(blocker.Reason));
    }

    [Fact]
    public async Task ValueAsync_DifferentSettlementAndBookDate_RetainsMarketCalculationButRefusesComparison()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Request = fixture.Request with { SettlementDate = new(2026, 4, 2) };
        fixture.Selection = fixture.Selection! with
        { Quotation = fixture.Selection.Quotation! with { SettlementDate = new(2026, 4, 2) } };

        var result = await fixture.ValueAsync();

        // 91/360 of 60,000 = 15,166.666...; declared currency rounding gives 15,166.67.
        result.BondExplanation!.CleanMarketValue.Should().Be(980_000m);
        result.BondExplanation.SettlementAccruedInterest.Should().Be(15_166.67m);
        result.BondExplanation.DirtyMarketValue.Should().Be(995_166.67m);
        result.BondExplanation.ComparableCarryingValue.Should().BeNull();
        result.UnrealizedPnl.Should().BeNull();
        result.Status.Should().Be("Partial");
        result.Blockers.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("EUR")]
    public async Task ValueAsync_MissingOrDifferentPostedCurrency_DoesNotPresentNominalComparison(string? recordedCurrency)
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Journals[1] = fixture.CreateJournal(2, LedgerAccounts.AccruedInterestReceivableAccountName,
            15_000m, currency: recordedCurrency);

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(995_000m);
        result.UnrealizedPnl.Should().BeNull();
        result.BondExplanation!.ComparableCarryingValue.Should().BeNull();
        result.Blockers.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("position")]
    [InlineData("account")]
    [InlineData("security")]
    public async Task ValueAsync_AccruedBalanceBelongsToAnotherScope_DoesNotBorrowItsAmount(string mismatch)
    {
        using var fixture = new AssetBondValuationFixture();
        var other = Guid.Parse("60000000-0000-0000-0000-000000000099");
        fixture.Journals[1] = fixture.CreateJournal(2, LedgerAccounts.AccruedInterestReceivableAccountName,
            15_000m, securityId: mismatch == "security" ? other : null,
            positionId: mismatch == "position" ? other : null,
            accountId: mismatch == "account" ? "another-custody" : null);

        var result = await fixture.ValueAsync();

        result.UnrealizedPnl.Should().BeNull();
        result.BondExplanation!.AccruedInterestCarryingAmount.Should().BeNull();
        result.BondExplanation.ComparableCarryingValue.Should().BeNull();
    }

    [Fact]
    public async Task ValueAsync_StaleEconomicStateVersion_RefusesBeforePricingOrLedgerReads()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Request = fixture.Request with { EconomicStateVersion = 99 };

        var result = await fixture.ValueAsync();

        result.Blockers.Should().Contain(blocker => blocker.Code == "EconomicStateChanged");
        result.MarketValue.Should().BeNull();
        await fixture.Pricing.DidNotReceiveWithAnyArgs().GetGoldenCopySelectionAsync(default, default, default, default);
        await fixture.Ledger.DidNotReceiveWithAnyArgs().QueryAsync(default!, default);
    }

    [Theory]
    [InlineData("missing-posted-receipt")]
    [InlineData("wrong-journal")]
    [InlineData("missing-lot")]
    [InlineData("new-security-terms")]
    public async Task ValueAsync_LabelledSourceWithoutExactPostedAuthority_WithholdsComparableDifference(string failure)
    {
        using var fixture = new AssetBondValuationFixture();
        await fixture.PrepareAccountingEvidenceAsync();
        switch (failure)
        {
            case "missing-posted-receipt":
                fixture.CouponReceipts.Clear();
                break;
            case "wrong-journal":
                fixture.CouponReceipts[0] = fixture.CouponReceipts[0] with
                { JournalEntryId = Guid.Parse("60000000-0000-0000-0000-000000000099") };
                break;
            case "missing-lot":
                fixture.Lots.Clear();
                break;
            default:
                fixture.Security = fixture.Security with { Version = fixture.Security.Version + 1 };
                break;
        }

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Partial");
        result.BondExplanation!.DirtyMarketValue.Should().Be(995_000m);
        result.BondExplanation.Completeness.Should().Be("Partial");
        if (failure == "missing-lot")
        {
            result.BondExplanation.PrincipalCarryingAmount.Should().BeNull();
            result.BondExplanation.AccruedInterestCarryingAmount.Should().BeNull(
                "without canonical lot authority the acquisition's other asset leg cannot be excluded from balance completeness");
            result.Blockers.Should().Contain(blocker => blocker.Code == "UnclassifiedPositionAsset")
                .And.Contain(blocker => blocker.Code == "PrincipalCarryingUnavailable")
                .And.Contain(blocker => blocker.Code == "AccruedCarryingUnavailable");
            result.BondExplanation.AccountingContributions.Should().ContainSingle(line =>
                line.EntryId == fixture.Journals[1].Entry.Lines[0].EntryId
                && line.Component == "AccruedInterest" && line.Debit == 15_000m && line.Credit == 0m,
                "an individually observed line remains evidence without becoming a complete balance");
        }
        else
        {
            result.BondExplanation.AccruedInterestCarryingAmount.Should().Be(15_000m,
                "the scoped observed balance remains available when its recorded role is known but compatibility cannot be verified");
            result.Blockers.Should().Contain(blocker => blocker.Code == "AccruedBasisUnavailable");
        }
        result.BondExplanation.ComparableCarryingValue.Should().BeNull();
        result.UnrealizedPnl.Should().BeNull();
    }

    [Fact]
    public async Task ValueAsync_RetainedIncomeSourceChanged_RefusesComparisonWithoutRewritingPostedEvidence()
    {
        using var fixture = new AssetBondValuationFixture();
        await fixture.PrepareAccountingEvidenceAsync();
        var journalBefore = JsonSerializer.SerializeToElement(fixture.Journals[1]);
        var path = Directory.EnumerateFiles(fixture.IncomeEvidenceDirectory, "*.json", SearchOption.AllDirectories).Single();
        var envelope = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        envelope["Artifact"]!["Instruction"]!["BondIncome"]!["CurrentAccruedInterest"] = 25_000m;
        await File.WriteAllTextAsync(path, envelope.ToJsonString());

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(995_000m);
        result.UnrealizedPnl.Should().BeNull();
        result.Blockers.Should().Contain(blocker => blocker.Code == "AccruedBasisUnavailable");
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(fixture.Journals[1]), journalBefore).Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ValueAsync_NativeReceiptIntegrityFailure_ReportsActionableUnavailableBasis(int failingRead)
    {
        using var fixture = new AssetBondValuationFixture();
        await fixture.PrepareAccountingEvidenceAsync();
        var receiptReads = 0;
        var retainedReceipt = fixture.CouponReceipts.Single();
        ((IBondCouponRecognitionStore)fixture.Ledger).GetCouponRecognitionReceiptAsync(
                Arg.Any<AccountCashForecastScopeDto>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++receiptReads == failingRead
                ? Task.FromException<BondCouponRecognitionReceiptDto?>(new InvalidDataException("Synthetic coupon receipt integrity failure."))
                : Task.FromResult<BondCouponRecognitionReceiptDto?>(retainedReceipt));

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(995_000m);
        result.UnrealizedPnl.Should().BeNull();
        result.BondExplanation!.ComparableCarryingValue.Should().BeNull();
        if (failingRead == 2)
        {
            result.BondExplanation.PrincipalCarryingAmount.Should().Be(970_000m);
            result.BondExplanation.AccruedInterestCarryingAmount.Should().Be(15_000m,
                "the later compatibility check cannot erase a verified observed native balance");
        }
        receiptReads.Should().Be(failingRead,
            "the fixture must reach the intended original-mapping or later compatibility read");
        result.Status.Should().Be("Partial");
        result.Blockers.Should().Contain(blocker => blocker.Code == "AccruedBasisUnavailable"
            && !string.IsNullOrWhiteSpace(blocker.Reason));
    }

    [Fact]
    public async Task ValueAsync_NativeActivePositionAndSeparateLedgerPath_ResolvesFinancialOwnerFromBook()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Snapshot.BookPositions.Single().Status.Should().Be("Active");
        fixture.Snapshot.BookPositions.Single().PrimaryAccountId.Should().Be("Assets:Bonds");
        fixture.Book.FundStructureNodeId.Should().Be(Guid.Parse(AssetBondValuationFixture.AccountId));
        fixture.Journals[1].Entry.Lines[0].Account.SecurityId.Should().BeNull("native coupon identity is carried by dimensions, journal metadata and the canonical lot");
        fixture.Journals[1].Entry.Lines[0].Account.Symbol.Should().BeNull();

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Ready", string.Join("; ", result.Blockers.Select(blocker => blocker.Reason)));
        result.AccountId.Should().Be(AssetBondValuationFixture.AccountId);
        result.UnrealizedPnl.Should().Be(10_000m);
        fixture.CouponReceipts.Single().Instruction.IncomeInstruction.BondIncome!.CurrentProjection.Context.SettlementDate
            .Should().Be(new DateOnly(2026, 1, 1));
        fixture.CouponReceipts.Single().Instruction.IncomeInstruction.BondIncome!.AmortizationProjection.Context.SettlementDate
            .Should().Be(new DateOnly(2026, 4, 1));
    }

    [Fact]
    public async Task PrepareAccountingEvidence_UsesRealNativeProducersAndPassesCanonicalIncomeValidation()
    {
        using var fixture = new AssetBondValuationFixture();

        await fixture.PrepareAccountingEvidenceAsync();

        var instruction = fixture.PreparedIncome!;
        var inputs = instruction.BondIncome!;
        inputs.AcquisitionProjection.ModelVersion.Should().Be(BondIncomeCalculator.SeparatedAccrualWorkflowModelVersion);
        inputs.CurrentProjection.ModelVersion.Should().Be(BondIncomeCalculator.SeparatedAccrualWorkflowModelVersion);
        inputs.AcquisitionProjection.Context.AsOf.Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        inputs.AcquisitionProjection.Context.SettlementDate.Should().Be(new DateOnly(2026, 1, 1));
        inputs.CurrentProjection.Context.SettlementDate.Should().Be(new DateOnly(2026, 1, 1));
        inputs.AmortizationProjection.Context.SettlementDate.Should().Be(new DateOnly(2026, 4, 1));
        instruction.SecurityEvidence.EvidenceVersion.Should().Be(fixture.Security.Version);
        inputs.BookedTarget.Should().NotBeNull();
        inputs.AccountingYieldCertificate.Should().NotBeNull();
        inputs.AcquisitionProjection.CashFlows.Last().OutstandingPrincipal.Should().Be(0m);
        var validate = () => OpenLotAmortization.Project(instruction);
        validate.Should().NotThrow("real BondWorkflowService, BondIncomeService and BondCouponRecognitionService produced this preparation");
        // Independent contractual expectation: 1,000,000 * 6% * (90 / 360).
        BondIncomeCalculator.Project(instruction.ExpectedLot, inputs).CouponIncome.Should().Be(15_000m);
        fixture.CouponReceipts.Single().Instruction.CumulativeReceivableEarned.Should().Be(15_000m);
        fixture.CouponReceipts.Single().Instruction.Lines.Should().Contain(line =>
            line.AccountId == "Assets:CouponReceivable" && line.Debit == 15_000m && line.Credit == 0m);
    }

    [Fact]
    public async Task ValueAsync_RenamedNativeLedgerAccounts_UsesRetainedLotAndCouponAccountMappings()
    {
        using var fixture = new AssetBondValuationFixture(principalLedgerName: "Insurance Bond Holdings",
            accruedLedgerName: "Investment Coupon Receivable");

        var result = await fixture.ValueAsync();

        result.Status.Should().Be("Ready", string.Join("; ", result.Blockers.Select(blocker => blocker.Reason)));
        result.BondExplanation!.PrincipalCarryingAmount.Should().Be(970_000m);
        result.BondExplanation.AccruedInterestCarryingAmount.Should().Be(15_000m);
        result.BondExplanation.ComparableCarryingValue.Should().Be(985_000m);
        result.UnrealizedPnl.Should().Be(10_000m);
        result.BondExplanation.AccountingContributions.Select(line => line.LedgerAccountName)
            .Should().BeEquivalentTo(["Insurance Bond Holdings", "Investment Coupon Receivable"]);
        var source = fixture.CouponReceipts.Single().Instruction;
        source.AccountMappings!.Receivable.Should().Be("Assets:CouponReceivable");
        source.Accounts.Single(account => account.Path == source.AccountMappings.Receivable).LedgerName
            .Should().Be("Investment Coupon Receivable");
    }

    [Fact]
    public async Task ValueAsync_UnclassifiedAssetWithMetadataPosition_RefusesIncompleteAccountingExplanation()
    {
        using var fixture = new AssetBondValuationFixture();
        await fixture.PrepareAccountingEvidenceAsync();
        var unknown = fixture.CreateJournal(3, "Unreconciled Bond Asset", 100m);
        var lines = unknown.Entry.Lines.Select(line => new LedgerEntry(line.EntryId, line.JournalEntryId,
            line.Timestamp, line.Account, line.Debit, line.Credit, line.Description,
            line.Dimensions! with { PositionId = null }, line.Currency)).ToArray();
        fixture.Journals.Add(unknown with
        {
            Entry = new(unknown.Entry.JournalEntryId, unknown.Entry.Timestamp, unknown.Entry.Description, lines,
                unknown.Entry.Metadata with
                {
                    Tags = new Dictionary<string, string>
                    { ["bookPositionId"] = AssetBondValuationFixture.PositionId.ToString("D") }
                })
        });

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(995_000m);
        result.BondExplanation!.ComparableCarryingValue.Should().BeNull();
        result.UnrealizedPnl.Should().BeNull();
        result.Blockers.Should().Contain(blocker => blocker.Code == "UnclassifiedPositionAsset");
    }

    [Fact]
    public async Task ValueAsync_MetadataPositionConflictsWithLinePosition_RefusesAmbiguousAccruedScope()
    {
        using var fixture = new AssetBondValuationFixture();
        var journal = fixture.Journals[1];
        fixture.Journals[1] = journal with
        {
            Entry = new(journal.Entry.JournalEntryId, journal.Entry.Timestamp, journal.Entry.Description, journal.Entry.Lines,
                journal.Entry.Metadata with
                {
                    Tags = new Dictionary<string, string>
                    { ["bookPositionId"] = "60000000-0000-0000-0000-000000000099" }
                })
        };

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(995_000m);
        result.UnrealizedPnl.Should().BeNull();
        result.BondExplanation!.AccruedInterestCarryingAmount.Should().BeNull();
        result.Blockers.Should().Contain(blocker => blocker.Code == "PostedBalanceScopeUnavailable");
    }

    [Fact]
    public async Task ValueAsync_ExplicitAccountSecurityConflictsWithCanonicalDimensions_RefusesComparison()
    {
        using var fixture = new AssetBondValuationFixture();
        fixture.Journals[1] = fixture.CreateJournal(2, LedgerAccounts.AccruedInterestReceivableAccountName, 15_000m,
            accountSecurityId: Guid.Parse("60000000-0000-0000-0000-000000000099"));

        var result = await fixture.ValueAsync();

        result.MarketValue.Should().Be(995_000m);
        result.UnrealizedPnl.Should().BeNull();
        result.BondExplanation!.AccruedInterestCarryingAmount.Should().BeNull();
        result.Blockers.Should().Contain(blocker => blocker.Code == "PostedBalanceScopeUnavailable");
    }
}
