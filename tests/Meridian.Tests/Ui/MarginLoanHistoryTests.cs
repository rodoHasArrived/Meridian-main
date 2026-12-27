using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The loan a broker reported, kept day by day through the real sync service. The rules under test: every
/// new report is kept, a missing day stays missing, an unreported loan is never zero, and a record that
/// cannot be read is unknown rather than empty.
/// </summary>
public sealed class MarginLoanHistoryTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Monday = new(2026, 12, 14);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-margin-loans-{Guid.NewGuid():N}");
    private readonly SettableClock _clock = new(T0);
    private readonly ScriptedPortfolioAdapter _adapter = new();
    private readonly Guid _account = Guid.NewGuid();
    private readonly BrokeragePortfolioSyncService _sync;

    public MarginLoanHistoryTests() => _sync = Service();

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ThreeDays_KeepEveryLoan_AlthoughTheConditionHistoryDropsTheMiddleOne()
    {
        await SyncAsync(T0, 5_000m);
        await SyncAsync(T0.AddDays(1), 50_000.25m);
        await SyncAsync(T0.AddDays(2), 7_000m);
        await SyncAsync(T0.AddDays(3), 0m);

        var account = await ReadAsync();

        account.Days.Select(day => (day.Date, day.Loan, day.Currency)).Should().Equal(
            (Monday, 5_000m, "USD"), (Monday.AddDays(1), 50_000.25m, "USD"), (Monday.AddDays(2), 7_000m, "USD"), (Monday.AddDays(3), 0m, "USD"));
        account.LongestGapDays.Should().Be(0);
        account.DaysInWindow.Should().Be(4);
        account.HistoryReadable.Should().BeTrue();
        (await File.ReadAllTextAsync(ConditionFile())).Should().NotContain("50000.25",
            "the condition history keeps only the first and last report of an unchanged condition");
    }

    [Fact]
    public async Task TwoReportsOnOneUtcDay_ShowTheLaterOne_AndBothLinesStay()
    {
        await SyncAsync(T0, 5_000m);
        await SyncAsync(T0.AddHours(2), 6_000m);

        var day = (await ReadAsync()).Days.Should().ContainSingle().Subject;

        day.Loan.Should().Be(6_000m);
        day.ReportedAt.Should().Be(T0.AddHours(2));
        day.ReportCount.Should().Be(2);
        (await File.ReadAllLinesAsync(LoanFile())).Should().HaveCount(2);
    }

    [Fact]
    public async Task DaysFollowTheUtcClock_NotTheReportOffset()
    {
        // 22:30 in New York on the 14th is 03:30 UTC on the 15th.
        await SyncAsync(new DateTimeOffset(2026, 12, 14, 22, 30, 0, TimeSpan.FromHours(-5)), 5_000m);

        (await ReadAsync()).Days.Should().ContainSingle().Which.Date.Should().Be(Monday.AddDays(1));
    }

    [Fact]
    public async Task AReportFromAnEarlierUtcMonthCannotBackfillANewerLinkHistory()
    {
        await SyncAsync(T0, 5_000m);
        var december = LoanFile();
        var before = await File.ReadAllBytesAsync(december);

        _clock.Now = T0.AddMinutes(20);
        _adapter.Next = Snapshot(T0.AddMonths(-1), 1m);
        await RunAsync();

        LoanFile().Should().Be(december, "a late report must not create a November file");
        (await File.ReadAllBytesAsync(december)).Should().Equal(before);
    }

    [Fact]
    public async Task FailedRepeatedOlderAndFutureReports_AddNothing()
    {
        await SyncAsync(T0, 5_000m);
        var before = await File.ReadAllBytesAsync(LoanFile());

        _clock.Now = T0.AddMinutes(20);
        _adapter.Next = null;
        await RunAsync();
        _adapter.Next = Snapshot(T0, 5_000m);
        await RunAsync();
        _adapter.Next = Snapshot(T0.AddMinutes(-10), 1m);
        await RunAsync();
        _adapter.Next = Snapshot(_clock.Now.AddMinutes(6), 2m);
        await RunAsync();

        (await File.ReadAllBytesAsync(LoanFile())).Should().Equal(before);

        // Within the accepted clock difference the same report is recorded.
        _adapter.Next = Snapshot(_clock.Now.AddMinutes(4), 3m);
        await RunAsync();
        (await File.ReadAllLinesAsync(LoanFile())).Should().HaveCount(2);
    }

    [Fact]
    public async Task AnUnreportedLoanIsNotZero_AndAMissingDayIsCountedAsAGap()
    {
        await SyncAsync(T0, 0m);
        await SyncAsync(T0.AddDays(1), null);
        await SyncAsync(T0.AddDays(5), 100m);
        _clock.Now = T0.AddDays(6);

        var account = await ReadAsync();

        account.Days.Select(day => day.Loan).Should().Equal(0m, null, 100m);
        account.Days[1].Notes.Should().Equal("The report did not show whether there was a loan.");
        account.DaysRecorded.Should().Be(3);
        account.DaysWithLoanFigure.Should().Be(2);
        account.DaysInWindow.Should().Be(7);
        account.LongestGapDays.Should().Be(3, "the 16th, 17th and 18th have no report");
        account.FirstRecordedDate.Should().Be(Monday);
        account.LastRecordedDate.Should().Be(Monday.AddDays(5));
    }

    [Fact]
    public async Task ALaterReportWithoutALoanFigure_LeavesTheDayUnreported()
    {
        await SyncAsync(T0, 5_000m);
        await SyncAsync(T0.AddHours(1), null);

        var day = (await ReadAsync()).Days.Should().ContainSingle().Subject;

        day.Loan.Should().BeNull();
        day.ReportCount.Should().Be(2);
    }

    [Fact]
    public async Task EveryAffectedDaySaysThatShortSalesCanHideALoan()
    {
        await SyncAsync(T0, 0m, shortValue: -20_000m);
        await SyncAsync(T0.AddDays(1), 0m, shortValue: null);
        await SyncAsync(T0.AddDays(2), 0m, shortValue: 0m);

        var days = (await ReadAsync()).Days;

        days[0].Notes.Should().Equal("The account had short positions. Cash from short sales can hide part of a loan.");
        days[1].Notes.Should().Equal("The report gave no short market value. Cash from any short sales can hide part of a loan.");
        days[2].Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task TheGeneralNotesSayThatNetCashInOtherCurrenciesCanHideALoan()
    {
        var history = await _sync.GetMarginLoanHistoryAsync(All, Monday, Monday, _clock.Now);

        history.Notes.Should().Contain(
            "Loans are worked out from net cash, so cash held in another currency or cash from short sales can hide part of a loan.");
    }

    [Fact]
    public async Task ADamagedLineSurvivesTheNextAppend_AndTheOtherDaysStayReadable()
    {
        await SyncAsync(T0, 5_000m);
        await File.AppendAllTextAsync(LoanFile(), "{ not json");
        var damaged = await File.ReadAllBytesAsync(LoanFile());

        await SyncAsync(T0.AddDays(1), 6_000m);

        (await File.ReadAllBytesAsync(LoanFile())).Take(damaged.Length).Should().Equal(damaged);
        var account = await ReadAsync();
        account.HistoryReadable.Should().BeFalse();
        account.UnreadableLineCount.Should().Be(1);
        account.Days.Select(day => day.Loan).Should().Equal(5_000m, 6_000m);
    }

    [Fact]
    public async Task ALineWithoutALoanField_OrForAnotherAccount_IsUnreadable_NotZeroOrUnreported()
    {
        await SyncAsync(T0, 5_000m);
        var line = (await File.ReadAllLinesAsync(LoanFile()))[0];
        await File.AppendAllLinesAsync(LoanFile(),
        [
            line.Replace("\"loan\":5000", "\"lone\":5000", StringComparison.Ordinal).Replace("T14:00", "T15:00", StringComparison.Ordinal),
            line.Replace("PA-1", "PA-2", StringComparison.Ordinal)
        ]);

        var account = await ReadAsync();

        account.UnreadableLineCount.Should().Be(2);
        account.Days.Should().ContainSingle().Which.Loan.Should().Be(5_000m);
    }

    [Fact]
    public async Task LinesOutOfOrder_AndRecordedTwice_AreSortedAndCountedOnce()
    {
        await SyncAsync(T0, 5_000m);
        await SyncAsync(T0.AddHours(3), 6_000m);
        var lines = await File.ReadAllLinesAsync(LoanFile());
        await File.WriteAllLinesAsync(LoanFile(), [lines[1], lines[0], lines[1]]);

        var day = (await ReadAsync()).Days.Should().ContainSingle().Subject;

        day.Loan.Should().Be(6_000m);
        day.ReportCount.Should().Be(2);
    }

    [Fact]
    public async Task MonthsAreSeparateFiles_AndEarlierRecordsMoveTheStartOfTheCount()
    {
        await SyncAsync(new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero), 1m);
        await SyncAsync(new DateTimeOffset(2026, 12, 3, 1, 0, 0, TimeSpan.Zero), 2m);
        Directory.GetFiles(LoanRoot(), "*.jsonl", SearchOption.AllDirectories).Select(Path.GetFileName)
            .Should().BeEquivalentTo("2026-11.jsonl", "2026-12.jsonl");

        var december = await ReadAsync(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));

        december.EarlierRecordsExist.Should().BeTrue();
        december.Days.Should().ContainSingle().Which.Loan.Should().Be(2m);
        december.DaysInWindow.Should().Be(3, "the 1st and 2nd are known gaps, and the days after today are not counted");
        december.LongestGapDays.Should().Be(2);

        var november = await ReadAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30));
        november.EarlierRecordsExist.Should().BeFalse();
        november.DaysInWindow.Should().Be(1);
    }

    [Fact]
    public async Task ReplacingTheLink_StartsANewRecord_AndHidesTheOldOne()
    {
        var funds = new InMemoryFundAccountService();
        await funds.CreateAccountAsync(new CreateAccountRequest(
            _account, AccountTypeDto.Brokerage, "BRK", "Synthetic brokerage", "USD", T0.AddDays(-1), "tests"));
        var sync = Service(funds);
        foreach (var (at, external, loan) in new[] { (T0, "PA-1", 5_000m), (T0.AddDays(1), "PA-2", 9_000m) })
        {
            _clock.Now = at;
            _adapter.Next = Snapshot(at, loan, external);
            (await sync.LinkAccountAsync(_account, new BrokerageAccountLinkRequestDto("alpaca", external))).Should().NotBeNull();
            await sync.RunSyncAsync(_account, new WorkstationBrokerageSyncRunRequestDto("alpaca", external, "tests"));
        }

        // A new service instance reads what the first one wrote.
        var account = await ReadAsync(service: Service(funds));
        account.ExternalAccountId.Should().Be("PA-2");
        account.EarlierRecordsExist.Should().BeFalse();
        account.Days.Should().ContainSingle().Which.Loan.Should().Be(9_000m);
        Directory.GetFiles(LoanRoot(), "*.jsonl", SearchOption.AllDirectories).Should().HaveCount(2, "the replaced link's record is retained");
    }

    [Fact]
    public async Task AWriteFailure_DoesNotChangeTheSyncOrItsProjection()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(LoanRoot(), "a file where the folder should be");
        _clock.Now = T0;
        _adapter.Next = Snapshot(T0, 5_000m);

        var status = await RunAsync();

        status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
        status.LastError.Should().BeNull();
        (await _sync.GetReportedAccountStateAsync(_account))!.MarginDebit.Should().Be(5_000m);
    }

    [Fact]
    public async Task ACancelledRead_Propagates_AndAnAccountTheCallerCannotSeeIsAbsent()
    {
        await SyncAsync(T0, 5_000m);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => _sync.GetMarginLoanHistoryAsync(All, Monday, Monday, _clock.Now, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        (await _sync.GetMarginLoanHistoryAsync((_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), Monday, Monday, _clock.Now))
            .Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task TheConditionHistoryPathIsUnchanged_AndBothRecordsUseTheSameLinkName()
    {
        await SyncAsync(T0, 5_000m);

        var link = (await _sync.GetReportedAccountStateAsync(_account))!;
        var name = link.LinkId is { } id ? id.ToString("N")
            : "unkeyed-" + Sha256Digest.ComputeUtf8($"alpaca\nPA-1\n{link.ConnectionId}\n{link.Environment}")[..32];
        ConditionFile().Should().Be(Path.Combine(_root, "account-condition-history", _account.ToString("N"), name + ".json"));
        LoanFile().Should().Be(Path.Combine(LoanRoot(), _account.ToString("N"), name, "2026-12.jsonl"));
        var record = (await File.ReadAllLinesAsync(LoanFile())).Should().ContainSingle().Subject;
        using var json = System.Text.Json.JsonDocument.Parse(record);
        File.Exists(Path.Combine(_root, json.RootElement.GetProperty("rawSnapshotFile").GetString()!)).Should().BeTrue();
    }

    // ---- Fixtures ----

    private static Task<IReadOnlySet<Guid>> All(IReadOnlyCollection<Guid> ids, CancellationToken _)
        => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet());

    private string LoanRoot() => Path.Combine(_root, "margin-loan-history");

    private string LoanFile() => Directory.GetFiles(LoanRoot(), "*.jsonl", SearchOption.AllDirectories).Should().ContainSingle().Subject;

    private string ConditionFile() => Directory
        .GetFiles(Path.Combine(_root, "account-condition-history"), "*.json", SearchOption.AllDirectories).Should().ContainSingle().Subject;

    private BrokeragePortfolioSyncService Service(IFundAccountService? funds = null)
    {
        var services = new ServiceCollection().AddSingleton<TimeProvider>(_clock);
        if (funds is not null)
            services.AddSingleton(funds);
        return new BrokeragePortfolioSyncService(
            new BrokeragePortfolioSyncOptions(_root, TimeSpan.FromMinutes(30), "alpaca"),
            catalogs: [], portfolioAdapters: [_adapter], activityAdapters: [new NoActivityAdapter()],
            services: services.BuildServiceProvider(), logger: NullLogger<BrokeragePortfolioSyncService>.Instance);
    }

    private Task<WorkstationBrokerageSyncStatusDto> RunAsync()
        => _sync.RunSyncAsync(_account, new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-1", "tests"));

    private async Task SyncAsync(DateTimeOffset at, decimal? loan, decimal? shortValue = 0m)
    {
        _clock.Now = at;
        _adapter.Next = Snapshot(at, loan, shortValue: shortValue);
        await RunAsync();
    }

    private async Task<MarginLoanAccountHistoryDto> ReadAsync(
        DateOnly? from = null, DateOnly? to = null, BrokeragePortfolioSyncService? service = null)
        => (await (service ?? _sync).GetMarginLoanHistoryAsync(All, from ?? Monday.AddDays(-30), to ?? Monday.AddDays(30), _clock.Now))
            .Accounts.Should().ContainSingle().Subject;

    private static BrokeragePortfolioSnapshotDto Snapshot(
        DateTimeOffset asOf, decimal? loan, string externalAccountId = "PA-1", decimal? shortValue = 0m)
        => new(
            new BrokerageExternalAccountDto("alpaca", externalAccountId, externalAccountId, "active", "USD", asOf),
            new BrokerageBalanceSnapshotDto(1_000m, 5_000m, 10_000m, "USD"),
            [],
            asOf,
            AccountSnapshot: new BrokerageAccountSnapshotDto("alpaca", externalAccountId, asOf, "USD", "active",
                BrokerageMarginRegime.RegulationT, Cash: 1_000m, Equity: 5_000m, BuyingPower: 10_000m,
                ShortMarketValue: shortValue, MarginLoan: loan),
            IsComplete: true);

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NoActivityAdapter : IBrokerageActivitySync
    {
        public string ProviderId => "alpaca";

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId, DateTimeOffset.UnixEpoch, [], [], []));
    }

    private sealed class ScriptedPortfolioAdapter : IBrokeragePortfolioSync
    {
        public BrokeragePortfolioSnapshotDto? Next { get; set; }

        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Next is { } snapshot
                ? Task.FromResult(snapshot)
                : Task.FromException<BrokeragePortfolioSnapshotDto>(new HttpRequestException("The broker did not answer."));
    }
}
