using Meridian.Contracts.Ledger;
using Meridian.Wpf.ViewModels.Accounting;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class AccountingChartAccountViewModelTests
{
    private static readonly Guid Book = Guid.Parse("298a6d82-7c26-44ce-a991-6dab44b66af2");

    private readonly IAccountingConfigurationService _api = Substitute.For<IAccountingConfigurationService>();
    private readonly List<AccountingConfigurationWorkspaceDto> _applied = [];
    private string _fund = "fund-a";
    private string _actor = "operator-a";

    private AccountingChartAccountViewModel Editor()
    {
        var editor = new AccountingChartAccountViewModel(
            _api, () => _fund, () => _actor,
            (saved, _) => { _applied.Add(saved); return Task.CompletedTask; }, _ => { });
        editor.SetWorkspace(Workspace(), Book);
        return editor;
    }

    private AccountingConfigurationWorkspaceDto Workspace() =>
        new(_fund, Book, AccountingConfigurationStatusDto.Draft, "v1", DateTimeOffset.UnixEpoch,
            [], [new ChartOfAccountsNodeDto("assets-cash-operating", "Assets:Cash:Operating", "Cash", "Asset")
            { AccountCode = "1001" }], [], [], [], [], TenantId: "tenant", CompanyId: "company");

    [Fact]
    public async Task RetainedCodeAndEvidenceSurviveTheCommandAndOnlyOneSaveRuns()
    {
        var editor = Editor();
        editor.IsChartAccountCodeReadOnly.Should().BeTrue();
        editor.ChartAccountCode = "9999";
        editor.ChartAccountEvidenceText = "  ";
        editor.SaveChartAccountCommand.CanExecute(null).Should().BeFalse();
        editor.ChartAccountEvidenceText = " receipt-a, receipt-b\nRECEIPT-A ";
        var pending = new TaskCompletionSource<AccountingConfigurationWorkspaceDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.UpsertChartNodeAsync(Arg.Any<UpsertChartOfAccountsNodeRequest>(), Arg.Any<CancellationToken>())
            .Returns(pending.Task);
        var first = editor.SaveChartAccountCommand.ExecuteAsync(null);
        editor.CanSaveChartAccount.Should().BeFalse();
        await editor.SaveChartAccountAsync();
        pending.SetResult(Workspace());
        await first;

        _applied.Should().ContainSingle();
        await _api.Received(1).UpsertChartNodeAsync(Arg.Is<UpsertChartOfAccountsNodeRequest>(request =>
            request.Actor == "operator-a" && request.FundProfileId == "fund-a" && request.LedgerBookId == Book &&
            request.Node.AccountCode == "1001" && request.EvidenceLinks!.SequenceEqual(new[] { "receipt-a", "receipt-b" })),
            Arg.Any<CancellationToken>());
        editor.ChartAccountSetupStatusText.Should().Contain("saved through shared");
        editor.CanSaveChartAccount.Should().BeTrue();
    }

    [Theory]
    [InlineData("fund")]
    [InlineData("book")]
    [InlineData("operator")]
    [InlineData("company")]
    [InlineData("cancel")]
    [InlineData("refresh")]
    public async Task LateSaveCannotReplaceTheActiveDraft(string change)
    {
        var editor = Editor();
        var result = Workspace();
        var pending = new TaskCompletionSource<AccountingConfigurationWorkspaceDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.UpsertChartNodeAsync(Arg.Any<UpsertChartOfAccountsNodeRequest>(), Arg.Any<CancellationToken>()).Returns(pending.Task);
        var save = editor.SaveChartAccountCommand.ExecuteAsync(null);
        switch (change)
        {
            case "fund":
                _fund = "fund-b";
                editor.SetWorkspace(Workspace(), Book);
                editor.ChartAccountEvidenceText.Should().BeEmpty();
                break;
            case "book":
                result = result with { LedgerBookId = Guid.NewGuid() };
                break;
            case "company":
                result = result with { CompanyId = "foreign" };
                break;
            case "operator":
                _actor = "operator-b";
                break;
            case "cancel":
                editor.SaveChartAccountCommand.Cancel();
                break;
            case "refresh":
                editor.Suspend();
                editor.SetWorkspace(Workspace(), Book);
                break;
        }

        editor.ChartAccountName = "New draft";
        pending.SetResult(result);
        await save;
        _applied.Should().BeEmpty();
        editor.ChartAccountName.Should().Be("New draft");
        editor.ChartAccountSetupStatusText.Should().NotContain("saved through shared");
    }

    [Fact]
    public async Task EditingDuringSavePreservesTheNewDraft()
    {
        var editor = Editor();
        var pending = new TaskCompletionSource<AccountingConfigurationWorkspaceDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.UpsertChartNodeAsync(Arg.Any<UpsertChartOfAccountsNodeRequest>(), Arg.Any<CancellationToken>()).Returns(pending.Task);
        var save = editor.SaveChartAccountCommand.ExecuteAsync(null);
        editor.ChartAccountName = "Next account";
        pending.SetResult(Workspace());
        await save;
        _applied.Should().ContainSingle();
        editor.ChartAccountName.Should().Be("Next account");
    }

    [Fact]
    public async Task DenialKeepsTheDraftAndDoesNotLeakServiceDetails()
    {
        var editor = Editor();
        _api.UpsertChartNodeAsync(Arg.Any<UpsertChartOfAccountsNodeRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AccountingConfigurationWorkspaceDto>(new UnauthorizedAccessException("private detail")));

        await editor.SaveChartAccountCommand.ExecuteAsync(null);
        _applied.Should().BeEmpty();
        editor.ChartAccountNodeId.Should().Be("assets-cash-operating");
        editor.ChartAccountSetupStatusText.Should().Contain("permissions").And.NotContain("private detail");
    }
}
