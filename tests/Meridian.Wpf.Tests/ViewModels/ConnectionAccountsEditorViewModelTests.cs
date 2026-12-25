#if WINDOWS
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels.Settings;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class ConnectionAccountsEditorViewModelTests
{
    private static ProviderConnectionDto Connection(string id = "ib", ProviderConnectionAccountDto[]? accounts = null) => new(
        id, "ibkr", id, "Brokerage", "ReadOnly", true, null, null, "DU-1", null, [], null, false, "tenant-a", "paper")
    { Accounts = accounts };

    [Fact]
    public async Task AddingAnAccount_SavesTheListAndSendsWhatItReplaced()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        SetProviderConnectionAccountsRequest? sent = null;
        client.SetAccountsAsync("ib", Arg.Do<SetProviderConnectionAccountsRequest>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderConnectionDto>.Ok(Connection(accounts: [new("DU-1"), new("DU-2", "Fund B")])));
        var editor = new ConnectionAccountsEditorViewModel(client);
        editor.Show(Connection());

        editor.SaveCommand.CanExecute(null).Should().BeFalse("nothing changed");
        editor.RemoveCommand.CanExecute(editor.Accounts[0]).Should().BeFalse("the own account holds the credentials");
        editor.NewAccountId = " DU-2 ";
        editor.AddCommand.Execute(null);
        editor.Accounts[1].DisplayName = " Fund B ";
        await editor.SaveCommand.ExecuteAsync(null);

        sent!.Accounts.Should().Equal(new ProviderConnectionAccountDto("DU-1"), new ProviderConnectionAccountDto("DU-2", "Fund B"));
        sent.ExpectedAccounts.Should().Equal(new ProviderConnectionAccountDto("DU-1"));
        editor.StatusText.Should().StartWith("Saved. 2 of 2");
        editor.SaveCommand.CanExecute(null).Should().BeFalse();

        // The picker still holds the row it loaded before the save.
        editor.Show(null);
        editor.Show(Connection());
        editor.Accounts.Should().HaveCount(2);
    }

    [Fact]
    public async Task RefusedSave_KeepsTheEditAndSaysToReload()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.SetAccountsAsync(Arg.Any<string>(), Arg.Any<SetProviderConnectionAccountsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderConnectionDto>.Fail("Conflict", 409));
        var editor = new ConnectionAccountsEditorViewModel(client);
        editor.Show(Connection(accounts: [new("DU-1"), new("DU-2")]));

        editor.Accounts[1].Enabled = false;
        await editor.SaveCommand.ExecuteAsync(null);

        editor.StatusText.Should().Contain("Load owned connections again");
        editor.Accounts[1].Enabled.Should().BeFalse();
        editor.SaveCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void EveryAccountOff_CannotBeSaved()
    {
        var editor = new ConnectionAccountsEditorViewModel(Substitute.For<IWorkstationProviderOwnershipApiClient>());
        editor.Show(Connection());

        editor.Accounts[0].Enabled = false;

        editor.SaveCommand.CanExecute(null).Should().BeFalse();
    }
}
#endif
