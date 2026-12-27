using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Services;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static readonly DateTimeOffset RestoreCheckedAt = new(2026, 12, 20, 2, 10, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("passed", 35, null, null)]
    [InlineData("passed", 37, OperatorWorkItemToneDto.Warning, "has stopped running")]
    [InlineData("failed", 1, OperatorWorkItemToneDto.Critical, "failed")]
    [InlineData("failed", 37, OperatorWorkItemToneDto.Critical, "failed")]
    public void RestoreCheck_WarnsOnlyWhenACheckFailedOrIsOverdue(string status, int hoursLater, OperatorWorkItemToneDto? tone, string? label)
    {
        var result = new RestoreCheckStatus(1, status, RestoreCheckedAt, RestoreCheckedAt.AddDays(-2), 3,
            status == "failed" ? RestoreCheckedAt.AddDays(-1) : null, RestoreCheckedAt.AddHours(36));

        var item = WorkstationEndpoints.BuildRestoreCheckWorkItem(result, RestoreCheckedAt.AddHours(hoursLater));

        (item?.Tone).Should().Be(tone);
        if (label is null)
            return;
        item!.Label.Should().EndWith(label);
        item.Kind.Should().Be(OperatorWorkItemKindDto.BackupRecovery);
        item.Detail.Should().Contain("last proven restorable on 2026-12-18 02:10 UTC");
        item.Detail.Contains("also check its schedule").Should().Be(status == "failed" && hoursLater > 36);
    }

    [Fact]
    public void RestoreCheck_ThatNeverPassed_DoesNotSuggestABackupWasProven()
        => WorkstationEndpoints.BuildRestoreCheckWorkItem(
                new(1, "failed", RestoreCheckedAt, null, 1, RestoreCheckedAt, RestoreCheckedAt.AddHours(36)), RestoreCheckedAt)!
            .Detail.Should().StartWith("No backup has been proven restorable yet.");

    [Fact]
    public void RestoreCheck_NewRunOfFailures_IsANewItem_SoAnOldAcknowledgementDoesNotHideIt()
    {
        static string Id(DateTimeOffset completed, DateTimeOffset since) => WorkstationEndpoints.BuildRestoreCheckWorkItem(
            new(1, "failed", completed, null, 1, since, completed.AddHours(36)), completed)!.WorkItemId;

        Id(RestoreCheckedAt.AddDays(1), RestoreCheckedAt).Should().Be(Id(RestoreCheckedAt, RestoreCheckedAt));
        Id(RestoreCheckedAt.AddDays(60), RestoreCheckedAt.AddDays(60)).Should().NotBe(Id(RestoreCheckedAt, RestoreCheckedAt));
    }

    [Fact]
    public async Task RestoreCheck_ReadsTheLatestResult_WhenTheRootsDiffer()
    {
        var root = Directory.CreateTempSubdirectory("meridian-restore-roots-");
        try
        {
            foreach (var (name, status, day) in new[] { ("a", "passed", 20), ("b", "failed", 21) })
            {
                var path = Path.Combine(root.FullName, name, RestoreCheckStatusReader.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, $$"""{"schemaVersion":1,"status":"{{status}}","completedAtUtc":"2026-12-{{day}}T02:00:00Z","lastPassedAtUtc":null,"consecutiveFailures":0,"failingSinceUtc":null,"overdueAtUtc":"2026-12-22T02:00:00Z"}""");
            }

            var latest = await RestoreCheckStatusReader.ReadLatestAsync(
                [Path.Combine(root.FullName, "b"), Path.Combine(root.FullName, "a"), Path.Combine(root.FullName, "missing")]);
            latest!.Passed.Should().BeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RestoreCheck_OverHttp_ReachesOnlyDiagnosticsViewers_AndADamagedResultIsNotSilence()
    {
        var root = Directory.CreateTempSubdirectory("meridian-restore-check-");
        try
        {
            var config = Path.Combine(root.FullName, "appsettings.json");
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { dataRoot = root.FullName }));
            await using var app = await CreateAppAsync(
                services => services.AddSingleton(new ConfigStore(config)),
                currentUserPermissions: UserPermission.ViewStrategies | UserPermission.ViewDiagnostics);
            await using var trader = await CreateAppAsync(
                services => services.AddSingleton(new ConfigStore(config)), currentUserPermissions: UserPermission.ViewStrategies);
            (await RestoreCheckItemsAsync(app.GetTestClient())).Should().BeEmpty("no check has ever reported here");
            Task<RecoveryRestoreCheckDto?> Card() => RecoveryStatusEndpoints.ReadRestoreCheckAsync(new ConfigStore(config), NullLogger.Instance, default);
            (await Card()).Should().BeNull();

            var status = Path.Combine(root.FullName, RestoreCheckStatusReader.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(status)!);
            await File.WriteAllTextAsync(status,
                """{"schemaVersion":1,"status":"failed","completedAtUtc":"2026-12-20T02:10:00Z","lastPassedAtUtc":null,"consecutiveFailures":1,"failingSinceUtc":"2026-12-20T02:10:00Z","overdueAtUtc":"2999-01-01T00:00:00Z"}""");
            (await RestoreCheckItemsAsync(app.GetTestClient())).Should().ContainSingle().Which.Tone.Should().Be(OperatorWorkItemToneDto.Critical);
            (await RestoreCheckItemsAsync(trader.GetTestClient())).Should().BeEmpty();
            (await Card()).Should().Be(new RecoveryRestoreCheckDto(true, false, RestoreCheckedAt, null, Overdue: false), "the diagnostics card must agree with the inbox");

            foreach (var damaged in new[] { "{", """{"schemaVersion":1,"status":"passed"}""", """{"schemaVersion":2}""" })
            {
                await File.WriteAllTextAsync(status, damaged);
                (await RestoreCheckItemsAsync(app.GetTestClient())).Should().ContainSingle().Which.Label.Should().Contain("could not be read");
                (await Card()).Should().Be(new RecoveryRestoreCheckDto(Readable: false));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<OperatorWorkItemDto[]> RestoreCheckItemsAsync(HttpClient client)
    {
        var inbox = await client.GetFromJsonAsync<OperatorInboxDto>("/api/workstation/operator/inbox", ServerJsonOptions);
        return [.. inbox!.Items.Where(item => item.Kind == OperatorWorkItemKindDto.BackupRecovery)];
    }
}
