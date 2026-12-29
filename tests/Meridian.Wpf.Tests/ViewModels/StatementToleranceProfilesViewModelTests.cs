using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// The desktop tolerance profile viewer presents the shared catalog read-only: a pending loosening is
/// visible with its changes, null settings render as their defaults, and a failed read never shows a
/// fabricated default profile.
/// </summary>
public sealed class StatementToleranceProfilesViewModelTests
{
    private static readonly DateTimeOffset ChangedAt = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Refresh_ShowsPendingLooseningWithProposerReasonAndEachChange()
    {
        var vm = new StatementToleranceProfilesViewModel(new FakeClient(ApiResponse<StatementToleranceProfileCatalogDto>.Ok(Catalog())));

        await vm.RefreshAsync();

        vm.IsUnavailable.Should().BeFalse();
        vm.HasCatalog.Should().BeTrue();
        vm.StatusText.Should().Contain("2 profiles").And.Contain("1 loosening is waiting for approval");
        vm.Profiles.Select(static p => p.ProfileId).Should().Equal("default", "broker-a");
        vm.Profiles[0].Badges.Should().Contain("Used when a run names none").And.Contain("Built in");
        vm.Profiles[1].Badges.Should().Contain("Loosening waiting for approval");
        vm.SelectedProfile!.ProfileId.Should().Be("default", "the catalog's default profile is selected first");
        vm.HasPending.Should().BeFalse();

        vm.SelectedProfile = vm.Profiles.Single(static p => p.ProfileId == "broker-a");

        vm.HasPending.Should().BeTrue();
        vm.PendingHeadline.Should().Be("Version 3 is waiting for approval");
        vm.PendingDetail.Should().Contain("Proposed by maker on 2026-12-01 09:30 UTC, from version 2: Broker rounds to the cent.");
        vm.PendingDetail.Should().Contain("Runs keep using version 2");
        vm.PendingChanges.Should().HaveCount(3);
        vm.PendingChanges[0].Should().Be(new StatementTolerancePendingChangeRow(
            "Cash", "cash-1", "Amount", "0.01", "0.05", "Looser"));
        vm.PendingChanges[1].Should().Be(new StatementTolerancePendingChangeRow(
            "Matching", "Whole profile", "Absorbed variance limit", "100 base currency per run", "No limit", "Looser"));
        vm.PendingChanges[2].Should().Be(new StatementTolerancePendingChangeRow(
            "Position", "pos-2", "Whole rule", "Not in this profile", "Added (another way for rows to match)", "Added"));

        vm.History.Should().HaveCount(2);
        vm.History[0].Approval.Should().Be(
            "Approved by checker on 2026-12-01 09:30 UTC, effective for statement periods ending on or after 2026-11-30.");
        vm.History[1].Approval.Should().Be("No second approval needed");
        vm.CurrentVersionText.Should().StartWith("Version 2 (Edited): changed 2026-12-01 09:30 UTC by maker.")
            .And.EndWith("effective for statement periods ending on or after 2026-11-30.");
    }

    [Fact]
    public void DescribePending_StatesTheDefaultDateAndEveryVersionAnEarlierDateWouldReplace()
    {
        StatementToleranceChangeDto Change(decimal before) => new("Cash", "cash-1", "absoluteCashTolerance", "base currency", before, 60m, "Looser");
        var pending = Catalog().Profiles[1].Pending! with
        {
            BaseVersion = 3,
            Changes = [Change(50m)],
            InForceVersion = 2,
            ChangesFromInForce = [Change(5m)],
            DefaultEffectiveFrom = new DateOnly(2027, 3, 1),
            InForcePeriods =
            [
                new(1, null, [Change(1m)]),
                new(2, new DateOnly(2026, 12, 1), [Change(5m)]),
                new(3, new DateOnly(2027, 3, 1), [Change(50m)])
            ]
        };

        var text = StatementToleranceProfilesViewModel.DescribePending(pending, currentVersion: 3);

        text.Should().Contain("Runs keep using the version already in force for their period");
        text.Should().Contain("it applies to statement periods ending on or after 2027-03-01; an earlier date must be confirmed");
        text.Should().Contain("Version 2 is in force today").And.Contain("Cash cash-1 Amount: 5 → 60");
        text.Should().Contain("Version 1 is in force for periods ending before 2026-12-01").And.Contain("Cash cash-1 Amount: 1 → 60");
    }

    [Fact]
    public async Task Refresh_RendersNullSettingsAsTheirDefaultsAndFormatsEachCategory()
    {
        var vm = new StatementToleranceProfilesViewModel(new FakeClient(ApiResponse<StatementToleranceProfileCatalogDto>.Ok(Catalog())));

        await vm.RefreshAsync();

        vm.SelectedProfile!.ProfileId.Should().Be("default");
        vm.CandidateWindowText.Should().Be("2 business days (default)");
        vm.AbsorbedLimitText.Should().Be("No limit");
        vm.CurrentRules.Select(static r => r.Category).Should().Equal("Cash", "Position", "Transaction");
        vm.CurrentRules[0].Thresholds.Should().Be("Amount ±0.01 run currency or 5 bps of the expected amount (the larger applies); settlement window 1d");
        vm.CurrentRules[1].Thresholds.Should().Be("Quantity ±0 units; market value ±1 run currency; price ±0.0001 per unit");
        vm.CurrentRules[2].Thresholds.Should().Be("Amount ±0.01 run currency; settlement window 2h; price ±0.0001 per unit");
        vm.HasCompatibilityNotes.Should().BeTrue();
        vm.CompatibilityNotes.Should().ContainSingle().Which.Should().Contain("legacy");

        vm.SelectedProfile = vm.Profiles.Single(static p => p.ProfileId == "broker-a");
        vm.CandidateWindowText.Should().Be("3 business days");
        vm.AbsorbedLimitText.Should().Be("100 base currency per run");
    }

    [Theory]
    [InlineData(500, false, "the catalog could not be loaded")]
    [InlineData(0, true, "the catalog could not be loaded")]
    [InlineData(403, false, "you do not have a permission")]
    [InlineData(503, false, "no tolerance profile store")]
    public async Task Refresh_ReadFailure_ShowsUnavailableAndNoFabricatedProfile(int statusCode, bool connectionError, string expected)
    {
        var client = new FakeClient(ApiResponse<StatementToleranceProfileCatalogDto>.Ok(Catalog()));
        var vm = new StatementToleranceProfilesViewModel(client);
        await vm.RefreshAsync();
        vm.Profiles.Should().NotBeEmpty();

        client.Response = ApiResponse<StatementToleranceProfileCatalogDto>.Fail("boom", statusCode, connectionError);
        await vm.RefreshAsync();

        vm.IsUnavailable.Should().BeTrue();
        vm.HasCatalog.Should().BeFalse();
        vm.StatusText.Should().StartWith("Tolerance profiles are unavailable").And.Contain(expected);
        vm.Profiles.Should().BeEmpty();
        vm.SelectedProfile.Should().BeNull();
        vm.HasSelection.Should().BeFalse();
        vm.CurrentRules.Should().BeEmpty();
        vm.History.Should().BeEmpty();
        vm.PendingChanges.Should().BeEmpty();
        vm.CompatibilityNotes.Should().BeEmpty();
        vm.CandidateWindowText.Should().BeEmpty("no default thresholds are shown in place of a failed read");
    }

    [Fact]
    public async Task Refresh_ClientThrows_ShowsUnavailable()
    {
        var vm = new StatementToleranceProfilesViewModel(new FakeClient(null) { Throw = true });

        await vm.RefreshAsync();

        vm.IsUnavailable.Should().BeTrue();
        vm.Profiles.Should().BeEmpty();
        vm.IsLoading.Should().BeFalse();
    }

    [Theory]
    [InlineData(0.00347222, "5m")]
    [InlineData(0.08333333, "2h")]
    [InlineData(1, "1d")]
    [InlineData(1.5, "1.5d")]
    [InlineData(0, "0d")]
    public void SettlementWindow_UsesTheShortestExactUnitLikeTheBrowser(double days, string expected)
        => StatementToleranceProfilesViewModel.SettlementWindow((decimal)days).Should().Be(expected);

    private static StatementToleranceProfileCatalogDto Catalog()
    {
        var defaultRules = new StatementToleranceRulesDto(
            [new StatementCashToleranceRuleDto("cash-default", 0.01m, 5m, 1m)],
            [new StatementPositionToleranceRuleDto("pos-default", 0m, 1m, 0.0001m)],
            [new StatementTransactionToleranceRuleDto("txn-default", 0.01m, 2m / 24m, 0.0001m)]);
        var defaultVersion = new StatementToleranceProfileVersionDto(1, defaultRules, "system", ChangedAt, "Built-in thresholds.", StatementToleranceProfileOrigins.BuiltIn);

        var brokerRules = new StatementToleranceRulesDto(
            [new StatementCashToleranceRuleDto("cash-1", 0.01m, null, 1m)],
            [],
            [])
        {
            CandidateDateWindowDays = 3,
            AbsorbedVarianceCap = 100m
        };
        var brokerV1 = new StatementToleranceProfileVersionDto(1, brokerRules, "maker", ChangedAt, "First version.", StatementToleranceProfileOrigins.Edited);
        var brokerV2 = new StatementToleranceProfileVersionDto(2, brokerRules, "maker", ChangedAt, "Wider window.", StatementToleranceProfileOrigins.Edited)
        {
            ApprovedBy = "checker",
            ApprovedAtUtc = ChangedAt,
            EffectiveFrom = new DateOnly(2026, 11, 30)
        };
        var pending = new StatementTolerancePendingRevisionDto(
            3,
            2,
            brokerRules with { AbsorbedVarianceCap = null },
            "maker",
            ChangedAt,
            "Broker rounds to the cent.",
            [
                new StatementToleranceChangeDto("Cash", "cash-1", "absoluteCashTolerance", "base currency", 0.01m, 0.05m, "Looser"),
                new StatementToleranceChangeDto("Matching", "profile", "absorbedVarianceCap", "base currency", 100m, null, "Looser"),
                new StatementToleranceChangeDto("Position", "pos-2", "rule", string.Empty, null, null, "Added")
            ]);

        return new StatementToleranceProfileCatalogDto(
            2,
            "default",
            [
                new StatementToleranceProfileDto("default", true, defaultVersion, [defaultVersion]),
                new StatementToleranceProfileDto("broker-a", false, brokerV2, [brokerV2, brokerV1]) { Pending = pending }
            ],
            ["Kept the legacy settlement window from tolerance-profiles.json."]);
    }

    private sealed class FakeClient(ApiResponse<StatementToleranceProfileCatalogDto>? response) : IStatementToleranceProfilesApiClient
    {
        public ApiResponse<StatementToleranceProfileCatalogDto>? Response { get; set; } = response;

        public bool Throw { get; init; }

        public Task<ApiResponse<StatementToleranceProfileCatalogDto>> GetCatalogAsync(CancellationToken ct = default)
            => Throw
                ? throw new System.Net.Http.HttpRequestException("unreachable")
                : Task.FromResult(Response!);
    }
}
