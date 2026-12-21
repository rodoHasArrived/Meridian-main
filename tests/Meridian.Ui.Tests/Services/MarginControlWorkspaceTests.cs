using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Margin;
using NSubstitute;

namespace Meridian.Ui.Tests.Services;

public sealed class MarginControlWorkspaceTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LoadAsync_ShowsProviderFiguresExactly_AndKeepsUnreportedFiguresDistinctFromZero()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        var reported = Account("U-READY", Ready()) with
        {
            Currency = "kwd",
            Equity = 200.001m,
            ProviderMaintenanceMargin = 0m,
            ProviderExcessLiquidity = 12_345.6789m,
            MaintenanceVariance = -0.5m
        };
        var unreported = Account("U-GAPS", Blocked(MarginCertificationReadinessCodes.IntradayProvisional, "Intraday snapshots are provisional.")) with
        {
            SnapshotPhase = "IntradayProvisional",
            CertificationState = "ProvisionalIntraday",
            ProviderInitialMargin = null,
            ProviderMaintenanceMargin = null,
            ProviderExcessLiquidity = null,
            ShadowMaintenanceMargin = null,
            MaintenanceVariance = null,
            ActivityComplete = null
        };
        client.GetCenterAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<MarginControlCenterDto>.Ok(Center(reported, unreported) with
        {
            PrimeSummaries =
            [
                new MarginControlPrimeSummaryDto("ib-flex", 1, 200.001m, null, 12_345.6789m, 0, "KWD"),
                new MarginControlPrimeSummaryDto("ib-flex", 1, null, null, null, 0, null)
            ]
        }));
        var workspace = new MarginControlWorkspace(client);

        await workspace.LoadAsync();

        workspace.State.Should().Be(MarginControlLoadState.Ready);
        var ready = workspace.Accounts.Single(row => row.AccountId == "U-READY");
        ready.EquityText.Should().Be("KWD 200.001", "a three-decimal currency keeps its third place");
        ready.ProviderMaintenanceText.Should().Be("KWD 0.00", "a reported zero is a zero");
        ready.ProviderExcessText.Should().Be("KWD 12,345.6789");
        ready.MaintenanceVarianceText.Should().Be("KWD -0.50");

        var gaps = workspace.Accounts.Single(row => row.AccountId == "U-GAPS");
        gaps.ProviderInitialText.Should().Be(MarginControlWorkspace.NotReported);
        gaps.ProviderMaintenanceText.Should().Be(MarginControlWorkspace.NotReported);
        gaps.ProviderExcessText.Should().Be(MarginControlWorkspace.NotReported);
        gaps.ShadowMaintenanceText.Should().Be(MarginControlWorkspace.NotReported);
        gaps.MaintenanceVarianceText.Should().Be(MarginControlWorkspace.NotComparable,
            "without both maintenance figures there is no difference to report, not a zero one");
        gaps.ActivityCompleteText.Should().Be(MarginControlWorkspace.NotReported);

        workspace.Primes[0].ProviderMaintenanceText.Should().Be("Not fully reported");
        workspace.Primes[0].ProviderExcessText.Should().Be("KWD 12,345.6789");
        workspace.Primes[1].CurrencyText.Should().Be("Unrecognised currency (not totalled)");
        workspace.Primes[1].TotalEquityText.Should().Be(MarginControlWorkspace.NotComparable);
        workspace.StatusMessage.Should().Contain("1 awaiting end-of-day certification, 1 ready to certify");
    }

    [Fact]
    public async Task LoadAsync_UsesTheServersReadiness_EvenWhenTheStateLooksCertifiable()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        // AwaitingOperatorCertification on its own would suggest a certify action; the server says no.
        var deficit = Account("U-DEFICIT", Blocked(
            MarginCertificationReadinessCodes.CriticalProviderCondition,
            "Critical provider margin conditions must be resolved before certification.",
            "Confirm the margin deficit with the provider.")) with
        { RiskLevel = "Critical" };
        client.GetCenterAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<MarginControlCenterDto>.Ok(Center(deficit)));
        var workspace = new MarginControlWorkspace(client);
        await workspace.LoadAsync();

        var row = workspace.Accounts.Single();
        row.CertificationState.Should().Be("AwaitingOperatorCertification");
        row.CanCertify.Should().BeFalse();
        row.ReadinessHeadline.Should().Be("Not ready to certify · critical provider condition");
        row.ReadinessNextStep.Should().Be("Confirm the margin deficit with the provider.");

        var attempt = await workspace.CertifyAsync(row.Key, "Reviewed.");

        attempt.Outcome.Should().Be(MarginCertificationOutcome.NotSent);
        attempt.Message.Should().Be("Critical provider margin conditions must be resolved before certification.");
        await client.DidNotReceive().CertifyAsync(Arg.Any<MarginCertificationRequestDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CertifyAsync_WithoutPublishedReadiness_DoesNotInferEligibilityFromState()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        client.GetCenterAsync(Arg.Any<CancellationToken>())
            .Returns(ApiResponse<MarginControlCenterDto>.Ok(Center(Account("U-OLD", readiness: null))));
        var workspace = new MarginControlWorkspace(client);
        await workspace.LoadAsync();

        workspace.Accounts.Single().ReadinessHeadline.Should().Be("Readiness not published");
        var attempt = await workspace.CertifyAsync(workspace.Accounts.Single().Key, "Reviewed.");

        attempt.Outcome.Should().Be(MarginCertificationOutcome.NotSent);
        await client.DidNotReceive().CertifyAsync(Arg.Any<MarginCertificationRequestDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CertifyAsync_RequiresANote_ThenSendsTheExactSnapshotIdentityAndReloads()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        var account = Account("U-READY", Ready());
        var certified = account with
        {
            CertificationState = "Certified",
            CertifiedBy = "fund-controller",
            CertifiedAtUtc = AsOf.AddHours(2),
            CertificationNote = "Reviewed the EOD statement.",
            CertificationReadiness = Blocked(MarginCertificationReadinessCodes.AlreadyCertified, "Already certified.")
        };
        client.GetCenterAsync(Arg.Any<CancellationToken>()).Returns(
            ApiResponse<MarginControlCenterDto>.Ok(Center(account)),
            ApiResponse<MarginControlCenterDto>.Ok(Center(certified)));
        client.CertifyAsync(Arg.Any<MarginCertificationRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<MarginCertificationResultDto>.Ok(new MarginCertificationResultDto(
                "ib-flex", "U-READY", AsOf, account.EvidencePath, "fund-controller", AsOf.AddHours(2), "Reviewed the EOD statement.", "Certified")));
        var workspace = new MarginControlWorkspace(client);
        await workspace.LoadAsync();
        var key = workspace.Accounts.Single().Key;

        var blank = await workspace.CertifyAsync(key, "   ");
        blank.Outcome.Should().Be(MarginCertificationOutcome.NotSent);
        await client.DidNotReceive().CertifyAsync(Arg.Any<MarginCertificationRequestDto>(), Arg.Any<CancellationToken>());

        var attempt = await workspace.CertifyAsync(key, "  Reviewed the EOD statement.  ");

        attempt.Outcome.Should().Be(MarginCertificationOutcome.Certified);
        attempt.Message.Should().Be("Certified ib-flex · U-READY as of 2026-12-15 21:00 UTC by fund-controller.");
        await client.Received(1).CertifyAsync(
            new MarginCertificationRequestDto("ib-flex", "U-READY", AsOf, account.EvidencePath, "Reviewed the EOD statement."),
            Arg.Any<CancellationToken>());
        var row = workspace.Accounts.Single();
        row.ReadinessHeadline.Should().Be("Certified");
        row.CanCertify.Should().BeFalse();
        row.CertificationSummary.Should().Be("Certified by fund-controller at 2026-12-15 23:00 UTC · Reviewed the EOD statement.");
    }

    [Fact]
    public async Task CertifyAsync_ServerRefusal_ShowsTheServersSentence_AndReloadsTheCurrentDecision()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        var stale = Account("U-READY", Blocked(MarginCertificationReadinessCodes.StaleEvidence, "The margin snapshot is stale."));
        client.GetCenterAsync(Arg.Any<CancellationToken>()).Returns(
            ApiResponse<MarginControlCenterDto>.Ok(Center(Account("U-READY", Ready()))),
            ApiResponse<MarginControlCenterDto>.Ok(Center(stale)));
        client.CertifyAsync(Arg.Any<MarginCertificationRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<MarginCertificationResultDto>.Fail(
                """{"error":"The margin snapshot changed; refresh before certifying it."}""", 409));
        var workspace = new MarginControlWorkspace(client);
        await workspace.LoadAsync();

        var attempt = await workspace.CertifyAsync(workspace.Accounts.Single().Key, "Reviewed.");

        attempt.Outcome.Should().Be(MarginCertificationOutcome.Refused);
        attempt.Message.Should().Be(
            "The server refused the certification: The margin snapshot changed; refresh before certifying it. The margin evidence was reloaded.");
        workspace.Accounts.Single().ReadinessCode.Should().Be(MarginCertificationReadinessCodes.StaleEvidence);
        await client.Received(2).GetCenterAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CertifyAsync_RejectedNoteAndLostResponse_AreReportedWithoutClaimingAnOutcome()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        client.GetCenterAsync(Arg.Any<CancellationToken>())
            .Returns(ApiResponse<MarginControlCenterDto>.Ok(Center(Account("U-READY", Ready()))));
        client.CertifyAsync(Arg.Any<MarginCertificationRequestDto>(), Arg.Any<CancellationToken>()).Returns(
            ApiResponse<MarginCertificationResultDto>.Fail(
                """{"title":"One or more validation errors occurred.","errors":{"note":["A certification note is required."]}}""", 400),
            ApiResponse<MarginCertificationResultDto>.Fail("Connection failed: reset", isConnectionError: true));
        var workspace = new MarginControlWorkspace(client);
        await workspace.LoadAsync();
        var key = workspace.Accounts.Single().Key;

        var rejected = await workspace.CertifyAsync(key, "x");
        rejected.Outcome.Should().Be(MarginCertificationOutcome.NoteRejected);
        rejected.Message.Should().Be("The server rejected the note: A certification note is required.");

        var lost = await workspace.CertifyAsync(key, "Reviewed.");
        lost.Outcome.Should().Be(MarginCertificationOutcome.Failed);
        lost.Message.Should().Contain("not received").And.Contain("Check the account's certification state after reload");
        await client.Received(2).GetCenterAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(403, false, MarginControlLoadState.PermissionDenied)]
    [InlineData(501, false, MarginControlLoadState.Unavailable)]
    [InlineData(0, true, MarginControlLoadState.Unavailable)]
    public async Task LoadAsync_Failure_ClearsPreviousRowsAndStatesWhy(int status, bool connection, MarginControlLoadState expected)
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        client.GetCenterAsync(Arg.Any<CancellationToken>()).Returns(
            ApiResponse<MarginControlCenterDto>.Ok(Center(Account("U-READY", Ready()))),
            ApiResponse<MarginControlCenterDto>.Fail("failed", status, connection));
        var workspace = new MarginControlWorkspace(client);
        await workspace.LoadAsync();
        workspace.Accounts.Should().ContainSingle();

        await workspace.LoadAsync();

        workspace.State.Should().Be(expected);
        workspace.Accounts.Should().BeEmpty("a failed reload must not leave the previous snapshot looking current");
        workspace.Alerts.Should().BeEmpty();
        workspace.StatusMessage.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task LoadAsync_NoVisibleEvidence_IsEmptyWithTheServersNextAction()
    {
        var client = Substitute.For<IWorkstationMarginControlApiClient>();
        client.GetCenterAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<MarginControlCenterDto>.Ok(Center() with
        {
            NextAction = "Import or schedule an Alpaca or IB Flex statement containing account and position sections."
        }));
        var workspace = new MarginControlWorkspace(client);

        await workspace.LoadAsync();

        workspace.State.Should().Be(MarginControlLoadState.Empty);
        workspace.StatusMessage.Should().Contain("Import or schedule an Alpaca or IB Flex statement");
    }

    private static MarginCertificationReadinessDto Ready()
        => new(true, MarginCertificationReadinessCodes.Ready, "Meets every prerequisite.", "Certify with a note.");

    private static MarginCertificationReadinessDto Blocked(string code, string reason, string nextStep = "Fetch new evidence.")
        => new(false, code, reason, nextStep);

    private static MarginControlAccountDto Account(string accountId, MarginCertificationReadinessDto? readiness)
        => new(
            ProviderId: "ib-flex",
            AccountId: accountId,
            AsOf: AsOf,
            SnapshotPhase: "EndOfDay",
            CertificationState: "AwaitingOperatorCertification",
            Currency: "USD",
            MarginRegime: "RegulationT",
            Cash: 35_000m,
            Equity: 50_000m,
            BuyingPower: 70_000m,
            ProviderInitialMargin: 3_750m,
            ProviderMaintenanceMargin: 2_500m,
            ProviderExcessLiquidity: 20_000m,
            ShadowModelName: "Reg T diagnostic",
            ShadowInitialMargin: 5_000m,
            ShadowMaintenanceMargin: 2_500m,
            ShadowExcessLiquidity: 47_500m,
            MaintenanceVariance: 0m,
            RiskLevel: "Normal",
            ActivityComplete: true,
            Restrictions: [],
            PositionContributions: [new MarginPositionContributionDto("MSFT", 25m, 10_000m, 5_000m, 2_500m)],
            EvidencePath: $"reconciliation/statement-connector-imports/{accountId}/canonical-evidence.json",
            CertificationReadiness: readiness);

    private static MarginControlCenterDto Center(params MarginControlAccountDto[] accounts)
        => new(
            GeneratedAtUtc: AsOf.AddHours(1),
            Accounts: accounts,
            PrimeSummaries: [],
            Alerts: [],
            ProviderCount: accounts.Length == 0 ? 0 : 1,
            AccountCount: accounts.Length,
            ProvisionalAccountCount: 0,
            EndOfDayCertificationCandidateCount: accounts.Count(a => a.CertificationState == "AwaitingOperatorCertification"),
            AuthorityNote: "Provider-reported margin is authoritative.",
            NextAction: "Review variance.",
            CertificationReadyAccountCount: accounts.Count(a => a.CertificationReadiness?.CanCertify == true));
}
