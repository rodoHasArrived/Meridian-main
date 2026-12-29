using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Application.Integrations;

namespace Meridian.Tests.Ui;

public sealed class FinancialSyncMonitorServiceTests
{
    private static FinancialRunDetail Detail(FinancialSyncStatus status, FinancialVerification verification = FinancialVerification.Unavailable)
    {
        var run = new FinancialSyncRun(Guid.NewGuid(), "item", "connection", "sandbox", "transactions",
            status, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, true,
            status == FinancialSyncStatus.Completed ? Guid.NewGuid() : null, null, new(), verification, 2);
        return new(run, [], [], [new(Guid.NewGuid(), 1, null, "unknown-removal", true),
            new(Guid.NewGuid(), 2, null, "unsupported-currency", true)], [], [], []);
    }

    [Fact]
    public void CurrentBalanceWarningsTakePriorityOverAPreviouslyVerifiedRun()
    {
        var detail = Detail(FinancialSyncStatus.Completed, FinancialVerification.Verified);
        var assessment = new FinancialBalanceAssessment(Guid.NewGuid(), null, DateTimeOffset.UtcNow, 2,
            Guid.NewGuid(), 1, 2, 1, "digest", FinancialBalanceReason.Compared,
            new(Guid.NewGuid(), "USD", new(2026, 1, 1), new(2026, 1, 31), 100, 5, 0, 104, 105, -1,
                FinancialVerification.Variance, Guid.NewGuid(), Guid.NewGuid()));
        var view = FinancialSyncMonitorService.Describe(detail with { BalanceAssessments = [assessment] }, false, false);
        view.Guidance.Should().Contain("difference").And.NotContain("verified");
        view.Detail.Run.Verification.Should().Be(FinancialVerification.Verified);
        FinancialSyncMonitorService.Describe(detail with { BalanceRefreshPending = true }, false, false)
            .Guidance.Should().Contain("Refresh shortly");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ObserversAndBusyConnections_CannotMutateEvidence(bool manage, bool busy)
    {
        foreach (var status in Enum.GetValues<FinancialSyncStatus>())
        {
            var view = FinancialSyncMonitorService.Describe(Detail(status), manage, busy);
            view.CanRetry.Should().BeFalse();
            view.CanRefetch.Should().BeFalse();
            view.CanRevalidate.Should().BeFalse();
            view.CanReview.Should().BeFalse();
            view.ExcludableIssueIds.Should().BeEmpty();
        }
    }

    [Fact]
    public void DeliveryRecoveryIsIndependentOfProviderRetryAndNeverOverridesBadEvidence()
    {
        var failure = new FinancialDeliveryFailure(Guid.NewGuid(), "USD", 2, "delivery-interrupted", 5);
        var detail = Detail(FinancialSyncStatus.Completed) with { FailedDeliveries = [failure] };
        var manager = FinancialSyncMonitorService.Describe(detail, true, false, false);
        manager.RetryableDelivery.Should().Be(failure);
        manager.CanRetry.Should().BeFalse();
        FinancialSyncMonitorService.Describe(detail, false, false).CanRetryDelivery.Should().BeFalse();
        FinancialSyncMonitorService.Describe(detail, true, true).CanRetryDelivery.Should().BeFalse();
        FinancialSyncMonitorService.Describe(detail with { FailedDeliveries = [failure with { Code = "invalid-evidence" }] },
            true, false).CanRetryDelivery.Should().BeFalse();
    }

    [Fact]
    public void Manager_SeesOnlyApplicableRecoveryActionsAndNoWaiverForCash()
    {
        var detail = Detail(FinancialSyncStatus.NeedsReview);
        var review = FinancialSyncMonitorService.Describe(detail, true, false);
        review.CanRetry.Should().BeFalse();
        review.CanRevalidate.Should().BeTrue();
        review.CanRefetch.Should().BeTrue();
        review.ExcludableIssueIds.Should().Equal(detail.Exceptions.First().IssueId);
        var failed = FinancialSyncMonitorService.Describe(Detail(FinancialSyncStatus.Retryable), true, false);
        failed.CanRetry.Should().BeTrue();
        failed.CanReview.Should().BeFalse();
        failed.CanRevalidate.Should().BeFalse();
        var signIn = Detail(FinancialSyncStatus.Blocked);
        FinancialSyncMonitorService.Describe(signIn with { Run = signIn.Run with { FailureCode = "consent-required" } }, true, false)
            .Guidance.Should().Contain("Sign in to bank again").And.NotContain("provider setup");

        var published = FinancialSyncMonitorService.Describe(Detail(FinancialSyncStatus.Completed, FinancialVerification.Variance), true, false);
        published.CanRetry.Should().BeFalse();
        published.Guidance.Should().Contain("difference");
        published.ExcludableIssueIds.Should().BeEmpty();
    }

    [Fact]
    public void SafeView_TransportsExactDecimalAmountsWithoutProviderPayloadOrContinuation()
    {
        const decimal value = 99999999999999.99999999m;
        var account = Guid.NewGuid();
        var detail = Detail(FinancialSyncStatus.Completed) with
        {
            Controls = [new(account, "USD", null, null, null, value, 0m, null, null, null, FinancialVerification.Unavailable)],
            Revisions = [new(account, 1, FinancialOperation.Added, null, new(2026, 1, 7), "USD", -value)]
        };
        var json = JsonSerializer.Serialize(FinancialSyncMonitorService.Describe(detail, false, false), JsonSerializerOptions.Web);
        json.Should().Contain("\"inflows\":\"99999999999999.99999999\"").And.Contain("\"cashMovement\":\"-99999999999999.99999999\"");
        json.Should().NotContainEquivalentOf("cursor").And.NotContainEquivalentOf("accessToken").And.NotContainEquivalentOf("providerAmount");
        JsonSerializer.Deserialize<FinancialRunDetail>(JsonSerializer.Serialize(detail))!.Controls.Single().Inflows.Should().Be(value);
    }
}
