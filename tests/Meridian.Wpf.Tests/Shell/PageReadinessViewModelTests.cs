using System.Net.Http;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Services;
using Meridian.Wpf.Shell.ViewModels;

namespace Meridian.Wpf.Tests.Shell;

public sealed class PageReadinessViewModelTests
{
    [Theory]
    [InlineData("AccountingShell", "/accounting")]
    [InlineData("PortfolioShell", "/portfolio")]
    [InlineData("AccountPortfolio", "/portfolio/AccountPortfolio")]
    [InlineData("SecurityMaster", "/accounting/security-master")]
    [InlineData("DirectLending", "/portfolio/loan-book")]
    [InlineData("SymbolMapping", "/accounting/security-master")]
    [InlineData("NotARegisteredPage", null)]
    [InlineData(null, null)]
    public void ResolvePagePath_NamesTheWorkstationPageTheHostKnows(string? pageTag, string? expected) =>
        PageReadinessViewModel.ResolvePagePath(pageTag).Should().Be(expected);

    [Fact]
    public async Task RefreshAsync_ShowsTheHostHeadlineAndSteps_OnlyWhenAttentionIsNeeded()
    {
        var client = new StubClient(page => Task.FromResult<SetupPageReadinessDto?>(Answer(page, needsAttention: page == "/accounting")));
        var viewModel = new PageReadinessViewModel(client);

        await viewModel.RefreshAsync("AccountingShell");
        viewModel.IsVisible.Should().BeTrue();
        viewModel.Headline.Should().Be("Investment accounting: not configured on this host");
        viewModel.Detail.Should().Be("No ledger store. Set MERIDIAN_DATABASE_URL.");

        await viewModel.RefreshAsync("TradingShell");
        viewModel.IsVisible.Should().BeFalse();
        viewModel.Headline.Should().BeEmpty();
    }

    [Fact]
    public async Task RefreshAsync_FailedRead_ShowsNothing()
    {
        var viewModel = new PageReadinessViewModel(new StubClient(_ => throw new HttpRequestException("offline")));

        await viewModel.RefreshAsync("AccountingShell");

        viewModel.IsVisible.Should().BeFalse();
    }

    [Fact]
    public async Task RefreshAsync_LateAnswerForAnEarlierPage_IsDropped()
    {
        var late = new TaskCompletionSource<SetupPageReadinessDto?>();
        var viewModel = new PageReadinessViewModel(new StubClient(page => page == "/accounting"
            ? late.Task
            : Task.FromResult<SetupPageReadinessDto?>(Answer(page, needsAttention: false))));

        var first = viewModel.RefreshAsync("AccountingShell");
        await viewModel.RefreshAsync("TradingShell");
        late.SetResult(Answer("/accounting", needsAttention: true));
        await first;

        viewModel.IsVisible.Should().BeFalse("the accounting answer must not appear above Trading");
    }

    private static SetupPageReadinessDto Answer(string page, bool needsAttention) => new(
        DateTimeOffset.UnixEpoch,
        "host",
        page,
        [
            new SetupPageCapabilityDto(
                "investment-accounting",
                "Investment accounting",
                SetupCapabilityStatus.NotConfigured,
                "Investment accounting: not configured on this host",
                "Needs: Ledger database connection (not configured)",
                needsAttention,
                [
                    new SetupPlanStepDto(1, "persistence-ledger", "Ledger database connection", SetupPrerequisiteStatus.NotConfigured,
                        "No ledger store.",
                        new SetupRemediationDto("Set MERIDIAN_DATABASE_URL.", null, null, [], true, null), [], false)
                ])
        ]);

    private sealed class StubClient(Func<string, Task<SetupPageReadinessDto?>> answer) : IWorkstationPageReadinessApiClient
    {
        public Task<SetupPageReadinessDto?> GetAsync(string page, CancellationToken ct = default) => answer(page);
    }
}
