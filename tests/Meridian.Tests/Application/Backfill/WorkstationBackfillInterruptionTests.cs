using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Scheduling;
using Meridian.Application.UI;
using Meridian.Contracts.Backfill;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using BackfillCoordinator = Meridian.Application.Backfill.BackfillCoordinator;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

public sealed class WorkstationBackfillInterruptionTests : IDisposable
{
    private const string Tenant = "research-tenant";
    private const string Provider = "quota-test";
    // Tuesday to Friday.
    private static readonly DateOnly From = new(2024, 1, 16);
    private static readonly DateOnly To = new(2024, 1, 19);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-backfill-interruption-").FullName;
    private readonly ProviderRegistry _registry = new();
    private readonly WorkstationBackfillQuotaTests.MeteredProvider _provider = new();
    private string DataRoot => Path.Combine(_root, "data");
    private string CoveragePath => Path.Combine(DataRoot, "_status", "backfill-symbol-coverage.json");

    public WorkstationBackfillInterruptionTests() => _registry.Register(_provider);

    public void Dispose()
    {
        _registry.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task InterruptedJob_OffersOnlyUncoveredDatesAndSubmitsThemOnce()
    {
        using var coordinator = await CreateCoordinatorAsync();
        var (queue, history, id) = await InterruptAsync(coordinator, ["SPY", "QQQ"]);
        using var _ = queue;
        // SPY is stored for the first two days; QQQ is stored for all four.
        await CoverAsync(new("SPY", [new(From, From.AddDays(1), 2)], []), new("QQQ", [new(From, To, 4)], []));

        var recovery = (await queue.GetInterruptionAsync(id, Tenant))!;
        recovery.State.Should().Be(BackfillInterruptionState.RangesMissing);
        recovery.Ranges.Should().Equal(new BackfillUncoveredRange("SPY", From.AddDays(2), To));
        recovery.Message.Should().Contain("download stored dates again", "the original asked for that and this resubmission does not do it");
        var original = history.GetExecution(id)!;
        history.RecordWorkstationExecution(original with
        {
            WorkstationSubmission = original.WorkstationSubmission! with { Request = original.WorkstationSubmission.Request with { ResumeFromCheckpoint = true } }
        });
        (await queue.GetInterruptionAsync(id, Tenant))!.Message.Should().NotContain("download stored dates again");
        history.RecordWorkstationExecution(original);
        history.GetWorkstationQueue().Should().BeEmpty("reading must submit nothing");

        var submitted = (await queue.ResubmitInterruptedAsync(id, Tenant, recovery.ConfirmationCode!))!;
        submitted.State.Should().Be(BackfillInterruptionState.AlreadyResubmitted);
        var job = history.GetWorkstationQueue().Should().ContainSingle().Which;
        job.ExecutionId.Should().Be(submitted.ResubmissionId);
        job.WorkstationSubmission!.Request.Symbols.Should().Equal("SPY");
        job.WorkstationSubmission.Request.From.Should().Be(From.AddDays(2));
        job.WorkstationSubmission.Request.To.Should().Be(To);
        job.WorkstationSubmission.Request.ResumeFromCheckpoint.Should().BeTrue("a resumed run skips dates stored in between");

        (await queue.ResubmitInterruptedAsync(id, Tenant, recovery.ConfirmationCode!))!.ResubmissionId.Should().Be(submitted.ResubmissionId);
        history.GetWorkstationQueue().Should().ContainSingle();
    }

    [Fact]
    public async Task SupersededAdjustedCoverage_OffersTheRequestedWindowOnInterruption()
    {
        var ranges = await InterruptedSipRangesAsync("all");
        ranges.Should().Equal(new BackfillUncoveredRange("SPY", From, To));
    }

    [Fact]
    public async Task SupersededRawCoverage_OffersOnlyTheGapsOnInterruption()
    {
        var ranges = await InterruptedSipRangesAsync("raw");
        ranges.Should().Equal(new BackfillUncoveredRange("SPY", From, From),
            new BackfillUncoveredRange("SPY", To, To));
    }

    private async Task<IReadOnlyList<BackfillUncoveredRange>> InterruptedSipRangesAsync(string adjustment)
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Recovery cannot contact Alpaca."));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("sample", "sample", "sip", adjustment, 5, 200, http);
        _registry.Register(provider);
        using var coordinator = await CreateCoordinatorAsync();
        var store = new BackfillStatusStore(DataRoot);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, provider.Name, $"closed-daily-v1:sip:{adjustment}",
            [new BackfillCoverageUpdate("SPY", [new(From, From, 1)], [provider.Name])]);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, provider.Name, $"closed-daily-v2:sip:{adjustment}",
            [new BackfillCoverageUpdate("SPY", [new(From.AddDays(1), To.AddDays(-1), 2)], [provider.Name])]);
        return await coordinator.ReadUncoveredRangesAsync(
            new BackfillRequest(provider.Name, ["SPY"], From, To), Tenant, CancellationToken.None);
    }

    [Fact]
    public async Task ChangedCoverage_RefusesTheEarlierConfirmation()
    {
        using var coordinator = await CreateCoordinatorAsync();
        var (queue, history, id) = await InterruptAsync(coordinator, ["SPY"]);
        using var _ = queue;
        Directory.CreateDirectory(DataRoot);
        var recovery = (await queue.GetInterruptionAsync(id, Tenant))!;
        recovery.Ranges.Should().Equal(new BackfillUncoveredRange("SPY", From, To));

        await CoverAsync(new BackfillCoverageUpdate("SPY", [new(From, From, 1)], []));
        var stale = () => queue.ResubmitInterruptedAsync(id, Tenant, recovery.ConfirmationCode!);
        await stale.Should().ThrowAsync<BackfillSubmissionConflictException>();
        history.GetWorkstationQueue().Should().BeEmpty();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"version":99,"entries":[]}""")]
    public async Task UnreadableCoverage_IsReportedAndOffersNothing(string coverage)
    {
        using var coordinator = await CreateCoordinatorAsync();
        var (queue, history, id) = await InterruptAsync(coordinator, ["SPY"]);
        using var _ = queue;
        Directory.CreateDirectory(Path.GetDirectoryName(CoveragePath)!);
        await File.WriteAllTextAsync(CoveragePath, coverage);

        var recovery = (await queue.GetInterruptionAsync(id, Tenant))!;
        recovery.State.Should().Be(BackfillInterruptionState.CoverageUnavailable);
        recovery.Ranges.Should().BeEmpty();
        recovery.ConfirmationCode.Should().BeNull();
        var submit = () => queue.ResubmitInterruptedAsync(id, Tenant, "anything");
        await submit.Should().ThrowAsync<BackfillSubmissionConflictException>();
        history.GetWorkstationQueue().Should().BeEmpty();
    }

    [Fact]
    public async Task FullyStoredJob_HasNothingToSubmit_AndOtherTenantsAndOrdinaryFailuresSeeNothing()
    {
        using var coordinator = await CreateCoordinatorAsync();
        var (queue, history, id) = await InterruptAsync(coordinator, ["SPY"]);
        using var _ = queue;
        await CoverAsync(new BackfillCoverageUpdate("SPY", [new(From, To, 4)], []));
        var recovery = (await queue.GetInterruptionAsync(id, Tenant))!;
        recovery.State.Should().Be(BackfillInterruptionState.NothingMissing);
        recovery.ConfirmationCode.Should().BeNull();
        recovery.Message.Should().Contain("stored before this job", "the original asked for stored dates to be downloaded again");

        (await queue.GetInterruptionAsync(id, "other-tenant")).Should().BeNull();
        history.RecordWorkstationExecution(history.GetExecution(id)! with { InterruptedByRestart = false });
        (await queue.GetInterruptionAsync(id, Tenant)).Should().BeNull();
    }

    [Fact]
    public async Task EnforcedDailyAllowance_StillRefusesAResubmission()
    {
        using var budget = new RateLimiter(new RequestBudgetConfiguration(100, TimeSpan.FromMinutes(1), TimeSpan.Zero, DailyMaximum: 1, Unit: "requests"));
        using var registry = new ProviderRegistry();
        registry.Register(new WorkstationBackfillQuotaTests.MeteredProvider(quota: budget));
        var store = await CreateStoreAsync(new(ReserveHeadroomPercent: 0, EnforceDailyAllowance: true));
        using var coordinator = new BackfillCoordinator(store, registry);
        // Two symbols need two requests; the synthetic allowance is one a day.
        var history = new BackfillExecutionHistory(Path.Combine(_root, "history.json"));
        history.RecordWorkstationExecution(new BackfillExecutionLog
        {
            ExecutionId = "interrupted",
            Status = ExecutionStatus.Failed,
            InterruptedByRestart = true,
            WorkstationSubmission = new(Tenant, new BackfillRequest(Provider, ["SPY", "QQQ"], From, To), DateTimeOffset.UtcNow, null, null,
                new(null, null, null, null, null, null, null, null, 0, null, null, false, ""))
        });
        Directory.CreateDirectory(DataRoot);
        using var queue = new WorkstationBackfillQueue(coordinator, history, NullLogger<WorkstationBackfillQueue>.Instance);
        var recovery = (await queue.GetInterruptionAsync("interrupted", Tenant))!;

        var submit = () => queue.ResubmitInterruptedAsync("interrupted", Tenant, recovery.ConfirmationCode!);
        await submit.Should().ThrowAsync<BackfillSubmissionConflictException>().WithMessage("The daily allowance*is enforced*");
        history.GetWorkstationQueue().Should().BeEmpty();
    }

    /// <summary>Submits a job, records it as running, then starts a new host that finds it.</summary>
    private async Task<(WorkstationBackfillQueue Queue, BackfillExecutionHistory History, string Id)> InterruptAsync(
        BackfillCoordinator coordinator, string[] symbols)
    {
        var path = Path.Combine(_root, "history.json");
        var before = new BackfillExecutionHistory(path);
        string id;
        using (var first = new WorkstationBackfillQueue(coordinator, before, NullLogger<WorkstationBackfillQueue>.Instance))
        {
            id = (await first.SubmitAsync(Guid.NewGuid(), Tenant, new BackfillRequest(Provider, symbols, From, To), null, null)).ExecutionId;
            before.RecordWorkstationExecution(before.GetExecution(id)! with { Status = ExecutionStatus.Running, StartedAt = DateTimeOffset.UtcNow });
        }

        var restarted = new BackfillExecutionHistory(path);
        using (var second = new WorkstationBackfillQueue(coordinator, restarted, NullLogger<WorkstationBackfillQueue>.Instance))
        {
            await second.StartAsync(CancellationToken.None);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (restarted.GetExecution(id)!.Status == ExecutionStatus.Running)
                await Task.Delay(20, deadline.Token);
            await second.StopAsync(CancellationToken.None);
        }

        var history = new BackfillExecutionHistory(path);
        history.GetExecution(id)!.InterruptedByRestart.Should().BeTrue("the flag must survive on disk");
        return (new WorkstationBackfillQueue(coordinator, history, NullLogger<WorkstationBackfillQueue>.Instance), history, id);
    }

    private Task CoverAsync(params BackfillCoverageUpdate[] updates) =>
        new BackfillStatusStore(DataRoot).WriteSymbolCoverageAsync(DataGranularity.Daily, Provider, ((IHistoricalDataProvider)_provider).CoverageFeed, updates);

    private async Task<BackfillCoordinator> CreateCoordinatorAsync() => new(await CreateStoreAsync(new()), _registry);

    private async Task<ConfigStore> CreateStoreAsync(BackfillOperationalBudgetConfig budget)
    {
        var store = new ConfigStore(Path.Combine(_root, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: DataRoot,
            Backfill: new BackfillConfig(EnableSymbolResolution: false, OperationalBudgets: new() { [Provider] = budget })));
        return store;
    }
}
