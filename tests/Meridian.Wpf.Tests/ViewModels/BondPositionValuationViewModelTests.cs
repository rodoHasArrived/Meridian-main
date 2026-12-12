#if WINDOWS
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.ViewModels.SecurityMaster;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class BondPositionValuationViewModelTests
{
    [Fact]
    public void Passport_ExposesValuationWithinExistingBondToolsAndDisposesOldContext()
    {
        var editor = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        { Parameter = new SecurityPassportEditorParameter(BondPositionValuationFixture.SecurityId, 3, "Synthetic USD bond", "Bond") };
        var first = editor.BondPositionValuation;
        first.Should().NotBeNull();
        editor.Parameter = new SecurityPassportEditorParameter(BondPositionValuationFixture.SecurityId, 3, "Synthetic Equity", "Equity");
        editor.BondPositionValuation.Should().BeNull();
        first!.RefreshPositionsCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Calculate_RequiresExplicitSettlementAndDisplaysTheCompatible10000Difference()
    {
        var client = Client();
        using var view = await OpenAsync(client);
        view.SettlementDate.Should().BeNull("acquisition settlement must not become valuation settlement");
        view.CalculateCommand.CanExecute(null).Should().BeFalse();
        view.SettlementDate = new DateTime(2026, 4, 1);
        await view.CalculateCommand.ExecuteAsync(null);

        _ = client.Received(1).GetAssetMarketValuationAsync(Arg.Is<AssetPositionMarketValuationRequest>(request =>
            request.SecurityId == BondPositionValuationFixture.SecurityId && request.PositionId == BondPositionValuationFixture.PositionId
            && request.LedgerBookId == BondPositionValuationFixture.BookId && request.AccountId == BondPositionValuationFixture.AccountId
            && request.ValuationDate == new DateOnly(2026, 4, 1) && request.SettlementDate == new DateOnly(2026, 4, 1)
            && request.EconomicStateId == BondPositionValuationFixture.StateId && request.EconomicStateVersion == 1), Arg.Any<CancellationToken>());
        view.Metrics.Should().Contain(row => row.Label == "Clean market value · USD" && row.Value == "980000.00");
        view.Metrics.Should().Contain(row => row.Label == "Settlement accrued interest · USD" && row.Value == "15000.00");
        view.Metrics.Should().Contain(row => row.Label == "Dirty market value · USD" && row.Value == "995000.00");
        view.Metrics.Should().Contain(row => row.Label == "Principal carrying amount · USD" && row.Value == "970000.00");
        view.Metrics.Should().Contain(row => row.Label == "Recorded accrued-interest carrying amount · USD" && row.Value == "15000.00");
        view.Metrics.Should().Contain(row => row.Label == "Comparable carrying value · USD" && row.Value == "985000.00");
        view.Metrics.Should().Contain(row => row.Label == "Market-over-book difference · USD" && row.Value == "10000.00");
        view.Metrics.Should().NotContain(row => row.Value == "25000.00");
        view.SelectedPosition!.FinancialAccountId.Should().Be(BondPositionValuationFixture.AccountId);
        view.SelectedPosition.Position.PrimaryAccountId.Should().Be("Assets:Bonds");
        view.Evidence.Should().Contain(value => value.Contains("Observation revision unavailable"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("conflicting")]
    [InlineData("invalid-dimension")]
    [InlineData("empty-owner")]
    public async Task FinancialAccountOwnership_MissingOrConflicting_DisablesValuationWithoutUsingCarryingGl(string defect)
    {
        var client = Client();
        var operations = BondPositionValuationFixture.Operations();
        var position = operations.BookPositions.Single();
        var book = position.BookContext with
        {
            FundStructureNodeKind = defect == "missing" ? FundStructureNodeKindDto.Entity : FundStructureNodeKindDto.Account,
            FundStructureNodeId = defect == "empty-owner" ? Guid.Empty : Guid.Parse(BondPositionValuationFixture.AccountId),
            Dimensions = defect == "conflicting" ? new(AccountId: "60000000-0000-0000-0000-000000000008")
                : defect == "invalid-dimension" ? new(AccountId: "Assets:Bonds") : null
        };
        client.GetAssetOperationsAsync(BondPositionValuationFixture.SecurityId, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<AssetOperationsDetailDto>.Ok(operations with { BookPositions = [position with { BookContext = book, PrimaryAccountId = BondPositionValuationFixture.AccountId }] }));
        using var view = await OpenAsync(client);
        view.SettlementDate = new DateTime(2026, 4, 1);
        view.SelectedPosition!.FinancialAccountId.Should().BeNull();
        view.CalculateCommand.CanExecute(null).Should().BeFalse();
        view.LoadHistoryCommand.CanExecute(null).Should().BeFalse();
        view.StatusText.Should().Contain("one account").And.Contain("missing or conflicting ownership");
    }

    [Fact]
    public async Task FinancialAccountOwnership_UsesExplicitAccountDimensionForNonAccountBook()
    {
        var client = Client();
        var operations = BondPositionValuationFixture.Operations();
        var position = operations.BookPositions.Single();
        client.GetAssetOperationsAsync(BondPositionValuationFixture.SecurityId, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<AssetOperationsDetailDto>.Ok(operations with { BookPositions = [position with
            { BookContext = position.BookContext with { FundStructureNodeKind = FundStructureNodeKindDto.Entity,
                Dimensions = new(AccountId: BondPositionValuationFixture.AccountId) } }] }));
        using var view = await OpenAsync(client);
        view.SettlementDate = new DateTime(2026, 4, 1);
        await view.CalculateCommand.ExecuteAsync(null);
        view.SelectedPosition!.FinancialAccountId.Should().Be(BondPositionValuationFixture.AccountId);
        view.Metrics.Should().Contain(row => row.Label == "Market-over-book difference · USD" && row.Value == "10000.00");
    }

    [Fact]
    public async Task MissingPrincipalCarrying_RemainsUnavailableAndMeasuredAccruedZeroStaysZero()
    {
        var client = Client();
        var result = BondPositionValuationFixture.Result();
        client.GetAssetMarketValuationAsync(Arg.Any<AssetPositionMarketValuationRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<AssetPositionMarketValuationDto>.Ok(result with
            {
                Status = "Partial", CarryingAmount = null, UnrealizedPnl = null,
                BondExplanation = result.BondExplanation! with
                { PrincipalCarryingAmount = null, AccruedInterestCarryingAmount = 0m, ComparableCarryingValue = null, MarketOverBookDifference = null },
                Blockers = [new("PrincipalBalanceMissing", "Retain compatible posted principal evidence.", "UnrealizedPnl")]
            }));
        using var view = await OpenAsync(client);
        view.SettlementDate = new DateTime(2026, 4, 1);
        await view.CalculateCommand.ExecuteAsync(null);
        view.Metrics.Should().Contain(row => row.Label == "Recorded accrued-interest carrying amount · USD" && row.Value == "0");
        view.Metrics.Should().Contain(row => row.Label == "Principal carrying amount · USD" && row.Value == "Unavailable");
        view.Metrics.Should().Contain(row => row.Label == "Market-over-book difference · USD" && row.Value == "Unavailable");
        view.Blockers.Should().ContainSingle().Which.Should().Contain("Retain compatible posted");
    }

    [Fact]
    public async Task SettlementChange_CancelsAndIgnoresDelayedEarlierResult()
    {
        var client = Client();
        var pending = new TaskCompletionSource<ApiResponse<AssetPositionMarketValuationDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sentToken = default;
        client.GetAssetMarketValuationAsync(Arg.Any<AssetPositionMarketValuationRequest>(), Arg.Any<CancellationToken>())
            .Returns(pending.Task).AndDoes(call => sentToken = call.ArgAt<CancellationToken>(1));
        using var view = await OpenAsync(client);
        view.SettlementDate = new DateTime(2026, 4, 1);
        var calculation = view.CalculateCommand.ExecuteAsync(null);
        view.SettlementDate = new DateTime(2026, 4, 2);
        sentToken.IsCancellationRequested.Should().BeTrue();
        pending.SetResult(ApiResponse<AssetPositionMarketValuationDto>.Ok(BondPositionValuationFixture.Result()));
        await calculation;
        view.Metrics.Should().BeEmpty();
        view.CalculationIdentity.Should().Be("No calculation loaded");
        view.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RetainPinsSelectedReceipt_AndReopenPreservesOriginalAfterPriceCorrection()
    {
        var client = Client();
        using var view = await OpenAsync(client);
        view.SettlementDate = new DateTime(2026, 4, 1);
        await view.CalculateCommand.ExecuteAsync(null);
        await view.RetainCommand.ExecuteAsync(null);
        _ = client.Received(1).RetainAssetMarketValuationAsync(Arg.Is<RetainAssetPositionValuationRequest>(request =>
            request.ExpectedCalculationId == BondPositionValuationFixture.Hash && request.Valuation.SelectionReceiptId == BondPositionValuationFixture.ReceiptId
            && request.Valuation.KnownAt == null), Arg.Any<CancellationToken>());
        var corrected = BondPositionValuationFixture.Result();
        client.GetAssetMarketValuationAsync(Arg.Any<AssetPositionMarketValuationRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<AssetPositionMarketValuationDto>.Ok(corrected with { Price = 99m, MarketValue = 1005000m, UnrealizedPnl = 20000m,
                CalculationId = new string('c', 64), BondExplanation = corrected.BondExplanation! with { CleanMarketValue = 990000m, DirtyMarketValue = 1005000m, MarketOverBookDifference = 20000m } }));
        await view.CalculateCommand.ExecuteAsync(null);
        view.Metrics.Should().Contain(row => row.Label == "Market-over-book difference · USD" && row.Value == "20000");
        await view.LoadHistoryCommand.ExecuteAsync(null);
        view.SelectedRetained = view.History.Single();
        await view.ReopenCommand.ExecuteAsync(null);
        view.Metrics.Should().Contain(row => row.Label == "Market-over-book difference · USD" && row.Value == "10000.00");
        view.RetainedText.Should().Contain("Original retained result");
    }

    [Fact]
    public async Task ForeignBookResponse_IsUnavailableWithoutDisplayingAmounts()
    {
        var client = Client();
        client.GetAssetMarketValuationAsync(Arg.Any<AssetPositionMarketValuationRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<AssetPositionMarketValuationDto>.Ok(BondPositionValuationFixture.Result() with { LedgerBookId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") }));
        using var view = await OpenAsync(client);
        view.SettlementDate = new DateTime(2026, 4, 1);
        await view.CalculateCommand.ExecuteAsync(null);
        view.Metrics.Should().BeEmpty();
        view.StatusText.Should().Contain("does not match");
    }

    private static IWorkstationSecurityMasterApiClient Client()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.GetAssetOperationsAsync(BondPositionValuationFixture.SecurityId, Arg.Any<CancellationToken>()).Returns(ApiResponse<AssetOperationsDetailDto>.Ok(BondPositionValuationFixture.Operations()));
        client.GetAssetMarketValuationAsync(Arg.Any<AssetPositionMarketValuationRequest>(), Arg.Any<CancellationToken>()).Returns(ApiResponse<AssetPositionMarketValuationDto>.Ok(BondPositionValuationFixture.Result()));
        client.RetainAssetMarketValuationAsync(Arg.Any<RetainAssetPositionValuationRequest>(), Arg.Any<CancellationToken>()).Returns(ApiResponse<RetainedAssetPositionValuationDto>.Ok(BondPositionValuationFixture.Retained()));
        client.ListRetainedAssetMarketValuationsAsync(Arg.Any<AssetPositionMarketValuationRequest>(), Arg.Any<CancellationToken>()).Returns(ApiResponse<IReadOnlyList<RetainedAssetPositionValuationDto>>.Ok([BondPositionValuationFixture.Retained()]));
        client.GetRetainedAssetMarketValuationAsync(Arg.Any<AssetPositionMarketValuationRequest>(), BondPositionValuationFixture.Hash, Arg.Any<CancellationToken>()).Returns(ApiResponse<RetainedAssetPositionValuationDto>.Ok(BondPositionValuationFixture.Retained()));
        return client;
    }

    private static async Task<BondPositionValuationViewModel> OpenAsync(IWorkstationSecurityMasterApiClient client)
    {
        var view = new BondPositionValuationViewModel(client, BondPositionValuationFixture.SecurityId);
        await view.RefreshPositionsCommand.ExecuteAsync(null);
        view.Positions.Should().ContainSingle();
        view.SelectedPosition = view.Positions.Single();
        return view;
    }
}

internal static class BondPositionValuationFixture
{
    internal static readonly Guid SecurityId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    internal static readonly Guid PositionId = Guid.Parse("20000000-0000-0000-0000-000000000001");
    internal static readonly Guid BookId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    internal static readonly Guid StateId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    internal static readonly Guid ReceiptId = Guid.Parse("50000000-0000-0000-0000-000000000001");
    internal const string AccountId = "60000000-0000-0000-0000-000000000007";
    internal static readonly string Hash = new('a', 64);
    internal static readonly DateOnly Day = new(2026, 4, 1);
    internal static readonly DateTimeOffset Observed = new(2026, 4, 1, 16, 0, 0, TimeSpan.Zero);
    internal static AssetPositionMarketValuationRequest Request() => new(SecurityId, PositionId, BookId, AccountId, Day, StateId, 1) { SettlementDate = Day };
    internal static AssetOperationsDetailDto Operations()
    {
        var book = new AccountingBookContextDto(BookId, "synthetic-fund", Guid.Parse(AccountId), FundStructureNodeKindDto.Account,
            "Synthetic USD book", "USD", AccountingBasisKindDto.Gaap, "synthetic-policy", "1");
        var state = new PositionEconomicStateDto(StateId, PositionId, Day, "USD", 1, Quantity: 1000000m, OriginalFaceAmount: 1000000m,
            CarryingAmount: 970000m, SettlementDate: new DateOnly(2026, 1, 1));
        return new(new(SecurityId, "Bond", "Synthetic USD bond", "SYNTHETIC", []), [], [], [], [], [], [], [], [],
            new(SecurityId, "Ready", [], [], [], [], Observed, "Synthetic", null), [])
        { BookPositions = [new(PositionId, SecurityId, Guid.Parse("70000000-0000-0000-0000-000000000001"), book, "Long", "Active", new DateOnly(2026, 1, 1), PrimaryAccountId: "Assets:Bonds", CurrentEconomicState: state)] };
    }
    internal static AssetPositionMarketValuationDto Result() => new(SecurityId, PositionId, BookId, AccountId, Day, StateId, 1, "Ready", "synthetic-fund", 1,
        "USD", "Gaap", "Long", "positive-fixed-bullet", "1", "Clean face × price / 100; settlement accrual uses declared 30E/360.",
        "Dirty market value less compatible principal and accrued carrying amount; unposted comparison.", 1000000m, 970000.00m, 98m, SecurityPriceUnit.PercentOfPar, 995000.00m, 10000.00m,
        Observed, Observed, "Current", false, 0, "Synthetic custodian", ReceiptId, [new("PriceSelectionReceipt", ReceiptId.ToString("D"))], [], [])
    {
        CalculationId = Hash,
        BondExplanation = new()
        {
            SettlementDate = Day, CarryingAsOfDate = Day, AccrualStart = new(2026, 1, 1), AccrualEnd = new(2026, 7, 1), NextPaymentDate = new(2026, 7, 1),
            DayCountConvention = "30E/360", CouponCashBasis = "Level", Completeness = "Complete", OriginalFace = 1000000m, AnnualCouponRate = 0.06m, AccruedInterestPer100 = 1.5m,
            CleanMarketValue = 980000.00m, SettlementAccruedInterest = 15000.00m, DirtyMarketValue = 995000.00m, PrincipalCarryingAmount = 970000.00m,
            AccruedInterestCarryingAmount = 15000.00m, ComparableCarryingValue = 985000.00m, MarketOverBookDifference = 10000.00m,
            Quotation = new(SecurityPriceBasis.Clean, SecurityQuotationConvention.Per100Face, SecurityQuoteStatus.Evaluated, Day, "Explicit retained settlement")
        }
    };
    internal static RetainedAssetPositionValuationDto Retained() => new(Hash, "synthetic-vault", "retained-bond", new string('b', 64), Observed.AddMinutes(1), Result());
}
#endif
