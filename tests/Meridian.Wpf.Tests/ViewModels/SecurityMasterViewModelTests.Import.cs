#if WINDOWS
using System.IO;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Wpf.Tests.Services;
using Meridian.Wpf.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using ISmService = Meridian.Contracts.SecurityMaster.ISecurityMasterService;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed partial class SecurityMasterViewModelTests
{
    [Theory]
    [InlineData(".json", "{", 0, "Import file refused")]
    [InlineData(".csv", "Ticker,Name,AssetClass,Currency\nSYN,Synthetic equity,Equity, ", 1, "Currency")]
    public void ImportSelectedFile_DisplaysRejectedInputAndFinalRowCount(
        string extension, string content, int countedRows, string diagnostic)
    {
        using var env = new DesktopAuthenticationSessionTests.EnvironmentVariableScope()
            .Set("MDC_USERS", DesktopAuthenticationSessionTests.HashedDesktopAdminUsersJson())
            .Set("MDC_USERNAME", null)
            .Set("MDC_PASSWORD_HASH", null)
            .Set("MDC_AUTH_MODE", null)
            .Set("MDC_ANONYMOUS_ROLE", null);
        var session = DesktopAuthenticationSessionTests.CreateSession("Production");
        session.SignIn("desktop-admin", "pw").Succeeded.Should().BeTrue();
        WpfTestThread.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var path = Path.Combine(Path.GetTempPath(), $"securities-{Guid.NewGuid():N}{extension}");
            var securityService = Substitute.For<ISmService>();
            var importer = new SecurityMasterImportService(securityService, new SecurityMasterCsvParser(),
                NullLogger<SecurityMasterImportService>.Instance);
            using var viewModel = CreateViewModel(CreateNavigationService(), new StubWorkstationSecurityMasterApiClient(),
                importService: importer, authenticationSession: session);
            try
            {
                await File.WriteAllTextAsync(path, content, timeout.Token);
                await viewModel.ImportSelectedFileAsync(path, timeout.Token);

                viewModel.IsImportResultVisible.Should().BeTrue();
                viewModel.ImportTotal.Should().Be(countedRows);
                viewModel.ImportProcessed.Should().Be(countedRows);
                viewModel.ImportFailed.Should().Be(countedRows);
                viewModel.ImportResultSummary.Should().Contain(diagnostic);
                await securityService.DidNotReceive().CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>());
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void RefreshWorkflowCommand_InterruptionDisplaysCommittedAndUnconfirmedRows()
    {
        WpfTestThread.Run(async () =>
        {
            var client = new StubSecurityMasterOperatorWorkflowClient(new SecurityMasterIngestStatusResponse
            {
                PendingRebuildConflictChecks = 2,
                LastInterrupted = new(Guid.NewGuid(), new string('a', 64), DateTimeOffset.UtcNow,
                    3, 1, 0, 0, 4, [new(2, SecurityMasterImportOutcome.Created, Guid.NewGuid(), 1),
                        new(3, SecurityMasterImportOutcome.Unconfirmed, Guid.NewGuid())])
            }, []);
            using var viewModel = CreateViewModel(CreateNavigationService(), new StubWorkstationSecurityMasterApiClient(), client);

            await WaitForConditionAsync(() => viewModel.ImportSessionText.Contains("unconfirmed", StringComparison.Ordinal));
            viewModel.ImportSessionText.Should().Contain("1 confirmed").And.Contain("source row 4")
                .And.Contain("2 rebuild checks pending").And.Contain("count unavailable");
            viewModel.RuntimeStatusDetail.Should().Contain("interrupted");
        });
    }

    [Fact]
    public void RefreshWorkflowCommand_FileRefused_DisplaysFileDiagnostic()
    {
        WpfTestThread.Run(async () =>
        {
            const string reason = "Expected an array of securities.";
            var client = new StubSecurityMasterOperatorWorkflowClient(new SecurityMasterIngestStatusResponse
            {
                LastCompleted = new SecurityMasterCompletedImportStatusResponse
                {
                    FileError = reason,
                    FileExtension = ".json",
                    ErrorCount = 1,
                    CompletedAtUtc = new DateTimeOffset(2026, 4, 16, 14, 5, 0, TimeSpan.Zero)
                }
            }, []);
            using var viewModel = CreateViewModel(CreateNavigationService(), new StubWorkstationSecurityMasterApiClient(), client);

            await WaitForConditionAsync(() => viewModel.ImportSessionText.Contains(reason, StringComparison.Ordinal));
            viewModel.RuntimeStatusDetail.Should().Contain("Last ingest refused");
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SlowConflictRefresh_CannotPublishOverMoreRecentTimeoutOrRecovery(bool olderSucceeds)
    {
        WpfTestThread.Run(async () =>
        {
            var client = new StubSecurityMasterOperatorWorkflowClient(new SecurityMasterIngestStatusResponse
            {
                LastCompleted = new() { Imported = 3, CompletedAtUtc = DateTimeOffset.UtcNow }
            }, []);
            using var viewModel = CreateViewModel(CreateNavigationService(), new StubWorkstationSecurityMasterApiClient(), client);
            await WaitForConditionAsync(() => viewModel.ImportSessionText.Contains("3 imported", StringComparison.Ordinal));
            var pending = new TaskCompletionSource<IReadOnlyList<SecurityMasterConflict>>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.NextConflictRead = pending.Task;
            var older = viewModel.RefreshOperatorWorkflowAsync();

            client.NextConflictRead = olderSucceeds
                ? Task.FromException<IReadOnlyList<SecurityMasterConflict>>(new TaskCanceledException("transport timeout"))
                : Task.FromResult<IReadOnlyList<SecurityMasterConflict>>([]);
            await viewModel.RefreshOperatorWorkflowAsync();
            if (olderSucceeds)
                pending.SetResult([]);
            else
                pending.SetException(new IOException("late failure"));
            await older;

            viewModel.ImportSessionText.Should().Contain("3 imported");
            if (olderSucceeds)
            {
                viewModel.RuntimeStatusDetail.Should().Contain("Conflict list unavailable");
                viewModel.ConflictQueueSummaryText.Should().NotContain("queue is clear");
            }
            else
            {
                viewModel.RuntimeStatusDetail.Should().NotContain("Conflict list unavailable");
                viewModel.ConflictQueueSummaryText.Should().Contain("queue is clear");
            }
        });
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 13)]
    public void LocalImport_ShowsUnconfirmedIdsEvenWithoutRemoteReceipt(bool cancel, int lastLine)
    {
        using var env = new DesktopAuthenticationSessionTests.EnvironmentVariableScope()
            .Set("MDC_USERS", DesktopAuthenticationSessionTests.HashedDesktopAdminUsersJson())
            .Set("MDC_USERNAME", null)
            .Set("MDC_PASSWORD_HASH", null)
            .Set("MDC_AUTH_MODE", null)
            .Set("MDC_ANONYMOUS_ROLE", null);
        var session = DesktopAuthenticationSessionTests.CreateSession("Production");
        session.SignIn("desktop-admin", "pw").Succeeded.Should().BeTrue();
        WpfTestThread.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var path = Path.Combine(Path.GetTempPath(), $"securities-{Guid.NewGuid():N}.csv");
            var securityService = Substitute.For<ISmService>();
            var lastId = Guid.Empty;
            var firstId = Guid.Empty;
            securityService.CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    lastId = call.Arg<CreateSecurityRequest>().SecurityId;
                    if (!cancel && firstId == Guid.Empty)
                    {
                        firstId = lastId;
                        return Task.FromResult(CreateSecurityDetail(firstId) with { Version = 1 });
                    }
                    if (!cancel)
                        return Task.FromException<SecurityDetailDto>(new IOException("private detail"));
                    timeout.Cancel();
                    return Task.FromCanceled<SecurityDetailDto>(timeout.Token);
                });
            var importer = new SecurityMasterImportService(securityService, new SecurityMasterCsvParser(),
                NullLogger<SecurityMasterImportService>.Instance);
            using var viewModel = CreateViewModel(CreateNavigationService(), new StubWorkstationSecurityMasterApiClient(),
                importService: importer, authenticationSession: session);
            try
            {
                var content = "Ticker,Name,AssetClass,Currency\n" + string.Join("\n",
                    Enumerable.Range(1, 12).Select(i => $"SYN{i},Synthetic equity,Equity,USD"));
                await File.WriteAllTextAsync(path, content, timeout.Token);
                await viewModel.ImportSelectedFileAsync(path, timeout.Token);

                lastId.Should().NotBeEmpty();
                viewModel.IsImportResultVisible.Should().BeTrue();
                viewModel.ImportResultSummary.Should().Contain($"Row {lastLine} • Unconfirmed {lastId:D} (requested ID)").And.NotContain("private detail");
                if (cancel)
                    viewModel.ImportResultSummary.Should().Contain("source row 3");
                else
                {
                    viewModel.ImportResultSummary.Should().Contain($"Row 2 • Created {firstId:D} v1");
                    viewModel.ImportFailed.Should().Be(11);
                }
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Theory]
    [InlineData(SecurityMasterGovernanceProfile.Institutional)]
    [InlineData(SecurityMasterGovernanceProfile.Standard)]
    public void LocalImport_FollowsTheGovernanceProfile(SecurityMasterGovernanceProfile profile)
    {
        using var env = new DesktopAuthenticationSessionTests.EnvironmentVariableScope()
            .Set("MDC_USERS", DesktopAuthenticationSessionTests.HashedDesktopAdminUsersJson())
            .Set("MDC_USERNAME", null)
            .Set("MDC_PASSWORD_HASH", null)
            .Set("MDC_AUTH_MODE", null)
            .Set("MDC_ANONYMOUS_ROLE", null);
        var session = DesktopAuthenticationSessionTests.CreateSession("Production");
        session.SignIn("desktop-admin", "pw").Succeeded.Should().BeTrue();
        WpfTestThread.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var path = Path.Combine(Path.GetTempPath(), $"securities-{Guid.NewGuid():N}.csv");
            var securityService = Substitute.For<ISmService>();
            securityService.CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>())
                .Returns(call => CreateSecurityDetail(call.Arg<CreateSecurityRequest>().SecurityId) with { Version = 1 });
            var importer = new SecurityMasterImportService(securityService, new SecurityMasterCsvParser(),
                NullLogger<SecurityMasterImportService>.Instance,
                creationGate: new SecurityMasterCreationGate(GovernanceRequirements(profile)));
            using var viewModel = CreateViewModel(CreateNavigationService(), new StubWorkstationSecurityMasterApiClient(),
                importService: importer, authenticationSession: session);
            try
            {
                await File.WriteAllTextAsync(path, "Ticker,Name,AssetClass,Currency\nSYN,Synthetic equity,Equity,USD", timeout.Token);
                await viewModel.ImportSelectedFileAsync(path, timeout.Token);

                viewModel.ImportTotal.Should().Be(1);
                if (profile == SecurityMasterGovernanceProfile.Institutional)
                {
                    viewModel.ImportImported.Should().Be(0);
                    viewModel.ImportFailed.Should().Be(1);
                    viewModel.ImportResultSummary.Should().Contain("1 new securities need independent approval and were not created")
                        .And.Contain("GovernedCreationRequired").And.Contain("stageDrafts=true");
                    await securityService.DidNotReceive().CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>());
                }
                else
                {
                    viewModel.ImportImported.Should().Be(1);
                    viewModel.ImportResultSummary.Should().NotContain("approval");
                }
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    internal static ISecurityMasterGovernanceRequirements GovernanceRequirements(SecurityMasterGovernanceProfile profile)
    {
        var requirements = Substitute.For<ISecurityMasterGovernanceRequirements>();
        requirements.Current.Returns(SecurityMasterGovernanceRequirements.Evaluate(
            new SecurityMasterWorkbenchOptions { GovernanceProfile = profile }, isProductionComposition: false));
        return requirements;
    }
}
#endif
