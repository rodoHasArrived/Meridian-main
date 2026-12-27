using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Application.SecurityMaster;

public sealed class SecurityMasterImportServiceTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-id")]
    [InlineData("invalid-version")]
    public async Task ImportAsync_UnusableConfirmationPreservesRequestedIdentityForReview(string response)
    {
        var service = Substitute.For<ISecurityMasterService>();
        var requested = Guid.Empty;
        service.CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            requested = call.Arg<CreateSecurityRequest>().SecurityId;
            return Task.FromResult<SecurityDetailDto>(response switch
            {
                "missing" => null!,
                "wrong-id" => CreateSecurityDetail(Guid.NewGuid()),
                _ => CreateSecurityDetail(requested) with { Version = 0 }
            });
        });

        var result = await CreateImportService(service).ImportAsync(BuildJson(), ".json", "test.operator");
        result.Imported.Should().Be(0);
        result.Failed.Should().Be(1);
        requested.Should().NotBeEmpty();
        result.Rows.Should().ContainSingle().Which.Should().Be(
            new SecurityMasterImportRowReceipt(1, SecurityMasterImportOutcome.Unconfirmed, requested));
    }

    [Fact]
    public async Task ImportAsync_DuringAndAfterRun_UpdatesIngestStatusSnapshot()
    {
        var securityMasterService = new BlockingSecurityMasterService();
        var conflictService = Substitute.For<ISecurityMasterConflictService>();
        conflictService.GetOpenConflictsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SecurityMasterConflict>>(Array.Empty<SecurityMasterConflict>()));

        var importService = new SecurityMasterImportService(
            securityMasterService,
            new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance,
            conflictService);
        var statusService = (ISecurityMasterIngestStatusService)importService;

        var importTask = importService.ImportAsync(BuildJson(), ".json", "test.operator", ct: CancellationToken.None);

        await securityMasterService.Started.WaitAsync(TimeSpan.FromSeconds(5));

        var activeSnapshot = statusService.GetSnapshot();
        activeSnapshot.ActiveImport.Should().NotBeNull();
        activeSnapshot.ActiveImport!.FileExtension.Should().Be(".json");
        activeSnapshot.ActiveImport.Total.Should().Be(1);
        activeSnapshot.ActiveImport.Processed.Should().Be(0);
        activeSnapshot.ActiveImport.Imported.Should().Be(0);
        activeSnapshot.ActiveImport.Skipped.Should().Be(0);
        activeSnapshot.ActiveImport.Failed.Should().Be(0);
        activeSnapshot.LastCompleted.Should().BeNull();

        securityMasterService.Release();
        var result = await importTask;

        result.Imported.Should().Be(1);
        result.Failed.Should().Be(0);
        result.Skipped.Should().Be(0);

        var completedSnapshot = statusService.GetSnapshot();
        completedSnapshot.ActiveImport.Should().BeNull();
        completedSnapshot.LastCompleted.Should().NotBeNull();
        completedSnapshot.LastCompleted!.FileExtension.Should().Be(".json");
        completedSnapshot.LastCompleted.Total.Should().Be(1);
        completedSnapshot.LastCompleted.Processed.Should().Be(1);
        completedSnapshot.LastCompleted.Imported.Should().Be(1);
        completedSnapshot.LastCompleted.Skipped.Should().Be(0);
        completedSnapshot.LastCompleted.Failed.Should().Be(0);
        completedSnapshot.LastCompleted.ConflictsDetected.Should().BeNull();
        result.Rows.Single().ConflictIds.Should().BeNull();
        completedSnapshot.LastCompleted.ErrorCount.Should().Be(0);
        completedSnapshot.LastCompleted.CompletedAtUtc.Should().BeOnOrAfter(completedSnapshot.LastCompleted.StartedAtUtc);
    }

    /// <summary>
    /// Re-importing a mastered security fails the create at stream version 0. That is a skip, but its
    /// message says "Security stream version conflict" — containing neither "already exists" nor
    /// "duplicate" — so the old message-substring classification counted it as a hard failure.
    /// </summary>
    [Fact]
    public async Task ImportAsync_CountsAnAlreadyMasteredSecurityAsSkipped_NotFailed()
    {
        var service = new ThrowingSecurityMasterService(
            _ => new SecurityMasterStreamVersionConflictException(Guid.NewGuid(), expectedVersion: 0, currentVersion: 3));

        var result = await CreateImportService(service)
            .ImportAsync(BuildJson(), ".json", "test.operator", ct: CancellationToken.None);

        result.Skipped.Should().Be(1);
        result.Rows.Should().ContainSingle(row => row.Outcome == SecurityMasterImportOutcome.AlreadyMastered);
        result.Failed.Should().Be(0);
        result.Errors.Should().BeEmpty();
    }

    /// <summary>
    /// The mirror of the above: an unrelated failure whose text merely contains "duplicate" is a
    /// real failure. Message text is not the contract.
    /// </summary>
    [Fact]
    public async Task ImportAsync_CountsAnUnrelatedFailureAsFailed_EvenWhenItsMessageSaysDuplicate()
    {
        var service = new ThrowingSecurityMasterService(
            _ => new InvalidOperationException("Upstream feed returned a duplicate payload checksum."));

        var result = await CreateImportService(service)
            .ImportAsync(BuildJson(), ".json", "test.operator", ct: CancellationToken.None);

        result.Failed.Should().Be(1);
        result.UnconfirmedWrites.Should().Be(1);
        result.Rows.Should().ContainSingle(row => row.Outcome == SecurityMasterImportOutcome.Unconfirmed);
        result.Skipped.Should().Be(0);
        result.Errors.Should().ContainSingle().Which.Should().Contain("unconfirmed").And.NotContain("checksum");
    }

    /// <summary>
    /// Cancellation is not an import outcome. Swallowing it into the failure tally reported a
    /// partial import as a completed one, with failures the operator never caused.
    /// </summary>
    [Fact]
    public async Task ImportAsync_PropagatesCancellation_RatherThanCountingItAsAFailedRow()
    {
        using var cts = new CancellationTokenSource();
        var service = new ThrowingSecurityMasterService(_ =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        });

        var import = async () => await CreateImportService(service)
            .ImportAsync(BuildJson(), ".json", "test.operator", ct: cts.Token);

        await import.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ImportAsync_JsonImport_ReplacesFileAuthorityWithOneServerIngestStamp()
    {
        var forgedAt = new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);
        var forgedValidTo = forgedAt.AddYears(20);
        var requests = new List<CreateSecurityRequest>
        {
            CreateForgedRequest("FORGE-A", forgedAt, forgedValidTo),
            CreateForgedRequest("FORGE-B", forgedAt.AddDays(1), forgedValidTo.AddDays(1))
        };
        var fileContent = JsonSerializer.Serialize(
            requests,
            SecurityMasterJsonContext.Default.ListCreateSecurityRequest);
        var recordingService = new RecordingSecurityMasterService();
        var beforeImport = DateTimeOffset.UtcNow;

        var result = await CreateImportService(recordingService)
            .ImportAsync(fileContent, ".json", "authenticated.operator", ct: CancellationToken.None);

        var afterImport = DateTimeOffset.UtcNow;
        result.Imported.Should().Be(2);
        recordingService.Requests.Should().HaveCount(2);

        var authorityTimestamp = recordingService.Requests[0].EffectiveFrom;
        authorityTimestamp.Should().BeOnOrAfter(beforeImport);
        authorityTimestamp.Should().BeOnOrBefore(afterImport);
        recordingService.Requests.Should().OnlyContain(request =>
            request.EffectiveFrom == authorityTimestamp
            && request.SourceSystem == "SecurityMasterImport"
            && request.UpdatedBy == "authenticated.operator"
            && request.SourceRecordId == null
            && request.Reason == "Bulk import through Security Master import workflow");

        recordingService.Requests
            .SelectMany(static request => request.Identifiers)
            .Should().OnlyContain(identifier =>
                identifier.ValidFrom == authorityTimestamp
                && identifier.ValidTo == null
                && identifier.Provider == null
                && identifier.NormalizedValue == null
                && identifier.NormalizedProvider == null);
    }

    [Fact]
    public async Task ImportAsync_CsvImport_UsesOneServerIngestStampForEveryRowAndIdentifier()
    {
        const string fileContent =
            "Ticker,Name,AssetClass,Currency,Exchange,ISIN,CUSIP,FIGI\n"
            + "ONE,Security One,Equity,USD,XNAS,US0000000001,000000001,BBG000000001\n"
            + "TWO,Security Two,Equity,USD,XNYS,US0000000002,000000002,BBG000000002";
        var recordingService = new RecordingSecurityMasterService();
        var beforeImport = DateTimeOffset.UtcNow;

        var result = await CreateImportService(recordingService)
            .ImportAsync(fileContent, ".csv", "authenticated.operator", ct: CancellationToken.None);

        var afterImport = DateTimeOffset.UtcNow;
        result.Imported.Should().Be(2);
        recordingService.Requests.Should().HaveCount(2);

        var authorityTimestamp = recordingService.Requests[0].EffectiveFrom;
        authorityTimestamp.Should().BeOnOrAfter(beforeImport);
        authorityTimestamp.Should().BeOnOrBefore(afterImport);
        recordingService.Requests.Should().OnlyContain(request =>
            request.EffectiveFrom == authorityTimestamp
            && request.SourceSystem == "SecurityMasterImport"
            && request.UpdatedBy == "authenticated.operator"
            && request.SourceRecordId == null
            && request.Reason == "Bulk import through Security Master import workflow");
        recordingService.Requests
            .SelectMany(static request => request.Identifiers)
            .Should().OnlyContain(identifier =>
                identifier.ValidFrom == authorityTimestamp
                && identifier.ValidTo == null
                && identifier.Provider == null
                && identifier.NormalizedValue == null
                && identifier.NormalizedProvider == null);
    }

    [Fact]
    public async Task MixedCsv_ProcessedCountIncludesRejectedSourceLinesAndProgressMatchesResult()
    {
        const string file = """
            Ticker,Name,AssetClass,Currency
            JP,Japan,Equity,JPY

            BLANK,Unknown currency,Equity,
            US,US issuer,Equity,USD
            NONAME,,Equity,USD
            """;
        var writes = new RecordingSecurityMasterService();
        var service = CreateImportService(writes);
        var progress = Substitute.For<IProgress<SecurityMasterImportProgress>>();

        var result = await service.ImportAsync(file, " .CSV ", "operator", progress);

        result.HasFailures.Should().BeTrue();
        result.FileError.Should().BeNull();
        result.Errors.Should().Equal("Row 4: Missing required field 'Currency'", "Row 6: Missing required field 'Name'");
        result.Imported.Should().Be(2);
        result.Skipped.Should().Be(0);
        result.Failed.Should().Be(2);
        writes.Requests.Select(request => request.CommonTerms.GetProperty("currency").GetString())
            .Should().Equal("JPY", "USD");
        service.GetSnapshot().LastCompleted.Should().BeEquivalentTo(new { Total = 4, Processed = 4, Imported = 2, Failed = 2 });
        progress.Received().Report(new SecurityMasterImportProgress(4, 4, 2, 2));
        result.Rows.Select(r => r.SourceRowNumber).Should().Equal(2, 4, 5, 6);
        result.Rows.Select(r => r.Outcome).Should().Equal(SecurityMasterImportOutcome.Created,
            SecurityMasterImportOutcome.InvalidRow, SecurityMasterImportOutcome.Created, SecurityMasterImportOutcome.InvalidRow);
        result.UnconfirmedWrites.Should().Be(0);
    }

    [Theory]
    [InlineData("[", "json")]
    [InlineData("null", "json")]
    [InlineData("anything", "xml")]
    public async Task FileRefusal_CountsNoRowsAndReachesCompletedSnapshot(string content, string extension)
    {
        var writes = new RecordingSecurityMasterService();
        var service = CreateImportService(writes);

        var result = await service.ImportAsync(content, extension, "operator");

        result.HasFailures.Should().BeTrue();
        result.FileError.Should().NotBeNullOrWhiteSpace();
        result.Errors.Should().Equal(result.FileError);
        result.Failed.Should().Be(0);
        writes.Requests.Should().BeEmpty();
        service.GetSnapshot().LastCompleted.Should().BeEquivalentTo(new { Total = 0, Processed = 0, FileError = "Import file refused. See the import result for details." });
    }

    [Fact]
    public async Task UnconfiguredImport_ReportsFileRefusalInResultAndStatusWithoutCountingARow()
    {
        var service = new NullSecurityMasterImportService();
        var result = await service.ImportAsync("[]", ".json", "operator");

        result.HasFailures.Should().BeTrue();
        result.FileError.Should().Contain("not configured");
        result.Failed.Should().Be(0);
        service.GetSnapshot().LastCompleted.Should().BeEquivalentTo(new { Total = 0, Processed = 0, FileError = "Import file refused. See the import result for details." });
    }

    [Fact]
    public async Task CancelAfterFirstWrite_LeavesPreviousCompletedStatusAndClearsActiveProgress()
    {
        using var cts = new CancellationTokenSource();
        var secondRowReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committedTickers = new List<string>();
        var writes = Substitute.For<ISecurityMasterService>();
        writes.CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<CreateSecurityRequest>();
                var ticker = request.Identifiers.Single().Value;
                if (ticker == "SECOND")
                {
                    secondRowReached.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                }
                committedTickers.Add(ticker);
                return CreateSecurityDetail(request.SecurityId);
            });
        var service = CreateImportService(writes);
        var empty = await service.ImportAsync("[]", "json", "operator");
        empty.HasFailures.Should().BeFalse();
        var prior = service.GetSnapshot().LastCompleted;
        const string file = "Ticker,Name,AssetClass,Currency\nFIRST,First,Equity,JPY\nSECOND,Second,Equity,USD\nTHIRD,Third,Equity,GBP";
        var importing = service.ImportAsync(file, "csv", "operator", ct: cts.Token);
        await secondRowReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        service.GetSnapshot().ActiveImport.Should().BeEquivalentTo(new { Total = 3, Processed = 1, Imported = 1 });
        cts.Cancel();

        var cancelled = await Assert.ThrowsAsync<SecurityMasterImportInterruptedException>(() => importing);
        committedTickers.Should().Equal("FIRST");
        service.GetSnapshot().ActiveImport.Should().BeNull();
        service.GetSnapshot().LastCompleted.Should().Be(prior);
        var interrupted = service.GetSnapshot().LastInterrupted!;
        cancelled.Receipt.Should().BeSameAs(interrupted);
        interrupted.Imported.Should().Be(1);
        interrupted.Rows.Select(r => r.Outcome).Should().Equal(SecurityMasterImportOutcome.Created, SecurityMasterImportOutcome.Unconfirmed);
        interrupted.Rows.Select(r => r.SourceRowNumber).Should().Equal(2, 3);
        interrupted.NextUnattemptedSourceRow.Should().Be(4);
        interrupted.FileContentSha256.Should().Be(Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(file));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ConflictOutage_IdentifiesWhetherAnyWriteWasSubmitted(bool failBefore, bool transportTimeout)
    {
        var writes = new RecordingSecurityMasterService();
        var conflicts = Substitute.For<ISecurityMasterConflictService>();
        var reads = 0;
        conflicts.GetOpenConflictsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            ++reads == (failBefore ? 1 : 2)
                ? Task.FromException<IReadOnlyList<SecurityMasterConflict>>(transportTimeout
                    ? new TaskCanceledException("internal path") : new IOException("internal path"))
                : Task.FromResult<IReadOnlyList<SecurityMasterConflict>>([]));
        var importer = new SecurityMasterImportService(writes, new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance, conflicts);

        var result = await importer.ImportAsync(BuildJson(), "json", "operator");

        result.ConflictComparisonAvailable.Should().BeFalse();
        result.Imported.Should().Be(failBefore ? 0 : 1);
        writes.Requests.Should().HaveCount(result.Imported);
        result.Rows.Should().HaveCount(result.Imported);
        result.HasFailures.Should().Be(failBefore);
        if (!failBefore)
        {
            var receipt = result.Rows.Single();
            receipt.SecurityId.Should().Be(writes.Requests.Single().SecurityId);
            receipt.StreamVersion.Should().Be(1);
            receipt.Outcome.Should().Be(SecurityMasterImportOutcome.Created);
        }
        importer.GetSnapshot().LastCompleted!.ConflictComparisonAvailable.Should().BeFalse();
        importer.GetSnapshot().ActiveImport.Should().BeNull();
        result.Errors.Should().NotContain(error => error.Contains("internal path"));
    }

    [Fact]
    public async Task PostWriteRefreshFailure_PreservesAllOutcomesAndDistinctConflictIds()
    {
        var service = Substitute.For<ISecurityMasterService, ISecurityMasterImportWriter>();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var calls = 0;
        ((ISecurityMasterImportWriter)service).CreateWithConflictsAsync(
            Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var id = call.Arg<CreateSecurityRequest>().SecurityId;
            return ++calls switch
            {
                1 => throw new SecurityMasterStreamVersionConflictException(id, 0, 1),
                2 => new SecurityMasterCreateResult(CreateSecurityDetail(id), ids),
                3 => throw new IOException("write unconfirmed"),
                _ => new SecurityMasterCreateResult(CreateSecurityDetail(id), [ids[0]])
            };
        });
        var conflicts = Substitute.For<ISecurityMasterConflictService>();
        conflicts.GetOpenConflictsAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<SecurityMasterConflict>>([]),
            Task.FromException<IReadOnlyList<SecurityMasterConflict>>(new IOException("refresh failed")));
        var importer = new SecurityMasterImportService(service, new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance, conflicts);
        const string csv = "Ticker,Name,AssetClass,Currency,Exchange\nAAA,Alpha,Equity,USD,XNAS\nBBB,Beta,Equity,USD,XNAS\nCCC,Gamma,Equity,USD,XNAS\nDDD,Delta,Equity,USD,XNAS";

        var result = await importer.ImportAsync(csv, "csv", "operator");

        (result.Imported, result.Skipped, result.Failed).Should().Be((2, 1, 1));
        result.Rows[1].SourceRowNumber.Should().Be(3);
        result.Rows[1].ConflictIds.Should().Equal(ids);
        result.Rows[2].ConflictIds.Should().BeNull();
        result.ConflictComparisonAvailable.Should().BeFalse();
        result.ConflictsDetected.Should().Be(2);
        var completed = importer.GetSnapshot().LastCompleted!;
        (completed.Imported, completed.Skipped, completed.Failed).Should().Be((2, 1, 1));
        completed.ConflictsDetected.Should().Be(2);
    }

    [Fact]
    public async Task PostWriteCancellation_PreservesConfirmedReceiptsWithoutMarkingAnotherWriteUnknown()
    {
        using var cts = new CancellationTokenSource();
        var writes = new RecordingSecurityMasterService();
        var conflicts = Substitute.For<ISecurityMasterConflictService>();
        var reads = 0;
        conflicts.GetOpenConflictsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (++reads == 2)
                cts.Cancel();
            return Task.FromResult<IReadOnlyList<SecurityMasterConflict>>([]);
        });
        var importer = new SecurityMasterImportService(writes, new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance, conflicts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            importer.ImportAsync(BuildJson(), "json", "operator", ct: cts.Token));

        var snapshot = importer.GetSnapshot();
        snapshot.LastCompleted.Should().BeNull();
        snapshot.LastInterrupted!.Imported.Should().Be(1);
        snapshot.LastInterrupted.Rows.Should().ContainSingle(row => row.Outcome == SecurityMasterImportOutcome.Created);
        snapshot.LastInterrupted.NextUnattemptedSourceRow.Should().BeNull();
    }

    [Fact]
    public async Task ConcurrentImports_CompletedShorterRunDoesNotHideLongerActiveRun()
    {
        var writes = new BlockingSecurityMasterService();
        var service = CreateImportService(writes);
        var first = service.ImportAsync(BuildJson(), "json", "operator");
        try
        {
            service.GetSnapshot().ActiveImport.Should().NotBeNull();
            var second = await service.ImportAsync("[]", "json", "operator");
            second.HasFailures.Should().BeFalse();
            service.GetSnapshot().ActiveImport!.Total.Should().Be(1);
        }
        finally
        {
            writes.Release();
            await first;
        }
        service.GetSnapshot().ActiveImport.Should().BeNull();
    }

    private static SecurityMasterImportService CreateImportService(ISecurityMasterService service)
        => new(
            service,
            new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance);

    private static CreateSecurityRequest CreateForgedRequest(
        string ticker,
        DateTimeOffset effectiveFrom,
        DateTimeOffset validTo)
        => new(
            SecurityId: Guid.NewGuid(),
            AssetClass: "Equity",
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                displayName = $"Forged {ticker}",
                currency = "USD"
            }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { }),
            Identifiers:
            [
                new SecurityIdentifierDto(
                    SecurityIdentifierKind.Ticker,
                    ticker,
                    true,
                    effectiveFrom,
                    validTo,
                    Provider: "forged-provider",
                    NormalizedValue: "forged-normalized-value",
                    NormalizedProvider: "forged-normalized-provider")
            ],
            EffectiveFrom: effectiveFrom,
            SourceSystem: "forged-authoritative-source",
            UpdatedBy: "forged.operator",
            SourceRecordId: "forged-source-record",
            Reason: "file-supplied reason");

    private sealed class ThrowingSecurityMasterService(Func<CreateSecurityRequest, Exception> failure)
        : ISecurityMasterService
    {
        public Task<SecurityDetailDto> CreateAsync(CreateSecurityRequest request, CancellationToken ct = default)
            => throw failure(request);

        public Task<SecurityDetailDto> AmendTermsAsync(AmendSecurityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityDetailDto> AmendPreferredEquityTermsAsync(Guid securityId, AmendPreferredEquityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityDetailDto> AmendConvertibleEquityTermsAsync(Guid securityId, AmendConvertibleEquityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeactivateAsync(DeactivateSecurityRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityAliasDto> UpsertAliasAsync(UpsertSecurityAliasRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingSecurityMasterService : ISecurityMasterService
    {
        public List<CreateSecurityRequest> Requests { get; } = new();

        public Task<SecurityDetailDto> CreateAsync(CreateSecurityRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(CreateSecurityDetail(request.SecurityId));
        }

        public Task<SecurityDetailDto> AmendTermsAsync(AmendSecurityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityDetailDto> AmendPreferredEquityTermsAsync(Guid securityId, AmendPreferredEquityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityDetailDto> AmendConvertibleEquityTermsAsync(Guid securityId, AmendConvertibleEquityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeactivateAsync(DeactivateSecurityRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityAliasDto> UpsertAliasAsync(UpsertSecurityAliasRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private static string BuildJson()
    {
        var request = new CreateSecurityRequest(
            SecurityId: Guid.NewGuid(),
            AssetClass: "Equity",
            CommonTerms: JsonSerializer.SerializeToElement(new { displayName = "Meridian A" }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { }),
            Identifiers:
            [
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "MERA", true, DateTimeOffset.UtcNow),
                new SecurityIdentifierDto(SecurityIdentifierKind.Isin, "US0000000001", false, DateTimeOffset.UtcNow),
            ],
            EffectiveFrom: DateTimeOffset.UtcNow,
            SourceSystem: "Test",
            UpdatedBy: "Test",
            SourceRecordId: null,
            Reason: null);

        return JsonSerializer.Serialize(new List<CreateSecurityRequest> { request }, SecurityMasterJsonContext.Default.ListCreateSecurityRequest);
    }

    private static SecurityDetailDto CreateSecurityDetail(Guid securityId)
        => new(
            SecurityId: securityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: "Imported Security",
            Currency: "USD",
            CommonTerms: JsonSerializer.SerializeToElement(new { displayName = "Imported Security" }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { }),
            Identifiers: Array.Empty<SecurityIdentifierDto>(),
            Aliases: Array.Empty<SecurityAliasDto>(),
            Version: 1,
            EffectiveFrom: DateTimeOffset.UtcNow,
            EffectiveTo: null);

    private sealed class BlockingSecurityMasterService : ISecurityMasterService
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SecurityDetailDto> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid _securityId;

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult(CreateSecurityDetail(_securityId));

        public async Task<SecurityDetailDto> CreateAsync(CreateSecurityRequest request, CancellationToken ct = default)
        {
            _securityId = request.SecurityId;
            _started.TrySetResult();
            return await _release.Task.WaitAsync(ct);
        }

        public Task<SecurityDetailDto> AmendTermsAsync(AmendSecurityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityDetailDto> AmendPreferredEquityTermsAsync(Guid securityId, AmendPreferredEquityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityDetailDto> AmendConvertibleEquityTermsAsync(Guid securityId, AmendConvertibleEquityTermsRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task DeactivateAsync(DeactivateSecurityRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityAliasDto> UpsertAliasAsync(UpsertSecurityAliasRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
