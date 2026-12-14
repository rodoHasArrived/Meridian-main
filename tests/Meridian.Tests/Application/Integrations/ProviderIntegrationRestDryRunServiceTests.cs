using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Storage.Integrations;

namespace Meridian.Tests.Application.Integrations;

public sealed class ProviderIntegrationRestDryRunServiceTests : IDisposable
{
    private readonly string testRoot;

    public ProviderIntegrationRestDryRunServiceTests()
    {
        testRoot = Path.Combine(Path.GetTempPath(), $"mdc_rest_dry_run_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(testRoot))
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RunRestDryRunAsync_PinsManifestAcrossPagesWhenCurrentVersionChanges()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(
            new ProviderIntegrationHttpResponse(
                200,
                new Dictionary<string, string>(),
                """
                {
                  "positions": [
                    {
                      "account_id": "A-100",
                      "cusip": "9128285M8",
                      "quantity": "100",
                      "currency": "usd",
                      "as_of_date": "2026-06-16",
                      "position_id": "POS-1"
                    }
                  ],
                  "nextCursor": "cursor-2"
                }
                """),
            new ProviderIntegrationHttpResponse(
                200,
                new Dictionary<string, string>(),
                """
                {
                  "positions": [
                    {
                      "account_id": "A-100",
                      "cusip": "3133EP3T5",
                      "quantity": "250",
                      "currency": "usd",
                      "as_of_date": "2026-06-16",
                      "position_id": "POS-2"
                    }
                  ]
                }
                """));
        var expectedManifest = ProviderIntegrationManifestIdentity.Create(manifest);
        var updatedManifest = manifest with
        {
            ManifestVersion = manifest.ManifestVersion + 1,
            FieldMappings = manifest.FieldMappings.Select(mapping => mapping with
            {
                SourcePath = "new_response_field"
            }).ToArray()
        };
        transport.BeforeSendAsync = async () =>
        {
            if (transport.Requests.Count == 1)
            {
                await store.SaveManifestVersionAsync(updatedManifest);
                (await store.CompareExchangeCurrentManifestAsync(
                    manifest.ManifestId, expectedManifest,
                    ProviderIntegrationManifestIdentity.Create(updatedManifest))).Should().BeTrue();
            }
        };
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        result.RecordsReceived.Should().Be(2);
        result.RecordsAccepted.Should().Be(2);
        result.RecordsQuarantined.Should().Be(0);
        result.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Validated);
        result.Issues.Should().BeEmpty();
        result.RawPayloadId.Should().NotBeNullOrWhiteSpace();

        transport.Requests.Should().HaveCount(2);
        transport.Requests[0].Path.Should().Be("/v1/accounts/A-100/positions");
        transport.Requests[0].Query.Should().NotContainKey("cursor");
        transport.Requests[1].Query.Should().Contain("cursor", "cursor-2");

        var firstRawPayload = await store.GetRawPayloadAsync(result.SyncRunId, result.RawPayloadId);
        firstRawPayload.Should().NotBeNull();
        firstRawPayload!.RawPayload.GetProperty("positions")[0].GetProperty("position_id").GetString().Should().Be("POS-1");

        var syncRun = await store.GetSyncRunAsync(result.SyncRunId);
        syncRun.Should().NotBeNull();
        syncRun!.EndpointKey.Should().Be("positions");
        syncRun.RecordsReceived.Should().Be(2);
        syncRun.RecordsAccepted.Should().Be(2);
        syncRun.RawPayloadId.Should().Be(result.RawPayloadId);
        syncRun.ManifestReference.Should().Be(expectedManifest);
        syncRun.OriginalManifestReference.Should().Be(expectedManifest);
        (await store.GetManifestAsync(manifest.ManifestId))!.ManifestVersion.Should().Be(updatedManifest.ManifestVersion);
        (await store.ListSyncRunsAsync(connection.ConnectionId)).Should().ContainSingle()
            .Which.SyncRunId.Should().Be(result.SyncRunId);

        var staged = await store.ListStagingRecordsAsync(result.SyncRunId);
        staged.Should().HaveCount(2);
        foreach (var payloadId in staged.Select(record => record.RawPayloadId).Distinct())
        {
            var payload = await store.GetRawPayloadAsync(result.SyncRunId, payloadId);
            payload!.ManifestReference.Should().Be(expectedManifest);
            payload.OriginalManifestReference.Should().Be(expectedManifest);
        }
        staged.Select(record => record.SourceRecordId).Should().BeEquivalentTo("POS-1", "POS-2");
        staged.Select(record => record.MappedRecord.GetProperty("marketValue").GetProperty("currency").GetString())
            .Should()
            .OnlyContain(currency => currency == "USD");
    }

    [Fact]
    public async Task RunRestDryRunAsync_QuarantinesRecordsMissingRequiredFields()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(
            new ProviderIntegrationHttpResponse(
                200,
                new Dictionary<string, string>(),
                """
                {
                  "positions": [
                    {
                      "account_id": "A-100",
                      "quantity": "100",
                      "currency": "usd",
                      "as_of_date": "2026-06-16",
                      "position_id": "POS-1"
                    }
                  ]
                }
                """));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        result.RecordsReceived.Should().Be(1);
        result.RecordsAccepted.Should().Be(0);
        result.RecordsQuarantined.Should().Be(1);
        result.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Quarantined);
        result.Issues.Should().Contain(issue =>
            issue.Code == "required.missing" &&
            issue.TargetField == "security.cusip");
        var syncRun = await store.GetSyncRunAsync(result.SyncRunId);
        syncRun.Should().NotBeNull();
        syncRun!.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Quarantined);
        syncRun.RecordsQuarantined.Should().Be(1);
        (await store.ListStagingRecordsAsync(result.SyncRunId)).Should().BeEmpty();
        var quarantine = await store.ListQuarantinedRecordsAsync(result.SyncRunId);
        quarantine.Should().ContainSingle()
            .Which.ValidationErrors.Should().Contain(error => error.TargetField == "security.cusip");
    }

    [Fact]
    public async Task RunRestDryRunAsync_StagesBrokerageTransactionsWithProviderTransactionLineage()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-brokerage-transactions-v1")!;
        var connection = CreateConnection(manifest, ProviderCapabilityKindDto.Transactions);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(
            new ProviderIntegrationHttpResponse(
                200,
                new Dictionary<string, string>(),
                """
                {
                  "transactions": [
                    {
                      "transaction_id": "TX-REST-1",
                      "account_id": "A-100",
                      "type": "SELL",
                      "trade_date": "2026-06-15",
                      "settlement_date": "2026-06-17",
                      "posting_date": "2026-06-16",
                      "quantity": "10",
                      "price": "99.50",
                      "amount": "995.00",
                      "currency": "usd",
                      "cusip": "9128285M8",
                      "description": "Treasury sale"
                    }
                  ]
                }
                """));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateTransactionRequest(manifest, connection));

        result.RecordsReceived.Should().Be(1);
        result.RecordsAccepted.Should().Be(1);
        result.RecordsQuarantined.Should().Be(0);
        var staged = await store.ListStagingRecordsAsync(result.SyncRunId);
        staged.Should().ContainSingle();
        var mapped = staged.Single().MappedRecord;
        mapped.GetProperty("providerTransactionId").GetString().Should().Be("TX-REST-1");
        mapped.GetProperty("transactionType").GetString().Should().Be("sell");
        mapped.GetProperty("amount").GetProperty("amount").GetDecimal().Should().Be(-995.00m);
        mapped.GetProperty("amount").GetProperty("currency").GetString().Should().Be("USD");
        staged.Single().SourceRecordId.Should().Be("TX-REST-1");
        staged.Single().DedupeKey.Should().Contain("TX-REST-1");
    }

    [Fact]
    public async Task RunRestDryRunAsync_QuarantinesDuplicateProviderTransactionIdentity()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-brokerage-transactions-v1")!;
        var connection = CreateConnection(manifest, ProviderCapabilityKindDto.Transactions);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(
            new ProviderIntegrationHttpResponse(
                200,
                new Dictionary<string, string>(),
                """
                {
                  "transactions": [
                    {
                      "transaction_id": "TX-REST-DUP",
                      "account_id": "A-100",
                      "type": "BUY",
                      "posting_date": "2026-06-16",
                      "amount": "995.00",
                      "currency": "usd"
                    },
                    {
                      "transaction_id": "TX-REST-DUP",
                      "account_id": "A-100",
                      "type": "BUY",
                      "posting_date": "2026-06-16",
                      "amount": "995.00",
                      "currency": "usd"
                    }
                  ]
                }
                """));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateTransactionRequest(manifest, connection));

        result.RecordsReceived.Should().Be(2);
        result.RecordsAccepted.Should().Be(1);
        result.RecordsQuarantined.Should().Be(1);
        result.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Quarantined);
        result.Issues.Should().Contain(issue =>
            issue.Code == "duplicate.dedupe-key" &&
            issue.TargetField == "providerTransactionId");
        (await store.ListStagingRecordsAsync(result.SyncRunId)).Should().ContainSingle()
            .Which.SourceRecordId.Should().Be("TX-REST-DUP");
        (await store.ListQuarantinedRecordsAsync(result.SyncRunId)).Should().ContainSingle()
            .Which.ValidationErrors.Should().Contain(error => error.Code == "duplicate.dedupe-key");
    }

    [Fact]
    public async Task RunRestDryRunAsync_QuarantinesInvalidMoneyCurrency()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-brokerage-transactions-v1")!;
        var connection = CreateConnection(manifest, ProviderCapabilityKindDto.Transactions);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(
            new ProviderIntegrationHttpResponse(
                200,
                new Dictionary<string, string>(),
                """
                {
                  "transactions": [
                    {
                      "transaction_id": "TX-REST-BAD-CCY",
                      "account_id": "A-100",
                      "type": "BUY",
                      "posting_date": "2026-06-16",
                      "amount": "995.00",
                      "currency": "US"
                    }
                  ]
                }
                """));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateTransactionRequest(manifest, connection));

        result.RecordsAccepted.Should().Be(0);
        result.RecordsQuarantined.Should().Be(1);
        result.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Quarantined);
        result.Issues.Should().Contain(issue =>
            issue.Code == "currency.invalid" &&
            issue.TargetField == "amount.currency");
        (await store.ListStagingRecordsAsync(result.SyncRunId)).Should().BeEmpty();
        (await store.ListQuarantinedRecordsAsync(result.SyncRunId)).Should().ContainSingle()
            .Which.ValidationErrors.Should().Contain(error => error.Code == "currency.invalid");
    }

    [Fact]
    public async Task RunRestDryRunAsync_QuarantinesPositionWhenMarketValueToleranceIsExceeded()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(
            new ProviderIntegrationHttpResponse(
                200,
                new Dictionary<string, string>(),
                """
                {
                  "positions": [
                    {
                      "account_id": "A-100",
                      "cusip": "9128285M8",
                      "quantity": "100",
                      "price": "10.00",
                      "market_value": "999.00",
                      "currency": "usd",
                      "as_of_date": "2026-06-16",
                      "position_id": "POS-BAD-MV"
                    }
                  ]
                }
                """));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        result.RecordsReceived.Should().Be(1);
        result.RecordsAccepted.Should().Be(0);
        result.RecordsQuarantined.Should().Be(1);
        result.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Quarantined);
        result.Issues.Should().Contain(issue =>
            issue.Code == "market-value.tolerance.exceeded" &&
            issue.TargetField == "marketValue.amount");
        (await store.ListStagingRecordsAsync(result.SyncRunId)).Should().BeEmpty();
        (await store.ListQuarantinedRecordsAsync(result.SyncRunId)).Should().ContainSingle()
            .Which.ValidationErrors.Should().Contain(error => error.Code == "market-value.tolerance.exceeded");
    }

    [Fact]
    public async Task RunRestDryRunAsync_RetainsManifestReferenceWhenMissingMappingBlocksRun()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")! with
        {
            FieldMappings = []
        };
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport();
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        result.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Blocked);
        var expected = ProviderIntegrationManifestIdentity.Create(manifest);
        var retainedRun = await store.GetSyncRunAsync(result.SyncRunId);
        retainedRun!.ManifestReference.Should().Be(expected);
        retainedRun.OriginalManifestReference.Should().Be(expected);
        retainedRun.RawPayloadId.Should().BeNull();
        transport.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task RunRestDryRunAsync_RetainsManifestReferenceForHttpFailureEvidence()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            503, new Dictionary<string, string>(), "{}"));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        result.Issues.Should().Contain(issue => issue.Code == "http.status.failed");
        var expected = ProviderIntegrationManifestIdentity.Create(manifest);
        var retainedRun = await store.GetSyncRunAsync(result.SyncRunId);
        retainedRun!.ManifestReference.Should().Be(expected);
        retainedRun.OriginalManifestReference.Should().Be(expected);
        var retainedPayload = await store.GetRawPayloadAsync(result.SyncRunId, result.RawPayloadId);
        retainedPayload!.ManifestReference.Should().Be(expected);
        retainedPayload.OriginalManifestReference.Should().Be(expected);
    }

    [Theory]
    [InlineData(206, null, true)]
    [InlineData(200, "bytes 0-10/100", true)]
    [InlineData(200, "malformed range", true)]
    [InlineData(200, null, false)]
    public async Task RunRestDryRunAsync_SeparatesPartialResponseFromCompleteEmptyResult(int statusCode, string? contentRange, bool incomplete)
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var headers = new Dictionary<string, string>();
        if (contentRange is not null)
            headers["cOnTeNt-RaNgE"] = contentRange;
        var body = contentRange is null ? "{\"positions\":[]}" :
            """{"positions":[{"account_id":"A-100","cusip":"9128285M8","quantity":"100","currency":"USD","as_of_date":"2026-06-16","position_id":"POS-1"}]}""";
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(statusCode, headers, body));

        var result = await new ProviderIntegrationRestDryRunService(store, transport)
            .RunRestDryRunAsync(CreateRequest(manifest, connection));

        var expectedStatus = incomplete ? ProviderIntegrationProcessingStatusDto.Quarantined : ProviderIntegrationProcessingStatusDto.Validated;
        result.Status.Should().Be(expectedStatus);
        result.RecordsReceived.Should().Be(0);
        result.RecordsAccepted.Should().Be(0);
        result.Issues.Should().ContainSingle().Which.Code.Should().Be(incomplete ? "http.response.incomplete" : "response.no-records");
        (await store.ListStagingRecordsAsync(result.SyncRunId)).Should().BeEmpty();
        (await store.ListQuarantinedRecordsAsync(result.SyncRunId)).Should().BeEmpty();
        var raw = (await store.GetRawPayloadAsync(result.SyncRunId, result.RawPayloadId))!;
        raw.RequestMetadata["incompleteResponse"].Should().Be(incomplete ? "true" : "false");
        raw.RawPayload.GetProperty("positions").GetArrayLength().Should().Be(contentRange is null ? 0 : 1);
        raw.ManifestReference.Should().Be(ProviderIntegrationManifestIdentity.Create(manifest));
        (await store.GetSyncRunAsync(result.SyncRunId))!.Status.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task RunRestDryRunAsync_RejectsReplayRunIdBeforeTransportOrEvidence()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            200, new Dictionary<string, string>(), """{"positions":[{"account_id":"A-100"}]}"""));
        var service = new ProviderIntegrationRestDryRunService(store, transport);
        var request = CreateRequest(manifest, connection);
        var source = await service.RunRestDryRunAsync(request with { SyncRunId = "source-run" });
        var sourceRecord = (await store.ListQuarantinedRecordsAsync(source.SyncRunId)).Single();
        var replay = await new ProviderIntegrationQuarantineReplayService(store).ReplayAsync(
            new ProviderIntegrationQuarantineReplayRequestDto(
                request.SyncRunId, source.SyncRunId, manifest.ManifestId, connection.ConnectionId,
                request.Capability, [sourceRecord.QuarantineRecordId], request.RequestedBy, request.RequestedAt));
        var retainedRun = await store.GetSyncRunAsync(replay.ReplaySyncRunId);
        var retainedQuarantine = await store.ListQuarantinedRecordsAsync(replay.ReplaySyncRunId);
        var evidenceFiles = Directory.GetFiles(testRoot, "*.json", SearchOption.AllDirectories);

        var act = () => service.RunRestDryRunAsync(request);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unused sync run id*");
        transport.Requests.Should().ContainSingle();
        (await store.GetSyncRunAsync(replay.ReplaySyncRunId)).Should().BeEquivalentTo(retainedRun);
        JsonSerializer.Serialize(await store.ListQuarantinedRecordsAsync(replay.ReplaySyncRunId))
            .Should().Be(JsonSerializer.Serialize(retainedQuarantine));
        (await store.ListStagingRecordsAsync(replay.ReplaySyncRunId)).Should().BeEmpty();
        Directory.GetFiles(testRoot, "*.json", SearchOption.AllDirectories).Should().BeEquivalentTo(evidenceFiles);
    }

    [Fact]
    public async Task RunRestDryRunAsync_ClaimsRunBeforeTransportAndRejectsConcurrentIngestion()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var enteredTransport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTransport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            200, new Dictionary<string, string>(), """{"positions":[]}"""))
        {
            BeforeSendAsync = async () =>
            {
                enteredTransport.SetResult();
                await releaseTransport.Task;
            }
        };
        var service = new ProviderIntegrationRestDryRunService(store, transport);
        var request = CreateRequest(manifest, connection);
        var winningRun = service.RunRestDryRunAsync(request);
        try
        {
            await enteredTransport.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var claimedRun = await store.GetSyncRunAsync(request.SyncRunId);
            claimedRun!.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Received);
            claimedRun.CompletedAt.Should().BeNull();
            claimedRun.ManifestReference.Should().Be(ProviderIntegrationManifestIdentity.Create(manifest));
            var competingTransport = new RecordingTransport();
            var competingService = new ProviderIntegrationRestDryRunService(
                new FileProviderIntegrationManifestStore(testRoot), competingTransport);

            var act = () => competingService.RunRestDryRunAsync(request);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unused sync run id*");
            competingTransport.Requests.Should().BeEmpty();
            (await store.GetSyncRunAsync(request.SyncRunId)).Should().BeEquivalentTo(claimedRun);
            (await store.ListStagingRecordsAsync(request.SyncRunId)).Should().BeEmpty();
            (await store.ListQuarantinedRecordsAsync(request.SyncRunId)).Should().BeEmpty();
        }
        finally
        {
            releaseTransport.TrySetResult();
            await winningRun;
        }

        (await store.GetSyncRunAsync(request.SyncRunId))!.Status.Should().Be(ProviderIntegrationProcessingStatusDto.Validated);
        transport.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task RunRestDryRunAsync_ObservesCancellationBeforeTransportAndEvidence()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(
            new ProviderIntegrationHttpResponse(200, new Dictionary<string, string>(), """{"positions":[]}"""));
        var service = new ProviderIntegrationRestDryRunService(store, transport);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => service.RunRestDryRunAsync(CreateRequest(manifest, connection), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        transport.Requests.Should().BeEmpty();
        (await store.GetSyncRunAsync("sync-run-rest-1")).Should().BeNull();
        (await store.ListStagingRecordsAsync("sync-run-rest-1")).Should().BeEmpty();
        (await store.ListQuarantinedRecordsAsync("sync-run-rest-1")).Should().BeEmpty();
    }

    // A source that pages by page number, offset or next-URL would be read to its first page only.
    // The run is refused before anything is claimed, sent or retained, so a partial population can
    // never be staged as the whole.
    [Theory]
    [InlineData(ProviderIntegrationPaginationTypeDto.PageNumber, "PageNumber pagination")]
    [InlineData(ProviderIntegrationPaginationTypeDto.Offset, "Offset pagination")]
    [InlineData(ProviderIntegrationPaginationTypeDto.NextUrl, "NextUrl pagination")]
    public async Task RunRestDryRunAsync_PaginationTheRunDoesNotFollow_IsRefusedBeforeAnyRequestOrEvidence(
        ProviderIntegrationPaginationTypeDto type, string expected)
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = WithPositionsPagination(new EndpointPaginationDto(type, null, null, "$.next", 100));
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            200, new Dictionary<string, string>(), SinglePositionPage));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var act = () => service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(expected).And.Contain("'positions'");
        transport.Requests.Should().BeEmpty();
        (await store.GetSyncRunAsync("sync-run-rest-1")).Should().BeNull();
        (await store.ListStagingRecordsAsync("sync-run-rest-1")).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "cursor", "without a cursor path")]
    [InlineData("  ", "cursor", "without a cursor path")]
    [InlineData("$.nextCursor", null, "without a cursor parameter")]
    public async Task RunRestDryRunAsync_CursorPaginationMissingItsPathOrParameter_IsRefused(
        string? cursorPath, string? cursorParam, string expected)
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = WithPositionsPagination(new EndpointPaginationDto(
            ProviderIntegrationPaginationTypeDto.Cursor, cursorPath, cursorParam, null, 500));
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            200, new Dictionary<string, string>(), SinglePositionPage));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var act = () => service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(expected);
        transport.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task RunRestDryRunAsync_EndpointWithNoPaginationBlock_IsRefusedBeforeAnyRequest()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = WithPositionsPagination(null!);
        var connection = CreateConnection(manifest);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            200, new Dictionary<string, string>(), SinglePositionPage));
        var service = new ProviderIntegrationRestDryRunService(store, transport);
        await store.SaveConnectionAsync(connection);

        var act = () => service.RunRestDryRunAsync(null, CreateRequest(manifest, connection), manifest);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("no pagination block");
        transport.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task RunRestDryRunAsync_EndpointDeclaringNoPagination_FetchesOnePageAndStagesIt()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = WithPositionsPagination(new EndpointPaginationDto(
            ProviderIntegrationPaginationTypeDto.None, null, null, null, null));
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            200, new Dictionary<string, string>(), SinglePositionPage));
        var service = new ProviderIntegrationRestDryRunService(store, transport);

        var result = await service.RunRestDryRunAsync(CreateRequest(manifest, connection));

        transport.Requests.Should().ContainSingle();
        result.RecordsReceived.Should().Be(1);
        result.RecordsAccepted.Should().Be(1);
    }

    // Evidence retained before the refusal existed: the same one-page capture is a whole population
    // under cursor pagination that reported no further page, and is not one under offset pagination,
    // where the first page says nothing about the rest.
    [Fact]
    public async Task HasCompletePageChainAsync_SameCapture_IsCompleteOnlyUnderPaginationTheRunFollows()
    {
        var store = new FileProviderIntegrationManifestStore(testRoot);
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var connection = CreateConnection(manifest);
        await store.SaveManifestAsync(manifest);
        await store.SaveConnectionAsync(connection);
        var transport = new RecordingTransport(new ProviderIntegrationHttpResponse(
            200, new Dictionary<string, string>(), SinglePositionPage));
        var service = new ProviderIntegrationRestDryRunService(store, transport);
        var result = await service.RunRestDryRunAsync(CreateRequest(manifest, connection));
        var run = (await store.GetSyncRunAsync(result.SyncRunId))!;
        var first = (await store.GetRawPayloadAsync(result.SyncRunId, result.RawPayloadId))!;
        var staged = (await store.ListStagingRecordsAsync(result.SyncRunId)).Select(record => (string?)record.RawPayloadId).ToArray();
        staged.Should().ContainSingle();
        var offsetManifest = WithPositionsPagination(new EndpointPaginationDto(
            ProviderIntegrationPaginationTypeDto.Offset, null, null, null, 1));

        var underCursor = await ProviderIntegrationRunCompleteness.HasCompletePageChainAsync(
            store, run, manifest, first, staged, CancellationToken.None);
        var underOffset = await ProviderIntegrationRunCompleteness.HasCompletePageChainAsync(
            store, run, offsetManifest, first, staged, CancellationToken.None);

        // A cursor path alone is enough to read "no further page" from the retained response.
        var cursorWithoutParameter = WithPositionsPagination(new EndpointPaginationDto(
            ProviderIntegrationPaginationTypeDto.Cursor, "$.nextCursor", null, null, 500));
        var underCursorWithoutParameter = await ProviderIntegrationRunCompleteness.HasCompletePageChainAsync(
            store, run, cursorWithoutParameter, first, staged, CancellationToken.None);
        var cursorWithoutPath = WithPositionsPagination(new EndpointPaginationDto(
            ProviderIntegrationPaginationTypeDto.Cursor, null, "cursor", null, 500));
        var underCursorWithoutPath = await ProviderIntegrationRunCompleteness.HasCompletePageChainAsync(
            store, run, cursorWithoutPath, first, staged, CancellationToken.None);

        underCursor.Should().BeTrue();
        underCursorWithoutParameter.Should().BeTrue();
        underOffset.Should().BeFalse();
        underCursorWithoutPath.Should().BeFalse();
    }

    private const string SinglePositionPage =
        """
        {
          "positions": [
            {
              "account_id": "A-100",
              "cusip": "9128285M8",
              "quantity": "100",
              "currency": "usd",
              "as_of_date": "2026-06-16",
              "position_id": "POS-1"
            }
          ]
        }
        """;

    private static ProviderIntegrationManifestDto WithPositionsPagination(EndpointPaginationDto pagination)
    {
        var manifest = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        return manifest with
        {
            Endpoints = manifest.Endpoints
                .Select(endpoint => endpoint.EndpointKey == "positions" ? endpoint with { Pagination = pagination } : endpoint)
                .ToArray()
        };
    }

    private static ProviderIntegrationRestDryRunRequestDto CreateRequest(
        ProviderIntegrationManifestDto manifest,
        ProviderConnectionDto connection)
        => new(
            "sync-run-rest-1",
            manifest.ManifestId,
            connection.ConnectionId,
            ProviderCapabilityKindDto.Positions,
            "positions",
            new Dictionary<string, string> { ["accountId"] = "A-100" },
            new Dictionary<string, string> { ["asOf"] = "2026-06-16" },
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            MaxPages: 5);

    private static ProviderIntegrationRestDryRunRequestDto CreateTransactionRequest(
        ProviderIntegrationManifestDto manifest,
        ProviderConnectionDto connection)
        => new(
            "sync-run-rest-transactions-1",
            manifest.ManifestId,
            connection.ConnectionId,
            ProviderCapabilityKindDto.Transactions,
            "transactions",
            new Dictionary<string, string> { ["accountId"] = "A-100" },
            new Dictionary<string, string> { ["fromDate"] = "2026-06-16" },
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            MaxPages: 5);

    private static ProviderConnectionDto CreateConnection(
        ProviderIntegrationManifestDto manifest,
        ProviderCapabilityKindDto capability = ProviderCapabilityKindDto.Positions)
        => new(
            $"connection-{manifest.ProviderId}",
            manifest.ProviderId,
            manifest.ManifestId,
            $"{manifest.DisplayName} Test",
            "test",
            ProviderIntegrationActivationStateDto.Draft,
            $"vault://provider-credentials/{manifest.ProviderId}/test",
            [capability],
            "operator@example.com",
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            DateTimeOffset.Parse("2026-06-16T12:00:00Z"),
            ApprovalEvidenceId: null);

    private sealed class RecordingTransport : IProviderIntegrationHttpTransport
    {
        private readonly Queue<ProviderIntegrationHttpResponse> responses;

        public RecordingTransport(params ProviderIntegrationHttpResponse[] responses)
        {
            this.responses = new Queue<ProviderIntegrationHttpResponse>(responses);
        }

        public List<ProviderIntegrationHttpRequest> Requests { get; } = [];

        public Func<Task>? BeforeSendAsync { get; set; }

        public async Task<ProviderIntegrationHttpResponse> SendAsync(
            ProviderIntegrationHttpRequest request,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (BeforeSendAsync is not null)
            {
                await BeforeSendAsync();
            }
            if (responses.Count == 0)
            {
                throw new InvalidOperationException("No recorded provider response is available.");
            }

            return responses.Dequeue();
        }
    }
}
