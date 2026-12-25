#if WINDOWS
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels.Settings;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class ProviderOwnershipAdministrationViewModelTests
{
    private static ProviderConnectionDto Connection(string id, string family = "alpaca", string? account = "acct") => new(
        id, family, id, "Broker", "ReadOnly", true, null, null, account, null, [], null, false, "tenant-a", "paper");

    private static ProviderCredentialStoreStatus Status(string? generation) => new(
        "alpaca", "Alpaca", ProviderCredentialStateDto.Configured, ProviderCredentialSourceDto.LocalEncryptedStore,
        ProviderVerificationStateDto.NotVerified, null, null, null, null, null, null, null, "paper", null, [], ["KeyId"],
        generation is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["credentialGeneration"] = generation });

    private static ProviderCredentialMigrationReceipt Receipt(string migrationId, bool rolledBack) => new(
        migrationId, "alpaca", new ProviderCredentialScope("tenant-a", "paper-a", "acct", "paper"), "gen-1", "operator-a",
        new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero), rolledBack, rolledBack ? "operator-a" : null);

    [Fact]
    public async Task LoadConnections_KeepsOnlyCompleteUniqueOwnedConnectionsForTheProvider()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.GetConnectionsAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionDto[]>.Ok(
        [
            Connection("paper-a"), Connection("dup"), Connection("dup"), Connection("no-account", account: null), Connection("other", family: "polygon")
        ]));
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "Alpaca" };

        await view.LoadConnectionsCommand.ExecuteAsync(null);

        view.OwnedConnections.Should().ContainSingle().Which.ConnectionId.Should().Be("paper-a");
        view.MigrateCommand.CanExecute(null).Should().BeFalse();
    }

    private static ProviderConnectionCapabilityReportDto Routing(string id, string state, bool canBind, string? source = null) => new(
        id, id, "alpaca", "DataVendor", "ReadOnly", true, false, "acct", null,
        [
            Row("HistoricalBars", canBind ? "NotBound" : "Configured", canBind),
            Row("OrderExecution", "NotBound", canBind: false)
        ], [])
    { Source = source, Routing = new(state, $"{state} summary.") };

    private static ProviderConnectionCapabilityRowDto Row(string capability, string state, bool canBind) => new(
        capability, "DeclaredByAdapter", state, "Reason.", false, false, 0, 0, "HealthAwareFailover", false, false, true)
    { CanBind = canBind, BindNote = canBind ? "Ranked last." : null };

    [Fact]
    public async Task SelectingASavedConnection_SaysItIsNotRouted_AndRoutesOnlyWhatIsOffered()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.GetConnectionsAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionDto[]>.Ok([Connection("paper-a")]));
        client.GetConnectionCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionCapabilityReportDto[]>.Ok(
            [Routing("PAPER-A", "NotRouted", canBind: true), Routing("paper-a", "Bound", canBind: false, source: "IntegrationManifest")]));
        BindProviderConnectionCapabilitiesRequest? sent = null;
        client.BindCapabilitiesAsync("paper-a", Arg.Do<BindProviderConnectionCapabilitiesRequest>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderConnectionCapabilityReportDto>.Ok(Routing("paper-a", "Bound", canBind: false)));
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        await view.LoadConnectionsCommand.ExecuteAsync(null);
        view.RoutingText.Should().BeEmpty();
        view.RouteCommand.CanExecute(null).Should().BeFalse();

        view.SelectedConnection = view.OwnedConnections[0];
        view.RoutingText.Should().Be("Saved, not routed. NotRouted summary.");
        view.RoutingOfferText.Should().Contain("HistoricalBars (Ranked last.)").And.NotContain("OrderExecution");
        await view.RouteCommand.ExecuteAsync(null);

        sent!.Capabilities.Should().Equal("HistoricalBars");
        view.RoutingText.Should().Be("Bound. Bound summary.");
        view.RouteCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task RemovingABinding_SaysWhatItDoesFirst_AndNeverOffersAnOrderBinding()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.GetConnectionsAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionDto[]>.Ok([Connection("paper-a")]));
        client.GetConnectionCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionCapabilityReportDto[]>.Ok(
            [Routing("paper-a", "Bound", canBind: false) with
            {
                Bindings =
                [
                    new("b-1", "HistoricalBars", true, 110, null, "Added by operator-1.", true, "Nothing else is bound."),
                    new("b-2", "OrderExecution", true, 100, null, null, false, "Part of order handling.")
                ]
            }]));
        client.UnbindCapabilityAsync("paper-a", "b-1", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderConnectionCapabilityReportDto>.Ok(Routing("paper-a", "NotRouted", canBind: true)));
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        await view.LoadConnectionsCommand.ExecuteAsync(null);
        view.HasBindings.Should().BeFalse();

        view.SelectedConnection = view.OwnedConnections[0];
        view.Bindings.Should().HaveCount(2);
        view.RemoveBindingCommand.CanExecute(null).Should().BeFalse("no binding is selected yet");
        view.SelectedBinding = view.Bindings[1];
        view.RemoveBindingCommand.CanExecute(null).Should().BeFalse();
        view.BindingRemovalText.Should().Be("Part of order handling.");
        view.SelectedBinding = view.Bindings[0];
        view.BindingRemovalText.Should().Be("If you remove it: Nothing else is bound.");
        await view.RemoveBindingCommand.ExecuteAsync(null);

        view.HasBindings.Should().BeFalse();
        view.SelectedBinding.Should().BeNull();
        view.RoutingText.Should().StartWith("Saved, not routed.");
        view.StatusText.Should().Contain("Removed the HistoricalBars binding");
    }

    [Fact]
    public async Task SavingAccounts_ReadsTheRoutingAgain()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.GetConnectionsAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionDto[]>.Ok([Connection("paper-a")]));
        client.GetConnectionCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(
            ApiResponse<ProviderConnectionCapabilityReportDto[]>.Ok([Routing("paper-a", "NotRouted", canBind: true)]),
            ApiResponse<ProviderConnectionCapabilityReportDto[]>.Ok([Routing("paper-a", "NotRouted", canBind: false)]));
        client.SetAccountsAsync("paper-a", Arg.Any<SetProviderConnectionAccountsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => ApiResponse<ProviderConnectionDto>.Ok(Connection("paper-a") with { Accounts = call.Arg<SetProviderConnectionAccountsRequest>().Accounts }));
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        await view.LoadConnectionsCommand.ExecuteAsync(null);
        view.SelectedConnection = view.OwnedConnections[0];
        view.HasRoutingOffer.Should().BeTrue();

        view.AccountEditor.NewAccountId = "SECOND";
        view.AccountEditor.AddCommand.Execute(null);
        await view.AccountEditor.SaveCommand.ExecuteAsync(null);

        view.AccountEditor.StatusText.Should().StartWith("Saved.");
        view.HasRoutingOffer.Should().BeFalse();
    }

    [Fact]
    public async Task UnreadableRouting_StillListsTheConnection_AndOffersNothing()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.GetConnectionsAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionDto[]>.Ok([Connection("paper-a")]));
        client.GetConnectionCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<ProviderConnectionCapabilityReportDto[]>.Fail("down", 503));
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        await view.LoadConnectionsCommand.ExecuteAsync(null);
        view.SelectedConnection = view.OwnedConnections[0];

        view.RoutingText.Should().Contain("could not be read");
        view.HasRoutingOffer.Should().BeFalse();
    }

    [Fact]
    public async Task Migrate_EchoesPreviewedGeneration_ThenRollsBackTheSameReceipt()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.PreviewMigrationAsync("paper-a", "alpaca", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderCredentialStoreStatus>.Ok(Status("gen-1")));
        ProviderCredentialMigrationRequest? migrated = null;
        client.MigrateAsync("paper-a", Arg.Any<ProviderCredentialMigrationRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var request = callInfo.ArgAt<ProviderCredentialMigrationRequest>(1); return ApiResponse<ProviderCredentialMigrationReceipt>.Ok(Receipt(request.MigrationId, false)); }).AndDoes(callInfo => { var request = callInfo.ArgAt<ProviderCredentialMigrationRequest>(1); migrated = request; });
        ProviderCredentialMigrationRequest? rolledBack = null;
        client.RollbackAsync("paper-a", Arg.Any<ProviderCredentialMigrationRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var request = callInfo.ArgAt<ProviderCredentialMigrationRequest>(1); return ApiResponse<ProviderCredentialMigrationReceipt>.Ok(Receipt(request.MigrationId, true)); }).AndDoes(callInfo => { var request = callInfo.ArgAt<ProviderCredentialMigrationRequest>(1); rolledBack = request; });
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        view.OwnedConnections.Add(Connection("paper-a"));
        view.SelectedConnection = view.OwnedConnections[0];

        view.MigrateCommand.CanExecute(null).Should().BeFalse("a migration needs the previewed generation");
        await view.PreviewMigrationCommand.ExecuteAsync(null);
        view.ExpectedGeneration.Should().Be("gen-1");
        view.MigrateCommand.CanExecute(null).Should().BeTrue();

        await view.MigrateCommand.ExecuteAsync(null);
        migrated.Should().NotBeNull();
        migrated!.ExpectedGeneration.Should().Be("gen-1");
        migrated.MigrationId.Should().NotBeNullOrWhiteSpace();
        view.Receipt!.RolledBack.Should().BeFalse();
        view.RollbackCommand.CanExecute(null).Should().BeTrue();

        await view.RollbackCommand.ExecuteAsync(null);
        rolledBack.Should().NotBeNull();
        rolledBack!.MigrationId.Should().Be(migrated.MigrationId, "rollback addresses the exact retained receipt");
        rolledBack.ExpectedGeneration.Should().BeNull();
        view.Receipt!.RolledBack.Should().BeTrue();
        view.RollbackCommand.CanExecute(null).Should().BeFalse();
        view.StatusText.Should().Contain("rolled back by operator-a");
    }

    [Fact]
    public async Task PreviewWithoutGeneration_BlocksMigration_AndForbiddenBindExplainsPermissions()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.PreviewMigrationAsync("paper-a", "alpaca", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderCredentialStoreStatus>.Ok(Status(null)));
        client.BindRuntimeCredentialAsync("paper-a", Arg.Any<BindProviderRuntimeCredentialRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderRuntimeCredentialBinding>.Fail("Forbidden", 403));
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        view.OwnedConnections.Add(Connection("paper-a"));
        view.SelectedConnection = view.OwnedConnections[0];

        await view.PreviewMigrationCommand.ExecuteAsync(null);
        view.ExpectedGeneration.Should().BeNull();
        view.MigrateCommand.CanExecute(null).Should().BeFalse();
        view.StatusText.Should().Contain("nothing to migrate");

        await view.BindCommand.ExecuteAsync(null);
        view.StatusText.Should().Contain("tenant-scoped session");
    }

    [Fact]
    public async Task Bind_ShowsPendingRestart_AndApplyClearsItOnlyWhenTheHostRecycles()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.BindRuntimeCredentialAsync("paper-a", Arg.Any<BindProviderRuntimeCredentialRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderRuntimeCredentialBinding>.Ok(new ProviderRuntimeCredentialBinding("alpaca", "tenant-a", "paper-a")));
        var bound = new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);
        client.GetRuntimeCredentialStatusAsync("paper-a", "alpaca", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderRuntimeCredentialApplicationStatus>.Ok(new("alpaca", "tenant-a", "paper-a", true, true, bound, null, "pending")));
        client.ApplyRuntimeCredentialAsync("paper-a", Arg.Any<ApplyProviderRuntimeCredentialRequest>(), Arg.Any<CancellationToken>()).Returns(_ => ApiResponse<ProviderRuntimeCredentialApplicationStatus>.Ok(new("alpaca", "tenant-a", "paper-a", true, true, bound, null, "pending")), _ => ApiResponse<ProviderRuntimeCredentialApplicationStatus>.Ok(new("alpaca", "tenant-a", "paper-a", true, false, bound, bound.AddMinutes(5), "applied")));
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        view.OwnedConnections.Add(Connection("paper-a"));
        view.SelectedConnection = view.OwnedConnections[0];

        view.ApplyRuntimeCommand.CanExecute(null).Should().BeFalse("nothing is pending before a bind or check");
        await view.BindCommand.ExecuteAsync(null);
        view.RuntimeApplicationText.Should().StartWith("Pending restart");
        view.ApplyRuntimeCommand.CanExecute(null).Should().BeTrue();

        await view.ApplyRuntimeCommand.ExecuteAsync(null);
        view.StatusText.Should().Contain("no in-process provider recycle");
        view.ApplyRuntimeCommand.CanExecute(null).Should().BeTrue();

        await view.ApplyRuntimeCommand.ExecuteAsync(null);
        view.RuntimeApplicationText.Should().StartWith("Applied: running instances resolve credentials under paper-a");
        view.ApplyRuntimeCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Finalize_EndsRollback_AndMarksTheReceiptFinalized()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        client.PreviewMigrationAsync("paper-a", "alpaca", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderCredentialStoreStatus>.Ok(Status("gen-1")));
        client.MigrateAsync("paper-a", Arg.Any<ProviderCredentialMigrationRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var request = callInfo.ArgAt<ProviderCredentialMigrationRequest>(1); return ApiResponse<ProviderCredentialMigrationReceipt>.Ok(Receipt(request.MigrationId, false) with { OAuthTokenTransferred = true }); });
        ProviderCredentialMigrationRequest? finalized = null;
        client.FinalizeAsync("paper-a", Arg.Any<ProviderCredentialMigrationRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var request = callInfo.ArgAt<ProviderCredentialMigrationRequest>(1); return ApiResponse<ProviderCredentialMigrationReceipt>.Ok(Receipt(request.MigrationId, false) with { OAuthTokenTransferred = true, FinalizedBy = "controller", FinalizedAt = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero) }); }).AndDoes(callInfo => { var request = callInfo.ArgAt<ProviderCredentialMigrationRequest>(1); finalized = request; });
        var view = new ProviderOwnershipAdministrationViewModel(client) { ProviderId = "alpaca" };
        view.OwnedConnections.Add(Connection("paper-a"));
        view.SelectedConnection = view.OwnedConnections[0];

        view.FinalizeCommand.CanExecute(null).Should().BeFalse();
        await view.PreviewMigrationCommand.ExecuteAsync(null);
        await view.MigrateCommand.ExecuteAsync(null);
        view.ReceiptText.Should().Contain("OAuth token moved with the record");
        view.FinalizeCommand.CanExecute(null).Should().BeTrue();

        await view.FinalizeCommand.ExecuteAsync(null);
        finalized!.MigrationId.Should().Be(view.Receipt!.MigrationId);
        finalized.ExpectedGeneration.Should().BeNull();
        view.ReceiptText.Should().Contain("finalized");
        view.StatusText.Should().Contain("rollback has ended");
        view.RollbackCommand.CanExecute(null).Should().BeFalse();
        view.FinalizeCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task CreateConnection_SendsNoTenantOrActor()
    {
        var client = Substitute.For<IWorkstationProviderOwnershipApiClient>();
        CreateOwnedProviderConnectionRequest? sent = null;
        client.CreateOwnedConnectionAsync(Arg.Any<CreateOwnedProviderConnectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<ProviderConnectionDto>.Ok(Connection("paper-c"))).AndDoes(callInfo => { var request = callInfo.ArgAt<CreateOwnedProviderConnectionRequest>(0); sent = request; });
        var view = new ProviderOwnershipAdministrationViewModel(client)
        {
            ProviderId = "alpaca", NewConnectionId = "paper-c", NewDisplayName = "Paper C", NewExternalAccountId = "acct-c", NewEnvironment = "paper"
        };

        await view.CreateConnectionCommand.ExecuteAsync(null);

        sent.Should().NotBeNull();
        sent!.Connection.ConnectionId.Should().Be("paper-c");
        sent.Connection.ProviderFamilyId.Should().Be("alpaca");
        sent.Connection.ExternalAccountId.Should().Be("acct-c");
        sent.Connection.Scope.Should().BeNull();
        sent.Environment.Should().Be("paper");
        view.StatusText.Should().Contain("paper-c created for the authenticated tenant");
    }
}
#endif
