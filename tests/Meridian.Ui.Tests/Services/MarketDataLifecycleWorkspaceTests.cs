using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Storage.Lifecycle;
using Meridian.Ui.Services;
using Xunit;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// The desktop's view of the host market-data lifecycle (disposition preview, archive integrity,
/// verified retrieval, storage use). Unknown host state is never shown as an empty or verified
/// result, retrieval needs a preview of the selected archive and a reason, and the request names
/// the receipt the preview showed.
/// </summary>
public sealed class MarketDataLifecycleWorkspaceTests
{
    /// <summary>The host endpoint's serializer: web defaults with enum names.</summary>
    private static readonly JsonSerializerOptions HostWire = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static readonly MarketDataPartitionScope Scope = new("GLD", "Trade", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2));

    [Fact]
    public void Client_ReadsTheHostsWireFormat_IntoTheHostRecords()
    {
        var json = JsonSerializer.Serialize(IntegrityReport(), HostWire);

        var read = MarketDataLifecycleClient.Classify<MarketDataArchiveIntegrityReport>(true, 200, json);

        read.State.Should().Be(LifecycleReadState.Available);
        read.Value!.Items.Should().HaveCount(2);
        read.Value.Items.Select(static item => item.Status).Should().Equal(MarketDataArchiveIntegrityStatus.Verified, MarketDataArchiveIntegrityStatus.Altered);
        read.Value.Items[1].Scope.PeriodStart.Should().Be(new DateOnly(2024, 1, 2));
        read.Value.FailedTransitions.Should().ContainSingle().Which.SourceRetained.Should().BeTrue();
    }

    [Theory]
    [InlineData(403, LifecycleReadState.NotPermitted)]
    [InlineData(401, LifecycleReadState.NotPermitted)]
    [InlineData(503, LifecycleReadState.NotOffered)]
    [InlineData(404, LifecycleReadState.NotOffered)]
    [InlineData(409, LifecycleReadState.Unreadable)]
    [InlineData(400, LifecycleReadState.Failed)]
    [InlineData(500, LifecycleReadState.Failed)]
    public void Client_ClassifiesFailures_SoUnknownIsNeverEmpty(int status, LifecycleReadState expected)
    {
        var read = MarketDataLifecycleClient.Classify<MarketDataArchiveIntegrityReport>(false, status, "{\"detail\":\"log schema 9\"}");

        read.State.Should().Be(expected);
        read.Value.Should().BeNull();
        if (status == 409)
            read.Problem.Should().Be("log schema 9");
    }

    [Fact]
    public void Client_ReturnsTheHostsRetrievalResult_ForARefusal()
    {
        var refused = new MarketDataArchiveRetrievalResult(MarketDataArchiveRetrievalStatus.StalePreview, null, null, null, null,
            "The archive record changed.", Preview("tr-9", MarketDataArchiveRetrievalReadiness.AlreadyAvailable));

        var read = MarketDataLifecycleClient.ClassifyRetrieval(409, JsonSerializer.Serialize(refused, HostWire));

        read.State.Should().Be(LifecycleReadState.Available);
        read.Value!.Status.Should().Be(MarketDataArchiveRetrievalStatus.StalePreview);
        read.Value.Assessment.ReceiptId.Should().Be("tr-9");
        MarketDataLifecycleClient.ClassifyRetrieval(403, "{}").State.Should().Be(LifecycleReadState.NotPermitted);
        MarketDataLifecycleClient.ClassifyRetrieval(0, null, connectionError: true).State.Should().Be(LifecycleReadState.NotOffered);
    }

    [Fact]
    public async Task Refresh_ShowsProblemsFirst_AndOffersRetrievalOnlyForAVerifiedArchiveWhoseOriginalIsGone()
    {
        var api = new FakeApi { Integrity = Ok(IntegrityReport()) };
        var workspace = new MarketDataLifecycleWorkspace(api);

        await workspace.RefreshAsync();

        workspace.ArchiveHeadline.Should().Be("1 archived partition(s) no longer match what was archived.");
        workspace.ArchiveRows.Select(static row => row.StatusLabel).Should().Equal("Changed since archived", "Matches archived hash");
        workspace.ArchiveRows[0].CanOfferRetrieval.Should().BeFalse();
        workspace.ArchiveRows[1].CanOfferRetrieval.Should().BeTrue();
        workspace.FailedMigrations.Should().ContainSingle().Which.Should().Contain("original kept");

        workspace.SelectedArchive = workspace.ArchiveRows[0];
        workspace.PreviewRetrievalCommand.CanExecute(null).Should().BeFalse();
        workspace.SelectedArchive = workspace.ArchiveRows[1];
        workspace.PreviewRetrievalCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Retrieve_NeedsAPreviewOfTheSelectedArchiveAndAReason_AndNamesTheReviewedReceipt()
    {
        var api = new FakeApi
        {
            Integrity = Ok(IntegrityReport()),
            RetrievalPreview = Ok(Preview("tr-1", MarketDataArchiveRetrievalReadiness.Retrievable)),
            Retrieval = Ok(new MarketDataArchiveRetrievalResult(MarketDataArchiveRetrievalStatus.Retrieved, "rv-1",
                "hot/GLD/Trade/2024-01-02.jsonl", "aaa", 60, "The archive was kept.", Preview("tr-1", MarketDataArchiveRetrievalReadiness.Retrievable)))
        };
        var workspace = new MarketDataLifecycleWorkspace(api);
        await workspace.RefreshAsync();
        workspace.SelectedArchive = workspace.ArchiveRows.Single(static row => row.CanOfferRetrieval);

        workspace.RetrieveCommand.CanExecute(null).Should().BeFalse("no preview yet");
        await workspace.PreviewRetrievalCommand.ExecuteAsync(null);
        workspace.HasRetrievalPreview.Should().BeTrue();
        workspace.RetrievalPreviewText.Should().StartWith("Can be retrieved");
        workspace.RetrievalRouteText.Should().Be("From warm/GLD/Trade/2024-01-02.jsonl.gz to hot/GLD/Trade/2024-01-02.jsonl");
        workspace.RetrieveCommand.CanExecute(null).Should().BeFalse("a reason is required");
        api.RetrievalRequests.Should().BeEmpty();

        workspace.RetrievalReason = "  Re-run Q1 attribution ";
        workspace.RetrieveCommand.CanExecute(null).Should().BeTrue();
        await workspace.RetrieveCommand.ExecuteAsync(null);

        api.RetrievalRequests.Should().ContainSingle().Which.Should().Be(
            new MarketDataArchiveRetrievalRequest("GLD/Trade/2024-01-02.jsonl", "tr-1", "Re-run Q1 attribution"));
        workspace.RetrievalSucceeded.Should().BeTrue();
        workspace.RetrievalOutcomeText.Should().StartWith("Retrieved to hot/GLD/Trade/2024-01-02.jsonl").And.Contain("rv-1");
        workspace.HasRetrievalPreview.Should().BeFalse();
        api.IntegrityReads.Should().Be(2, "the archive check is re-read after a retrieval");
    }

    [Fact]
    public async Task ChangingTheSelection_DiscardsAPreviewOfAnotherArchive()
    {
        var report = IntegrityReport();
        report = report with
        {
            Items = [.. report.Items, report.Items[1] with { LogicalPath = "SLV/Trade/2024-01-02.jsonl", ReceiptId = "tr-3" }]
        };
        var api = new FakeApi { Integrity = Ok(report), RetrievalPreview = Ok(Preview("tr-1", MarketDataArchiveRetrievalReadiness.Retrievable)) };
        var workspace = new MarketDataLifecycleWorkspace(api);
        await workspace.RefreshAsync();
        workspace.SelectedArchive = workspace.ArchiveRows.First(static row => row.LogicalPath.StartsWith("GLD", StringComparison.Ordinal) && row.CanOfferRetrieval);
        await workspace.PreviewRetrievalCommand.ExecuteAsync(null);
        workspace.RetrievalReason = "audit";

        workspace.SelectedArchive = workspace.ArchiveRows.First(static row => row.LogicalPath.StartsWith("SLV", StringComparison.Ordinal));

        workspace.HasRetrievalPreview.Should().BeFalse();
        workspace.RetrieveCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task AStaleRefusal_ShowsTheHostsRefreshedAssessment_AndCannotBeResent()
    {
        var api = new FakeApi
        {
            Integrity = Ok(IntegrityReport()),
            RetrievalPreview = Ok(Preview("tr-1", MarketDataArchiveRetrievalReadiness.Retrievable)),
            Retrieval = Ok(new MarketDataArchiveRetrievalResult(MarketDataArchiveRetrievalStatus.StalePreview, null, null, null, null,
                "changed", Preview("tr-9", MarketDataArchiveRetrievalReadiness.AlreadyAvailable)))
        };
        var workspace = new MarketDataLifecycleWorkspace(api);
        await workspace.RefreshAsync();
        workspace.SelectedArchive = workspace.ArchiveRows.Single(static row => row.CanOfferRetrieval);
        await workspace.PreviewRetrievalCommand.ExecuteAsync(null);
        workspace.RetrievalReason = "audit";

        await workspace.RetrieveCommand.ExecuteAsync(null);

        workspace.RetrievalSucceeded.Should().BeFalse();
        workspace.RetrievalOutcomeText.Should().Contain("nothing was retrieved");
        workspace.RetrievalPreviewText.Should().StartWith("Already in place");
        workspace.RetrieveCommand.CanExecute(null).Should().BeFalse("the refreshed assessment does not allow retrieval");
    }

    [Fact]
    public async Task UnavailableHostState_IsSaidPlainly_NotShownAsEmpty()
    {
        var api = new FakeApi
        {
            Disposition = new LifecycleRead<MarketDataDispositionPreview>(LifecycleReadState.NotOffered, null, "The host does not offer market-data lifecycle services."),
            Integrity = new LifecycleRead<MarketDataArchiveIntegrityReport>(LifecycleReadState.Unreadable, null, "log schema 9"),
            Usage = new LifecycleRead<StorageUsageReport>(LifecycleReadState.NotPermitted, null, "needs permission")
        };
        var workspace = new MarketDataLifecycleWorkspace(api);

        await workspace.RefreshAsync();

        workspace.DispositionHeadline.Should().StartWith("The disposition preview is not available on this host");
        workspace.ArchiveHeadline.Should().Be("The archive check cannot be shown: log schema 9");
        workspace.UsageHeadline.Should().StartWith("The storage measurement is not permitted");
        workspace.ArchiveRows.Should().BeEmpty();
    }

    [Fact]
    public async Task DispositionPreview_PutsKeptFilesFirst_AndRejectsAnInvalidWhatIfPeriod()
    {
        var preview = new MarketDataDispositionPreview(
            DateTimeOffset.UtcNow,
            new MarketDataRetentionPolicyBasis(30, MarketDataRetentionPolicyAuthority.OperatorWhatIf, "30 days was entered for this preview."),
            DateTimeOffset.UtcNow.AddDays(-30), 3, null, 1, [], true, "fp", 2, false, 1, 100, 1, 200,
            [
                new MarketDataDispositionItem("SPY/Trade/2024-01-02.jsonl", 100, DateTimeOffset.UtcNow.AddDays(-400), Scope with { Symbol = "SPY" },
                    MarketDataDispositionDecision.Eligible, [], "Expired.", "f1"),
                new MarketDataDispositionItem("GLD/Trade/2024-01-02.jsonl", 200, DateTimeOffset.UtcNow.AddDays(-400), Scope,
                    MarketDataDispositionDecision.BlockedByPreservationHold, ["hold-gld"], "Held.", "f2")
            ],
            ["Preview only."]);
        var api = new FakeApi { Disposition = Ok(preview) };
        var workspace = new MarketDataLifecycleWorkspace(api) { WhatIfDaysText = "0" };

        await workspace.PreviewDispositionCommand.ExecuteAsync(null);
        workspace.DispositionHeadline.Should().StartWith("Enter a whole number of days");
        api.DispositionRequests.Should().BeEmpty();

        workspace.WhatIfDaysText = "30";
        await workspace.PreviewDispositionCommand.ExecuteAsync(null);

        api.DispositionRequests.Should().Equal(30);
        workspace.DispositionRows.Select(static row => row.DecisionLabel).Should().Equal("Kept: preservation hold", "Would be deleted");
        workspace.DispositionRows[0].References.Should().Be("hold-gld");
        workspace.DispositionHeadline.Should().StartWith("Retention would delete 1 file(s)");
        workspace.DispositionDetail.Should().EndWith("Preview only: nothing was deleted.");
    }

    [Fact]
    public async Task StorageUsage_ListsClassesWithFiles_WithShareAndMultiTierCopies()
    {
        var usage = new StorageUsageReport(DateTimeOffset.UtcNow, 4096, 4, false,
            [
                new StorageUsageClass(StoredInformationClass.MarketData, "md", 3072, 2, [new StorageUsageBucket("hot", 3072, 2)]),
                new StorageUsageClass(StoredInformationClass.FinancialAndOperationalRecords, "records", 1024, 2, [new StorageUsageBucket("ledger", 1024, 2)]),
                new StorageUsageClass(StoredInformationClass.WriteAheadLog, "wal", 0, 0, [])
            ],
            new MarketDataUsage(1, 1, 1024, [new StorageUsageBucket("Hot", 2048, 1)], [], [new StorageUsageBucket("Under 7 days", 3072, 2)], ["GLD/Trade/2024-01-02.jsonl"]),
            ["Read-only."]);
        var workspace = new MarketDataLifecycleWorkspace(new FakeApi { Usage = Ok(usage) });

        await workspace.MeasureUsageCommand.ExecuteAsync(null);

        workspace.UsageRows.Select(static row => row.Label).Should().Equal("Market data", "Financial and operational records");
        workspace.UsageRows[0].ShareText.Should().Be("75.0 %");
        workspace.UsageDetail.Should().Contain("1 stored in more than one tier");
        workspace.MarketDataBreakdown.Should().Contain(line => line.StartsWith("Tier Hot", StringComparison.Ordinal));
    }

    private static LifecycleRead<T> Ok<T>(T value) where T : class => new(LifecycleReadState.Available, value, null);

    private static MarketDataArchiveIntegrityReport IntegrityReport() => new(
        DateTimeOffset.UtcNow, 3, 2, 2, false, 1, 0, 1, 0, 0,
        [
            new MarketDataArchiveIntegrityItem("GLD/Trade/2024-01-02.jsonl", Scope, "Warm", "warm/GLD/Trade/2024-01-02.jsonl.gz", "tr-1",
                DateTimeOffset.UtcNow.AddDays(-2), "aaa", "aaa", false, MarketDataArchiveIntegrityStatus.Verified, "Matches."),
            new MarketDataArchiveIntegrityItem("SLV/Trade/2024-01-02.jsonl", Scope with { Symbol = "SLV" }, "Warm", "warm/SLV/Trade/2024-01-02.jsonl.gz", "tr-2",
                DateTimeOffset.UtcNow.AddDays(-1), "bbb", "ccc", false, MarketDataArchiveIntegrityStatus.Altered, "Changed.")
        ],
        [new MarketDataFailedTierTransition("USO/Trade/2024-01-02.jsonl", "hot/USO/Trade/2024-01-02.jsonl", "Warm", true, DateTimeOffset.UtcNow, "disk full")],
        ["Read-only."]);

    private static MarketDataArchiveRetrievalPreview Preview(string receiptId, MarketDataArchiveRetrievalReadiness readiness) => new(
        DateTimeOffset.UtcNow, "GLD/Trade/2024-01-02.jsonl", Scope, receiptId, DateTimeOffset.UtcNow.AddDays(-2), "Warm",
        "warm/GLD/Trade/2024-01-02.jsonl.gz", 40, "Hot", "hot/GLD/Trade/2024-01-02.jsonl", "aaa", "aaa", readiness,
        readiness == MarketDataArchiveRetrievalReadiness.Retrievable, "Explanation.", ["Retrieval copies the archive back."]);

    private sealed class FakeApi : IMarketDataLifecycleApi
    {
        public LifecycleRead<MarketDataDispositionPreview> Disposition { get; init; } =
            new(LifecycleReadState.NotOffered, null, "not set");
        public LifecycleRead<MarketDataArchiveIntegrityReport> Integrity { get; init; } =
            new(LifecycleReadState.NotOffered, null, "not set");
        public LifecycleRead<MarketDataArchiveRetrievalPreview> RetrievalPreview { get; init; } =
            new(LifecycleReadState.NotOffered, null, "not set");
        public LifecycleRead<MarketDataArchiveRetrievalResult> Retrieval { get; init; } =
            new(LifecycleReadState.NotOffered, null, "not set");
        public LifecycleRead<StorageUsageReport> Usage { get; init; } =
            new(LifecycleReadState.NotOffered, null, "not set");

        public List<int?> DispositionRequests { get; } = [];
        public List<MarketDataArchiveRetrievalRequest> RetrievalRequests { get; } = [];
        public int IntegrityReads { get; private set; }

        public Task<LifecycleRead<MarketDataDispositionPreview>> GetDispositionPreviewAsync(int? whatIfRetentionDays, CancellationToken ct = default)
        {
            DispositionRequests.Add(whatIfRetentionDays);
            return Task.FromResult(Disposition);
        }

        public Task<LifecycleRead<MarketDataArchiveIntegrityReport>> GetArchiveIntegrityAsync(CancellationToken ct = default)
        {
            IntegrityReads++;
            return Task.FromResult(Integrity);
        }

        public Task<LifecycleRead<MarketDataArchiveRetrievalPreview>> PreviewArchiveRetrievalAsync(string logicalPath, CancellationToken ct = default) =>
            Task.FromResult(RetrievalPreview);

        public Task<LifecycleRead<MarketDataArchiveRetrievalResult>> RetrieveArchiveAsync(MarketDataArchiveRetrievalRequest request, CancellationToken ct = default)
        {
            RetrievalRequests.Add(request);
            return Task.FromResult(Retrieval);
        }

        public Task<LifecycleRead<StorageUsageReport>> GetStorageUsageAsync(CancellationToken ct = default) => Task.FromResult(Usage);
    }
}
