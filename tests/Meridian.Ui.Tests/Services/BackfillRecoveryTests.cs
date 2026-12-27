using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Backfill;
using Meridian.Ui.Services;
using BackfillRequest = Meridian.Contracts.Api.BackfillRequest;
using BackfillService = Meridian.Ui.Services.BackfillService;

namespace Meridian.Ui.Tests.Services;

public sealed class BackfillRecoveryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"meridian-recovery-{Guid.NewGuid():N}");
    private static readonly DateTime From = new(2026, 4, 1);
    private static readonly DateTime To = new(2026, 4, 3);

    [Fact]
    public async Task RouteSelector_OptsIntoCompositeWithoutChangingAdapterDiscovery()
    {
        var paths = new List<string>();
        using var transport = new ApiClientService(new Factory((request, _) =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { new { name = "vendor", supportedGranularities = new[] { "5Min", "Daily" } } })
            });
        }));
        var api = new BackfillApiService(transport);
        await api.GetProvidersAsync();
        var result = await api.GetRequestProvidersAsync();
        result.Data.Should().ContainSingle().Which.SupportedGranularities.Should().Equal("5Min", "Daily");
        paths.Should().Equal(UiApiRoutes.BackfillProviders, $"{UiApiRoutes.BackfillProviders}?includeRoutes=true");
    }

    [Fact]
    public async Task CancelBeforeDispatch_StopsTheFirstScopedRequestWithoutPosting()
    {
        var sent = 0;
        using var transport = new ApiClientService(new Factory((_, _) =>
        {
            sent++;
            return Task.FromResult(Response(new BackfillResultDto()));
        }));
        var service = new BackfillService(new BackfillApiService(transport), new BackfillCheckpointService(_folder),
            () => ("company", "operator", false));
        service.ProgressUpdated += (_, update) =>
        {
            if (update.Progress?.Status == BackfillJobStatus.Running)
                service.Cancel();
        };
        await service.StartBackfillAsync(["AAA"], "sample", From, To);
        sent.Should().Be(0);
        service.CurrentProgress!.Status.Should().Be(BackfillJobStatus.Cancelled);
        (await service.GetResumableJobsAsync()).Should().ContainSingle().Which.GetRemainingSymbols().Should().Equal("AAA");
    }

    [Fact]
    public async Task QuickFill_SubmitsAnInclusiveDailyWindowAndCannotSucceedWithoutCoverage()
    {
        var submitted = new List<BackfillRequest>();
        using var transport = new ApiClientService(new Factory(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == UiApiRoutes.BackfillRun)
                submitted.Add((await request.Content!.ReadFromJsonAsync<BackfillRequest>(ct))!);
            return Response(new BackfillResultDto { Success = true, Symbols = ["A"], BarsWritten = 4 });
        }));
        var checkpoints = new BackfillCheckpointService(_folder);
        var api = new BackfillApiService(transport);
        var service = new BackfillService(api, checkpoints);
        await service.StartGapFillAsync(["A"], 3);
        service.CurrentProgress!.Status.Should().Be(BackfillJobStatus.Failed);
        var saved = (await checkpoints.GetResumableJobsAsync()).Should().ContainSingle().Subject;
        saved.GetRemainingSymbols().Should().Equal("A");
        (saved.ToDate - saved.FromDate).TotalDays.Should().Be(2);
        var draft = submitted.Should().ContainSingle().Subject;
        draft.ResumeFromCheckpoint.Should().BeTrue();
        draft.Granularity.Should().Be("Daily");
        draft.Provider.Should().Be("stooq");
        (await api.RunGapFillAsync(["A"], 3)).Should().BeNull();
        submitted.Should().HaveCount(2);
    }

    [Fact]
    public async Task Preview_UsesTheDraftScopeAndKeepsFilenameEvidenceSeparateFromCoverage()
    {
        var requests = new List<(string Path, BackfillRequest Body)>();
        using var transport = new ApiClientService(new Factory(async (request, ct) =>
        {
            requests.Add((request.RequestUri!.AbsolutePath, (await request.Content!.ReadFromJsonAsync<BackfillRequest>(ct))!));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "provider":"Sample","from":"2026-04-01","to":"2026-04-03",
                      "symbols":[
                        {"symbol":"AAA","estimatedBars":234,"existingData":{
                          "fileCount":2,"isComplete":true,"existingFrom":"2026-04-01","existingTo":"2026-04-03"}},
                        {"symbol":"BBB","estimatedBars":234,"existingData":{"fileCount":0}},
                        {"symbol":"CCC"}
                      ],
                      "quota":{"expectedRequests":7,"exceedsBudget":true,"modeledCost":{
                        "isComplete":true,"currency":"CAD","planName":"Demo","incrementalCharge":0.000125}}
                    }
                    """)
            };
        }));
        var api = new BackfillApiService(transport);
        var result = await api.PreviewAsync("sample", ["AAA", "bbb", "BBB", "CCC"], From, To, "5Min", true);
        var submitted = requests.Should().ContainSingle().Subject;
        submitted.Path.Should().Be(UiApiRoutes.BackfillRunPreview);
        submitted.Body.Granularity.Should().Be("5Min");
        submitted.Body.Symbols.Should().Equal("AAA", "bbb", "CCC");
        submitted.Body.From.Should().Be("2026-04-01");
        submitted.Body.To.Should().Be("2026-04-03");
        submitted.Body.ResumeFromCheckpoint.Should().BeTrue();
        result.Summary.Should().Contain("7 estimated requests").And.Contain("exceeds").And.Contain("CAD 0.000125");
        result.Rows[0].FileRange.Should().Be("2026-04-01 – 2026-04-03");
        result.Rows[0].EstimatedBars.Should().Be("234");
        result.Rows[1].FileRange.Should().Be("No matching files");
        result.Rows[2].FileCount.Should().Be("Unavailable");
        result.Guidance.Should().Contain("span gaps");
    }

    [Theory]
    [InlineData(true, true, "refuses usage")]
    [InlineData(false, false, "may exceed")]
    public async Task Preview_AProviderAllowanceCanBlockTheRunEvenWhenZeroIsModeled(
        bool exceeds, bool complete, string warning)
    {
        using var transport = new ApiClientService(new Factory((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    provider = "sample",
                    from = "2026-04-01",
                    to = "2026-04-03",
                    symbols = new[] { new { symbol = "AAA", estimatedBars = 3 } },
                    quota = new
                    {
                        exceedsBudget = false,
                        modeledCost = new
                        {
                            currency = "CAD",
                            incrementalCharge = 0,
                            isComplete = complete,
                            overageAllowed = false,
                            exceedsPlanAllowance = exceeds,
                            mayExceedPlanAllowance = true
                        }
                    }
                })
            })));
        var result = await new BackfillApiService(transport).PreviewAsync("sample", ["AAA"], From, To, "Daily", true);
        result.Summary.Should().Contain(warning).And.NotContain("CAD 0");
    }

    [Theory]
    [InlineData("OTHER", 200)]
    [InlineData("AAA", 206)]
    [InlineData("AAA", 403)]
    public async Task Preview_UnavailableOrUnmatchedRead_DoesNotManufactureMissingDays(string symbol, int status)
    {
        using var transport = new ApiClientService(new Factory((_, _) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = JsonContent.Create(new
                {
                    provider = "sample",
                    from = "2026-04-01",
                    to = "2026-04-03",
                    symbols = new[] { new { symbol, estimatedBars = 100 } }
                })
            })));
        var result = await new BackfillApiService(transport).PreviewAsync("sample", ["AAA"], From, To, "Daily", false);
        result.Rows.Should().BeEmpty();
        result.Guidance.Should().Contain("No download");
    }

    [Theory]
    [InlineData("5Min")]
    [InlineData("Daily")]
    [InlineData("Hourly")]
    public async Task InterruptedRequest_RestoresOriginalScopeAndIdentityAcrossRestart(string interval)
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submissions = new List<BackfillRequest>();
        using var transport = new ApiClientService(new Factory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get)
                return Response(new BackfillResultDto { Success = true, Symbols = ["OTHER"], BarsWritten = 999, CompletedUtc = DateTimeOffset.UtcNow });
            submissions.Add((await request.Content!.ReadFromJsonAsync<BackfillRequest>(ct))!);
            if (submissions.Count == 1)
            {
                firstStarted.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return Response(new BackfillResultDto
            {
                Success = true,
                Provider = "Sample",
                Symbols = ["BBB", "aaa"],
                BarsWritten = 52,
                From = DateOnly.FromDateTime(From),
                To = DateOnly.FromDateTime(To),
                SymbolValidationSignals = [
                    SymbolValidationSignal.Pass("bbb", 49, null, null),
                    SymbolValidationSignal.Pass("AAA", 3, null, null)
                ]
            });
        }));
        var api = new BackfillApiService(transport);
        var service = new BackfillService(api, checkpoints);
        var first = service.StartBackfillAsync(["AAA", "BBB"], "sample", From, To, interval);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var job = service.CurrentProgress!.JobId;
        (await service.PollBackendStatusAsync())!.BarsWritten.Should().Be(999);
        service.IsRunning.Should().BeTrue();
        service.CurrentProgress.DownloadedBars.Should().Be(0);
        var concurrent = () => service.ResumeBackfillAsync(job);
        await concurrent.Should().ThrowAsync<InvalidOperationException>();
        service.Cancel();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        service.CurrentProgress.Status.Should().Be(BackfillJobStatus.Cancelled);

        var restored = new BackfillCheckpointService(_folder);
        var retry = new BackfillService(api, restored);
        await retry.ResumeBackfillAsync(job);
        submissions.Should().HaveCount(2);
        submissions[0].ResumeFromCheckpoint.Should().BeFalse();
        submissions[1].Should().BeEquivalentTo(new BackfillRequest
        {
            From = "2026-04-01",
            To = "2026-04-03",
            Provider = "sample",
            Symbols = ["AAA", "BBB"],
            Granularity = interval,
            ResumeFromCheckpoint = true
        });
        retry.CurrentProgress!.JobId.Should().Be(job);
        retry.CurrentProgress.Status.Should().Be(BackfillJobStatus.Completed);
        retry.CurrentProgress.SymbolProgress!.Select(s => s.BarsDownloaded).Should().Equal(3, 49);
        (await restored.GetResumableJobsAsync()).Should().BeEmpty();
        var saved = (await restored.GetHistoryAsync()).Should().ContainSingle().Subject;
        saved.Granularity.Should().Be(interval);
        saved.TotalBarsDownloaded.Should().Be(52);
        saved.SymbolCheckpoints.Select(s => s.BarsDownloaded).Should().Equal(3, 49);
        var duplicate = () => retry.ResumeBackfillAsync(job);
        await duplicate.Should().ThrowAsync<InvalidOperationException>();
        submissions.Should().HaveCount(2);
    }

    [Fact]
    public async Task PartialCoverage_OnlyRetriesUnconfirmedRowsWithoutLosingEarlierEvidence()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var requests = new List<BackfillRequest>();
        using var transport = new ApiClientService(new Factory(async (request, ct) =>
        {
            requests.Add((await request.Content!.ReadFromJsonAsync<BackfillRequest>(ct))!);
            return requests.Count == 1
                ? Response(new BackfillResultDto
                {
                    Success = true,
                    Provider = "sample",
                    BarsWritten = 11,
                    SkippedSymbols = ["B", "C"],
                    From = DateOnly.FromDateTime(From),
                    To = DateOnly.FromDateTime(To),
                    Symbols = ["A", "B", "C", "D", "E"],
                    SymbolValidationSignals = [
                        SymbolValidationSignal.Pass("A", 11, null, null),
                        SymbolValidationSignal.PassSkipped("B", 123, DateOnly.FromDateTime(To)),
                        SymbolValidationSignal.Warn("C", null, null, "Checkpoint missing bar counts"),
                        SymbolValidationSignal.Warn("D", null, null, "Stale bars")
                    ]
                })
                : Response(new BackfillResultDto
                {
                    Success = true,
                    Provider = "sample",
                    BarsWritten = 6,
                    Symbols = ["C", "D", "E"],
                    From = DateOnly.FromDateTime(From),
                    To = DateOnly.FromDateTime(To),
                    SymbolValidationSignals = [
                        SymbolValidationSignal.Pass("C", 1, null, null),
                        SymbolValidationSignal.Pass("D", 2, null, null),
                        SymbolValidationSignal.Pass("E", 3, null, null)
                    ]
                });
        }));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints);
        await service.StartBackfillAsync(["A", "B", "C", "D", "E"], "sample", From, To, "15Min", true);
        service.CurrentProgress!.CompletedSymbols.Should().Be(2);
        service.CurrentProgress.Status.Should().Be(BackfillJobStatus.Failed);
        var saved = (await checkpoints.GetResumableJobsAsync()).Should().ContainSingle().Subject;
        saved.Status.Should().Be(CheckpointStatus.PartiallyCompleted);
        saved.SymbolCheckpoints[1].Status.Should().Be(SymbolCheckpointStatus.Skipped);
        saved.SymbolCheckpoints[2].ErrorMessage.Should().Contain("missing bar counts");
        saved.GetRemainingSymbols().Should().Equal("C", "D", "E");
        await checkpoints.UpdateSymbolProgressAsync(saved.JobId, "E", SymbolCheckpointStatus.Downloading, 0);
        await service.ResumeBackfillAsync(saved.JobId);
        requests[1].Symbols.Should().Equal("C", "D", "E");
        requests[1].Granularity.Should().Be("15Min");
        var completed = (await checkpoints.GetHistoryAsync()).Should().ContainSingle().Subject;
        completed.TotalBarsDownloaded.Should().Be(17);
        completed.ProgressPercent.Should().Be(100);
        completed.ErrorMessage.Should().BeNull();
        completed.Status.Should().Be(CheckpointStatus.Completed);
    }

    [Theory]
    [InlineData("signals")]
    [InlineData("http")]
    [InlineData("exception")]
    public async Task FailedRequest_RedactsDiagnosticsBeforeNotificationAndRecovery(string failure)
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        using var transport = new ApiClientService(new Factory((_, _) => failure switch
        {
            "http" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("Provider rejected apiKey=fixture-private-http")
            }),
            "exception" => throw new HttpRequestException("Authorization: Bearer fixture-private-auth"),
            _ => Task.FromResult(Response(new BackfillResultDto
            {
                Success = false,
                Provider = "sample",
                Error = "Fetch failed: token=fixture-private-token",
                Symbols = ["AAA"],
                From = DateOnly.FromDateTime(From),
                To = DateOnly.FromDateTime(To),
                SymbolValidationSignals = [SymbolValidationSignal.Fail("AAA", null, null,
                    "Provider denied https://example.invalid/data?api_key=fixture-private-key")]
            }))
        }));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints);
        var terminal = new List<Meridian.Ui.Services.BackfillCompletedEventArgs>();
        service.BackfillCompleted += (_, e) => terminal.Add(e);

        await service.StartBackfillAsync(["AAA"], "sample", From, To);

        var receipt = terminal.Should().ContainSingle().Subject;
        receipt.Success.Should().BeFalse();
        receipt.Error!.Message.Should().Contain("[REDACTED]").And.NotContain("fixture-private");
        if (failure == "signals")
            receipt.Progress!.SymbolProgress!.Single().ErrorMessage.Should().Contain("[REDACTED]").And.NotContain("fixture-private");

        var contents = await File.ReadAllTextAsync(Directory.GetFiles(_folder, "*.json").Single());
        contents.Should().Contain("[REDACTED]").And.NotContain("fixture-private");
        var saved = (await checkpoints.GetHistoryAsync()).Should().ContainSingle().Subject;
        saved.GetRemainingSymbols().Should().Equal("AAA");
    }

    [Fact]
    public void LegacyCheckpoint_RedactsProviderMessagesWhenReopened()
    {
        var restored = JsonSerializer.Deserialize<BackfillCheckpoint>(
            """{"errorMessage":"token=fixture-private-job","symbolCheckpoints":[{"errorMessage":"secret=fixture-private-row"}]}""");
        restored!.ErrorMessage.Should().Be("token=[REDACTED]");
        restored.SymbolCheckpoints.Single().ErrorMessage.Should().Be("secret=[REDACTED]");
    }

    [Fact]
    public async Task FailedFlushAndConflictingSignals_DoNotManufactureCoverage()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        using var transport = new ApiClientService(new Factory((_, _) => Task.FromResult(Response(new BackfillResultDto
        {
            Success = false,
            Provider = "sample",
            BarsWritten = 100,
            Error = "Flush failed",
            Symbols = ["A", "B", "C", "D"],
            From = DateOnly.FromDateTime(From),
            To = DateOnly.FromDateTime(To),
            SymbolValidationSignals = [
                SymbolValidationSignal.Pass("A", 45, null, null),
                SymbolValidationSignal.Pass("B", 55, null, null),
                SymbolValidationSignal.Fail("C", null, null, "Unavailable"),
                SymbolValidationSignal.Pass("D", 8, null, null),
                SymbolValidationSignal.Fail("d", null, null, "Conflict")
            ],
            BatchReceipts = [new BackfillBatchReceipt("rev", "sample", "sample", "bars", "B", "Daily",
                DateOnly.FromDateTime(From), DateOnly.FromDateTime(To), "Complete", 55, "hash", null, null, []),
                new BackfillBatchReceipt("other", "sample", "sample", "bars", "A", "5Min",
                    DateOnly.FromDateTime(From), DateOnly.FromDateTime(To), "Complete", 45, "hash", null, null, [])]
        }))));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints);
        await service.StartBackfillAsync(["A", "B", "C", "D"], "sample", From, To);
        var saved = (await checkpoints.GetHistoryAsync()).Should().ContainSingle().Subject;
        saved.ErrorMessage.Should().Be("Flush failed");
        saved.GetRemainingSymbols().Should().Equal("A", "C", "D");
        saved.TotalBarsDownloaded.Should().Be(100);
        saved.SymbolCheckpoints.Single(s => s.Symbol == "B").BarsDownloaded.Should().Be(55);
        saved.FailedCount.Should().Be(1);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(1, null)]
    [InlineData(1, "42")]
    [InlineData(1, "_-_")]
    [InlineData(2, "Daily")]
    public async Task LegacyOrUnsupportedRequest_RemainsVisibleWithoutSubmittingAnAssumedInterval(int? version, string? interval)
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var checkpoint = await checkpoints.CreateCheckpointAsync("old", "sample", ["A"], From, To);
        checkpoint.RequestVersion = version;
        checkpoint.Granularity = interval;
        await File.WriteAllTextAsync(Path.Combine(_folder, "old.json"), JsonSerializer.Serialize(checkpoint));
        var called = false;
        using var transport = new ApiClientService(new Factory((_, _) =>
        {
            called = true;
            throw new InvalidOperationException("Unexpected submission");
        }));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints);
        var retry = () => service.ResumeBackfillAsync("old");
        await retry.Should().ThrowAsync<InvalidOperationException>().WithMessage("*interval*");
        called.Should().BeFalse();
        (await checkpoints.GetResumableJobsAsync()).Should().ContainSingle().Which.ResumeBlockReason.Should().NotBeNull();
        (await checkpoints.GetHistoryAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task MalformedOrMisdirectedFiles_DoNotPreventOtherRequestsFromLoading()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var original = await checkpoints.CreateCheckpointAsync("ok", "sample", ["A"], From, To, "4Hour", "host");
        await File.WriteAllTextAsync(Path.Combine(_folder, "copy.json"), JsonSerializer.Serialize(original));
        await File.WriteAllTextAsync(Path.Combine(_folder, "bad.json"), """{"jobId":"bad","symbolCheckpoints":[null]}""");
        (await checkpoints.GetHistoryAsync()).Should().ContainSingle().Which.JobId.Should().Be("ok");
        (await checkpoints.LoadCheckpointAsync("copy")).Should().BeNull();
        (await checkpoints.LoadCheckpointAsync("bad")).Should().BeNull();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var history = () => checkpoints.GetResumableJobsAsync(cancelled.Token);
        await history.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task RevalidatedRowsAreNotCountedAsNewWritesAndLargeHostCountsArePreserved()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var writes = new Queue<long>([0, (long)int.MaxValue + 27]);
        using var transport = new ApiClientService(new Factory((_, _) => Task.FromResult(Response(new BackfillResultDto
        {
            Success = true,
            Provider = "sample",
            Symbols = ["A"],
            BarsWritten = writes.Dequeue(),
            From = DateOnly.FromDateTime(From),
            To = DateOnly.FromDateTime(To),
            SymbolValidationSignals = [SymbolValidationSignal.Pass("A", 50, null, null)]
        }))));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints);
        await service.StartBackfillAsync(["A"], "sample", From, To);
        var first = (await checkpoints.GetHistoryAsync()).Should().ContainSingle().Subject;
        first.TotalBarsDownloaded.Should().Be(0);
        first.SymbolCheckpoints.Single().BarsDownloaded.Should().Be(50);
        await service.StartBackfillAsync(["A"], "sample", From, To);
        service.CurrentProgress!.DownloadedBars.Should().Be((long)int.MaxValue + 27);
    }

    [Theory]
    [InlineData("other", "A", 0, 0, true)]
    [InlineData("sample", "B", 0, 0, true)]
    [InlineData("sample", "A", -1, 0, true)]
    [InlineData("sample", "A", 0, 1, true)]
    [InlineData(null, "A", 0, 0, true)]
    [InlineData("other", "A", 0, 0, false)]
    public async Task ReceiptOutsideTheSubmittedScope_CannotAdvanceEvenPassingSymbols(
        string? provider, string symbol, int startOffset, int endOffset, bool success)
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        using var transport = new ApiClientService(new Factory((_, _) => Task.FromResult(Response(new BackfillResultDto
        {
            Provider = provider,
            Symbols = [symbol],
            BarsWritten = 10,
            Success = success,
            From = DateOnly.FromDateTime(From).AddDays(startOffset),
            To = DateOnly.FromDateTime(To).AddDays(endOffset),
            SymbolValidationSignals = [SymbolValidationSignal.Pass("A", 10, null, null)],
            BatchReceipts = [new BackfillBatchReceipt("rev", provider ?? "sample", "sample", "bars", "A", "Daily",
                DateOnly.FromDateTime(From), DateOnly.FromDateTime(To), "Complete", 10, "hash", null, null, [])]
        }))));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints);
        await service.StartBackfillAsync(["A"], "sample", From, To);
        var saved = (await checkpoints.GetResumableJobsAsync()).Should().ContainSingle().Subject;
        saved.GetRemainingSymbols().Should().Equal("A");
        saved.TotalBarsDownloaded.Should().Be(0);
        saved.ErrorMessage.Should().Contain("submitted provider");
        service.CurrentProgress!.CompletedSymbols.Should().Be(0);
    }

    [Fact]
    public async Task Recovery_RequiresTheOriginalCompanyAndOperatorAndDoesNotLeakTheirNames()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var sends = 0;
        using var transport = new ApiClientService(new Factory((_, _) =>
        {
            sends++;
            return Task.FromResult(Response(new BackfillResultDto { Success = true, Symbols = ["AAA"] }));
        }));
        var api = new BackfillApiService(transport);
        (string? Company, string Actor, bool Development)? identity = ("company-a", "operator-a", false);
        var service = new BackfillService(api, checkpoints, () => identity);
        await service.StartBackfillAsync(["AAA"], "sample", From, To);
        var job = (await service.GetResumableJobsAsync()).Should().ContainSingle().Which;
        var stored = await File.ReadAllTextAsync(Path.Combine(_folder, job.JobId + ".json"));
        stored.Should().NotContain("company-a").And.NotContain("operator-a");
        job.OperatorKey.Should().NotBeNullOrWhiteSpace();

        foreach (var other in new[] { ("company-b", "operator-a", false), ("company-a", "operator-b", false), ("company-a", "operator-a", true) })
        {
            identity = other;
            service.CurrentProgress.Should().BeNull();
            service.CurrentRequestScope.Should().BeNull();
            (await service.GetResumableJobsAsync()).Should().BeEmpty();
            (await service.GetCheckpointHistoryAsync()).Should().BeEmpty();
            var replay = () => service.ResumeBackfillAsync(job.JobId);
            await replay.Should().ThrowAsync<InvalidOperationException>().WithMessage("*original operator*");
        }
        identity = null;
        var unsigned = () => service.StartBackfillAsync(["BBB"], "sample", From, To);
        await unsigned.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Sign in*");
        var unscoped = new BackfillService(api, checkpoints);
        (await unscoped.GetResumableJobsAsync()).Should().BeEmpty();
        var bypass = () => unscoped.ResumeBackfillAsync(job.JobId);
        await bypass.Should().ThrowAsync<InvalidOperationException>().WithMessage("*original operator*");
        sends.Should().Be(1);
        identity = ("company-a", "operator-a", false);
        var restarted = new BackfillService(api, new BackfillCheckpointService(_folder), () => identity);
        await restarted.ResumeBackfillAsync(job.JobId);
        sends.Should().Be(2);
    }

    [Fact]
    public async Task ScopeChangeDuringAnAttempt_WithholdsTheResultAndKeepsTheOriginalRecoveryRecord()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var actor = "original";
        using var transport = new ApiClientService(new Factory((_, _) =>
        {
            actor = "other";
            return Task.FromResult(Response(new BackfillResultDto { Success = true, Symbols = ["AAA"] }));
        }));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints, () => ("co", actor, false));
        var callback = false;
        BackfillCompletedEventArgs? completed = null;
        service.BackfillCompleted += (_, args) => completed = args;
        await service.StartBackfillAsync(["AAA"], "sample", From, To, progressCallback: _ => callback = true);
        callback.Should().BeFalse();
        completed.Should().NotBeNull();
        completed!.Progress.Should().BeNull();
        completed.Error.Should().BeNull();
        service.CurrentProgress.Should().BeNull();
        (await service.GetResumableJobsAsync()).Should().BeEmpty();
        actor = "original";
        (await service.GetResumableJobsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task ChangingHosts_BlocksResumeAndStaleSessionDispatch()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        var sends = 0;
        using var transport = new ApiClientService(new Factory((_, _) =>
        {
            sends++;
            return Task.FromResult(Response(new BackfillResultDto { Success = true, Symbols = ["AAA"] }));
        }));
        var api = new BackfillApiService(transport);
        var service = new BackfillService(api, checkpoints);
        transport.Configure("https://original.test/deployment");
        var original = transport.Configuration;
        await service.StartBackfillAsync(["AAA"], "sample", From, To);
        service.CurrentRequestScope.Should().Be(new BackfillService.RequestScope(From, To, "Daily", false));
        var job = (await checkpoints.GetResumableJobsAsync()).Should().ContainSingle().Subject;
        (await File.ReadAllTextAsync(Path.Combine(_folder, job.JobId + ".json"))).Should().NotContain("original.test");
        transport.Configure("https://second.test/deployment");
        service.CurrentRequestScope.Should().BeNull();
        var retry = () => service.ResumeBackfillAsync(job.JobId);
        await retry.Should().ThrowAsync<InvalidOperationException>().WithMessage("*host*");
        var stale = await api.RunAtHostAsync(original, "sample", ["AAA"], null, null, "Daily", true, CancellationToken.None);
        stale!.Success.Should().BeFalse();
        stale.Error.Should().Contain("host changed");
        sends.Should().Be(1);
    }

    [Fact]
    public async Task MissingRecoveryFile_DoesNotLoseResponseOrTerminalEvent()
    {
        var checkpoints = new BackfillCheckpointService(_folder);
        using var transport = new ApiClientService(new Factory((_, _) =>
        {
            File.Delete(Directory.GetFiles(_folder, "*.json").Single());
            return Task.FromResult(Response(new BackfillResultDto
            {
                Success = true,
                Provider = "sample",
                Symbols = ["AAA"],
                BarsWritten = 15,
                From = DateOnly.FromDateTime(From),
                To = DateOnly.FromDateTime(To),
                SymbolValidationSignals = [SymbolValidationSignal.Pass("AAA", 15, null, null)]
            }));
        }));
        var service = new BackfillService(new BackfillApiService(transport), checkpoints);
        var terminal = new List<Meridian.Ui.Services.BackfillCompletedEventArgs>();
        service.BackfillCompleted += (_, e) => terminal.Add(e);
        await service.StartBackfillAsync(["AAA"], "sample", From, To);
        var receipt = terminal.Should().ContainSingle().Subject;
        receipt.Success.Should().BeFalse();
        receipt.Error!.Message.Should().Contain("recovery file");
        receipt.Progress!.CompletedSymbols.Should().Be(1);
        receipt.Progress.DownloadedBars.Should().Be(15);
    }

    [Fact]
    public void HostSummary_RequiresOnePassPerSymbol()
    {
        var result = new BackfillResultDto { Success = true, Symbols = ["AAA"] };
        BackfillResultEvidence.HasPassedHostChecks(result).Should().BeFalse();
        result.SymbolValidationSignals = [SymbolValidationSignal.Warn("AAA", null, null, "Unknown coverage")];
        BackfillResultEvidence.HasPassedHostChecks(result).Should().BeFalse();
        result.SymbolValidationSignals = [SymbolValidationSignal.Pass("AAA", 1, null, null)];
        BackfillResultEvidence.HasPassedHostChecks(result).Should().BeTrue();
        result.Success = false;
        BackfillResultEvidence.HasPassedHostChecks(result).Should().BeFalse();
    }

    private static HttpResponseMessage Response(BackfillResultDto body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private sealed class Factory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(send));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }
}
