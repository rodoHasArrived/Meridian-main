using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Application.Composition.Startup;
using Meridian.Application.Monitoring;
using Meridian.Application.Pipeline;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Coordination;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.Monitoring;
using Meridian.Core.Config;
using Meridian.Core.Performance;
using Meridian.DataIntegration.Monitoring;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Meridian.Platform.Diagnostics;
using Meridian.Storage;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Sinks;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using UiConfigStore = Meridian.Ui.Shared.Services.ConfigStore;

namespace Meridian.Tests.Ui;

public sealed class DiagnosticsEndpointsTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"meridian-diagnostics-endpoints-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(0, false)]
    [InlineData(650.5, false)]
    [InlineData(650.5, true)]
    public async Task ProviderHealth_SeparatesMeasuredLatencyAndConnectionStateFromUnavailableMetrics(double latency, bool configIsMalformed)
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "_status"));
        var configPath = Path.Combine(_tempRoot, "appsettings.json");
        await File.WriteAllTextAsync(configPath, configIsMalformed ? "{" : """{"DataRoot":"."}""");
        var observedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "_status", "providers.json"), JsonSerializer.Serialize(
            new ProviderMetricsStatus(observedAt,
                [new ProviderMetrics("alpaca", "Streaming", true, 2, 0, 3, 1, 0, 0, 1, latency, latency, latency, 1, 1, observedAt)],
                TotalProviders: 1, HealthyProviders: 1),
            JsonOptions));

        var registry = new ProviderRegistry();
        registry.Register(new DiagnosticProvider("alpaca", "Alpaca", new WebSocketConnectionDiagnostics(
            ProviderName: "alpaca",
            LifecycleState: ProviderConnectionLifecycleState.Connected,
            WebSocketState: WebSocketState.Open,
            IsConnected: true,
            IsReconnecting: false,
            ReconnectAttempts: 4,
            LastConnectedAt: observedAt,
            LastDisconnectedAt: null,
            LastHeartbeatReceivedAt: observedAt,
            LastMessageReceivedAt: observedAt,
            LastReconnectAttemptAt: observedAt,
            LastError: null,
            LastFailureKind: ProviderFailureKind.TransientNetworkFailure,
            ConnectionAge: null,
            IdleDuration: null)));
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(registry);
            services.AddSingleton(new UiConfigStore(configPath));
        }, app => app.MapProviderExtendedEndpoints(JsonOptions));
        using var client = app.GetTestClient();

        using var healthResponse = await client.GetAsync(UiApiRoutes.ProviderHealth);
        healthResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var health = JsonDocument.Parse(await healthResponse.Content.ReadAsStringAsync());
        var provider = health.RootElement.GetProperty("providers").EnumerateArray().Should().ContainSingle().Subject;
        provider.GetProperty("connectionState").GetString().Should().Be("connected");
        provider.GetProperty("reconnectAttempts").GetInt32().Should().Be(4);
        foreach (var field in new[]
        {
            "connectionStabilityScore", "latencyP99Ms", "latencyConsistencyScore",
            "dataCompletenessPercent", "reconnectsLastHour", "uptimePercent", "messagesPerSecond", "errorsLastHour"
        })
        {
            provider.GetProperty(field).ValueKind.Should().Be(JsonValueKind.Null);
        }

        using var dashboardResponse = await client.GetAsync(UiApiRoutes.ProvidersDashboard);
        dashboardResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var dashboard = JsonDocument.Parse(await dashboardResponse.Content.ReadAsStringAsync());
        var summary = dashboard.RootElement.GetProperty("providers").EnumerateArray().Should().ContainSingle().Subject;
        if (!configIsMalformed && latency > 0)
        {
            provider.GetProperty("averageLatencyMs").GetDouble().Should().Be(latency);
            provider.GetProperty("latencyObservedAt").GetDateTimeOffset().Should().Be(observedAt);
            summary.GetProperty("latencyMs").GetString().Should().Be("650.5");
            summary.GetProperty("trafficLight").GetString().Should().Be("yellow");
        }
        else
        {
            provider.GetProperty("averageLatencyMs").ValueKind.Should().Be(JsonValueKind.Null);
            provider.GetProperty("latencyObservedAt").ValueKind.Should().Be(JsonValueKind.Null);
            summary.GetProperty("latencyMs").ValueKind.Should().Be(JsonValueKind.Null);
            summary.GetProperty("trafficLight").GetString().Should().Be("green");
        }
    }

    [Theory]
    [InlineData(ProviderConnectionLifecycleState.Reconnecting, "yellow", "reconnecting")]
    [InlineData(ProviderConnectionLifecycleState.Failed, "red", "failed")]
    public async Task ProviderDashboard_ShowsAFailedFeedRed_EvenWhileItIsRetried(
        ProviderConnectionLifecycleState state, string trafficLight, string connectionState)
    {
        Directory.CreateDirectory(_tempRoot);
        var configPath = Path.Combine(_tempRoot, "appsettings.json");
        await File.WriteAllTextAsync(configPath, """{"DataRoot":"."}""");
        using var registry = new ProviderRegistry();
        registry.Register(new DiagnosticProvider("alpaca", "Alpaca", new WebSocketConnectionDiagnostics(
            ProviderName: "alpaca", LifecycleState: state, WebSocketState: WebSocketState.None,
            IsConnected: false, IsReconnecting: true, ReconnectAttempts: 24, LastConnectedAt: null,
            LastDisconnectedAt: null, LastHeartbeatReceivedAt: null, LastMessageReceivedAt: null,
            LastReconnectAttemptAt: null, LastError: null, LastFailureKind: null, ConnectionAge: null, IdleDuration: null)));
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(registry);
            services.AddSingleton(new UiConfigStore(configPath));
        }, app => app.MapProviderExtendedEndpoints(JsonOptions));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(UiApiRoutes.ProvidersDashboard);

        using var dashboard = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var summary = dashboard.RootElement.GetProperty("providers").EnumerateArray().Should().ContainSingle().Subject;
        summary.GetProperty("trafficLight").GetString().Should().Be(trafficLight);
        summary.GetProperty("connectionState").GetString().Should().Be(connectionState);
        summary.GetProperty("reconnectAttempts").GetInt32().Should().Be(24);
    }

    [Theory]
    [InlineData("GET", "/api/health/providers/interactive-brokers/diagnostics")]
    [InlineData("POST", "/api/health/providers/interactive-brokers/test")]
    [InlineData("POST", "/api/diagnostics/providers/interactive-brokers/test")]
    [InlineData("POST", "/api/providers/interactive-brokers/test")]
    public async Task ProviderDiagnostics_AliasResolvesCanonicalRuntimeProvider(string method, string path)
    {
        using var registry = new ProviderRegistry();
        registry.Register(new DiagnosticProvider("ibkr", "Interactive Brokers", new WebSocketConnectionDiagnostics(
            ProviderName: "ibkr",
            LifecycleState: ProviderConnectionLifecycleState.Reconnecting,
            WebSocketState: WebSocketState.Aborted,
            IsConnected: false,
            IsReconnecting: true,
            ReconnectAttempts: 1,
            LastConnectedAt: null,
            LastDisconnectedAt: null,
            LastHeartbeatReceivedAt: null,
            LastMessageReceivedAt: null,
            LastReconnectAttemptAt: null,
            LastError: null,
            LastFailureKind: ProviderFailureKind.TransientNetworkFailure,
            ConnectionAge: null,
            IdleDuration: null)));
        await using var app = await CreateAppAsync(
            services => services.AddSingleton(registry),
            app =>
            {
                app.MapHealthEndpoints(JsonOptions);
                app.MapProviderExtendedEndpoints(JsonOptions);
            });

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        payload.RootElement.GetProperty("diagnosticsAvailable").GetBoolean().Should().BeTrue();
        payload.RootElement.GetProperty("connectionState").GetString().Should().Be("reconnecting");
    }

    [Fact]
    public async Task DiagnosticsMetrics_IncludesPipelineAndMarketDataSnapshots()
    {
        var metrics = new TestEventMetrics();

        await using var pipeline = new EventPipeline(
            new NoOpStorageSink(),
            capacity: 8,
            fullMode: BoundedChannelFullMode.DropWrite,
            enablePeriodicFlush: false,
            metrics: metrics);
        pipeline.TryPublish(CreateTradeEvent("SPY")).Should().BeTrue();

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IEventMetrics>(metrics);
            services.AddSingleton(pipeline);
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsMetrics);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        root.GetProperty("eventPipeline").GetProperty("queueName").GetString().Should().Be("market-data");
        root.GetProperty("eventPipeline").GetProperty("queueCapacity").GetInt32().Should().Be(8);
        root.GetProperty("eventPipeline").GetProperty("published").GetInt64().Should().Be(1);
        root.GetProperty("eventPipeline").GetProperty("recovered").GetInt64().Should().Be(0);
        root.GetProperty("eventPipeline").GetProperty("rejected").GetInt64().Should().Be(0);
        root.GetProperty("eventPipeline").GetProperty("deduplicated").GetInt64().Should().Be(0);
        root.GetProperty("eventPipeline").GetProperty("isWalEnabled").GetBoolean().Should().BeFalse();
        root.GetProperty("eventPipeline").GetProperty("isValidationEnabled").GetBoolean().Should().BeFalse();
        root.GetProperty("eventPipeline").GetProperty("isDeduplicationEnabled").GetBoolean().Should().BeFalse();
        var pipelineHealth = root.GetProperty("eventPipelineHealth");
        pipelineHealth.GetProperty("operationName").GetString().Should().Be("pipeline.health.summary");
        pipelineHealth.GetProperty("queueName").GetString().Should().Be("market-data");
        pipelineHealth.GetProperty("status").GetString().Should().BeOneOf("Healthy", "Warning");
        pipelineHealth.GetProperty("recoveryAction").GetString().Should().NotBeNullOrWhiteSpace();
        root.GetProperty("marketDataMetrics").GetProperty("published").GetInt64().Should().Be(1);
        root.GetProperty("marketDataMetrics").GetProperty("trades").GetInt64().Should().Be(1);
        var runtime = root.GetProperty("runtime");
        runtime.GetProperty("operationName").GetString().Should().Be("diagnostics.metrics.snapshot");
        runtime.GetProperty("componentName").GetString().Should().Be("DiagnosticsEndpoints");
        runtime.GetProperty("processId").GetInt32().Should().Be(Environment.ProcessId);
        runtime.GetProperty("threadCount").GetInt32().Should().BeGreaterThan(0);
        runtime.GetProperty("workingSetBytes").GetInt64().Should().BeGreaterThan(0);
        runtime.GetProperty("managedHeapBytes").GetInt64().Should().BeGreaterThan(0);
        runtime.GetProperty("processorCount").GetInt32().Should().BeGreaterThan(0);
        var payload = root.GetRawText().ToLowerInvariant();
        payload.Should().NotContain("secret");
        payload.Should().NotContain("accountnumber");
    }

    [Fact]
    public async Task DiagnosticBundle_GenerateListAndDownload_ReturnsTheArchiveTheHostRetained()
    {
        var dataRoot = Path.Combine(_tempRoot, "data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "_logs"));
        await File.WriteAllTextAsync(
            Path.Combine(dataRoot, "_logs", "meridian-20261207.log"),
            "2026-12-07T08:00:00Z provider auth failed secretKey=bundle-log-secret");
        var outputDirectory = Path.Combine(_tempRoot, "bundles");
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new DiagnosticBundleService(dataRoot, outputDirectory: outputDirectory)));
        using var client = app.GetTestClient();

        using var generated = await client.PostAsJsonAsync(UiApiRoutes.DiagnosticsBundle, new
        {
            includeLogs = true,
            includeConfiguration = false,
            includeMetrics = false,
            includeEnvironmentVariables = false,
            logDays = 7
        });

        generated.StatusCode.Should().Be(HttpStatusCode.Created, await generated.Content.ReadAsStringAsync());
        using var receipt = JsonDocument.Parse(await generated.Content.ReadAsStringAsync());
        var bundleId = receipt.RootElement.GetProperty("bundleId").GetString()!;
        receipt.RootElement.GetProperty("redactionApplied").GetBoolean().Should().BeTrue();
        receipt.RootElement.TryGetProperty("path", out _).Should().BeFalse("a host-local path is not returned to clients");
        var files = receipt.RootElement.GetProperty("filesIncluded").EnumerateArray().Select(file => file.GetString()).ToArray();
        files.Should().Contain(file => file!.Contains("meridian-20261207", StringComparison.Ordinal));
        files.Should().NotContain(file => file!.Contains("environment", StringComparison.OrdinalIgnoreCase));
        var downloadUrl = receipt.RootElement.GetProperty("downloadUrl").GetString();
        downloadUrl.Should().Be($"/api/diagnostics/bundles/{bundleId}/download");

        using var listing = JsonDocument.Parse(await client.GetStringAsync(UiApiRoutes.DiagnosticsBundles));
        listing.RootElement.GetProperty("bundles").EnumerateArray()
            .Select(bundle => bundle.GetProperty("bundleId").GetString())
            .Should().ContainSingle().Which.Should().Be(bundleId);

        using var download = await client.GetAsync(downloadUrl);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        await using var archiveStream = await download.Content.ReadAsStreamAsync();
        using var archive = new System.IO.Compression.ZipArchive(archiveStream);
        archive.Entries.Select(entry => entry.FullName).Should().Contain("manifest.json");
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            (await reader.ReadToEndAsync()).Should().NotContain("bundle-log-secret");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public async Task DiagnosticBundle_Generate_RefusesALogWindowOutsideTheSupportedRange(int logDays)
    {
        var outputDirectory = Path.Combine(_tempRoot, "bundles");
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new DiagnosticBundleService(_tempRoot, outputDirectory: outputDirectory)));

        using var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.DiagnosticsBundle, new { logDays });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Directory.Exists(outputDirectory).Should().BeFalse("no bundle is generated for a refused request");
    }

    [Theory]
    [InlineData("..%2F..%2Fetc%2Fpasswd")]
    [InlineData("diag_20261207_080000_zzz")]
    [InlineData("diag_20261207_080000_0123456789abcdef012")]
    public async Task DiagnosticBundle_Download_ReturnsNotFoundForUnknownOrMalformedIdentifiers(string bundleId)
    {
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new DiagnosticBundleService(_tempRoot, outputDirectory: Path.Combine(_tempRoot, "bundles"))));

        using var response = await app.GetTestClient().GetAsync($"/api/diagnostics/bundles/{bundleId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DiagnosticBundle_RoutesRequireViewDiagnostics()
    {
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(new DiagnosticBundleService(_tempRoot, outputDirectory: Path.Combine(_tempRoot, "bundles"))));
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Permissions", nameof(UserPermission.ManageCredentials));

        using var generate = await client.PostAsJsonAsync(UiApiRoutes.DiagnosticsBundle, new { logDays = 3 });
        using var list = await client.GetAsync(UiApiRoutes.DiagnosticsBundles);

        generate.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        list.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task DiagnosticBundle_WithoutBundleService_ReportsUnavailable()
    {
        await using var app = await CreateAppAsync(_ => { });

        using var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.DiagnosticsBundle, new { logDays = 3 });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task DiagnosticsMetrics_WithoutMetricsServices_ReturnsNullMetricBlocks()
    {
        await using var app = await CreateAppAsync(_ => { });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsMetrics);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("eventPipeline").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("eventPipelineHealth").GetProperty("available").GetBoolean().Should().BeFalse();
        root.GetProperty("eventPipelineHealth").GetProperty("failureReason").GetString().Should().Be("pipeline.statistics.unavailable");
        root.GetProperty("marketDataMetrics").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("runtime").GetProperty("operationName").GetString().Should().Be("diagnostics.metrics.snapshot");
        root.GetProperty("processMemoryBytes").GetInt64().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task DiagnosticsMetrics_IncludesHotPathSnapshot_WhenDualPathPipelineIsRegistered()
    {
        var metrics = new TestEventMetrics();

        await using var pipeline = new EventPipeline(
            new NoOpStorageSink(),
            capacity: 16,
            fullMode: BoundedChannelFullMode.Wait,
            enablePeriodicFlush: false,
            metrics: metrics);
        await using var dualPath = new DualPathEventPipeline(
            pipeline,
            new SymbolTable(),
            ringBufferCapacity: 8,
            batchDrainSize: 4);

        dualPath.TryPublish(CreateTradeEvent("SPY")).Should().BeTrue();

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IEventMetrics>(metrics);
            services.AddSingleton(pipeline);
            services.AddSingleton(dualPath);
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsMetrics);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        root.GetProperty("eventPipelineHotPath").GetProperty("hotTradePublished").GetInt64().Should().Be(1);
        root.GetProperty("eventPipelineHotPath").GetProperty("hotTradeFallbacks").GetInt64().Should().Be(0);
        root.GetProperty("eventPipelineHotPath").GetProperty("hotQuotePublished").GetInt64().Should().Be(0);
    }

    [Fact]
    public async Task DiagnosticsMetrics_IncludesJsonlStorageSnapshot_WhenJsonlSinkIsRegistered()
    {
        var rootPath = Path.Combine(_tempRoot, "jsonl-storage");
        Directory.CreateDirectory(rootPath);

        await using var sink = new JsonlStorageSink(
            new StorageOptions { RootPath = rootPath },
            new DiagnosticsJsonlStoragePolicy(rootPath),
            JsonlBatchOptions.Default);

        await sink.AppendAsync(CreateTradeEvent("SPY"));

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(sink);
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsMetrics);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var storage = document.RootElement.GetProperty("jsonlStorage");

        storage.GetProperty("batchingEnabled").GetBoolean().Should().BeTrue();
        storage.GetProperty("batchSize").GetInt32().Should().Be(JsonlBatchOptions.Default.BatchSize);
        storage.GetProperty("eventsBuffered").GetInt64().Should().Be(1);
        storage.GetProperty("eventsWritten").GetInt64().Should().Be(0);
        storage.GetProperty("batchesWritten").GetInt64().Should().Be(0);
        storage.GetProperty("bufferCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task DiagnosticsMetrics_RedactsTrackedErrorDetails()
    {
        var errorTracker = new ErrorTracker("data");
        errorTracker.RecordError(new TrackedError
        {
            Id = "err-sensitive",
            Timestamp = DateTimeOffset.UtcNow,
            Level = "ERROR",
            Message = $"Provider failed secretKey=message-secret Authorization: Bearer liveBearerToken123 {DiagnosticTokenSamples.Input}",
            ExceptionType = typeof(InvalidOperationException).FullName,
            StackTrace = "at Provider.Connect(token=stack-token)",
            Context = "provider.connect?api_key=query-secret&externalAccountId=ACCT-123456",
            InnerException = "accountNumber=ACCT-654321 token=inner-token"
        });

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(errorTracker);
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsMetrics);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        DiagnosticTokenSamples.AssertRedacted(payload);
        payload.Should().Contain("err-sensitive");
        payload.Should().Contain("[REDACTED]");
        payload.Should().NotContain("message-secret");
        payload.Should().NotContain("liveBearerToken123");
        payload.Should().NotContain("stack-token");
        payload.Should().NotContain("query-secret");
        payload.Should().NotContain("inner-token");
        payload.Should().NotContain("ACCT-123456");
        payload.Should().NotContain("ACCT-654321");
    }

    [Fact]
    public async Task DiagnosticsMetrics_IncludesSanitizedShutdownSequenceStatus()
    {
        using var lifecycle = ApplicationLifecycleCoordinator.Create(Serilog.Core.Logger.None);
        var accepted = await lifecycle.RequestShutdownAsync(new LifecycleShutdownRequestDto
        {
            Reason = LifecycleShutdownReason.Operator,
            Detail = "operator note token=detail-secret",
            RequestedBy = "operator-name"
        });
        var requestedAt = lifecycle.ActiveShutdownOperation!.RequestedAtUtc;
        lifecycle.CompleteShutdown(new LifecycleShutdownReceiptDto
        {
            SessionId = lifecycle.Snapshot.SessionId,
            OperationId = accepted.OperationId,
            Reason = LifecycleShutdownReason.Operator,
            Outcome = LifecycleShutdownOutcome.SucceededWithWarnings,
            StartedAtUtc = requestedAt,
            CompletedAtUtc = requestedAt.AddMilliseconds(1250),
            ForcedTermination = false,
            Participants =
            [
                new LifecycleShutdownParticipantReceiptDto
                {
                    ParticipantId = "jsonl-writer",
                    Stage = LifecycleShutdownStage.Flushing,
                    Outcome = LifecycleShutdownOutcome.Failed,
                    Critical = false,
                    DurationMilliseconds = 10,
                    Message = "token=shutdown-secret accountNumber=ACCT-987654"
                }
            ]
        });

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IRuntimeLifecycleControlPlane>(lifecycle);
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsMetrics);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("runtime.shutdown.sequence");
        payload.Should().Contain(accepted.OperationId);
        payload.Should().NotContain("detail-secret");
        payload.Should().NotContain("operator-name");
        payload.Should().Contain("[REDACTED]");
        payload.Should().NotContain("shutdown-secret");
        payload.Should().NotContain("ACCT-987654");

        using var document = JsonDocument.Parse(payload);
        var shutdown = document.RootElement.GetProperty("shutdown");
        shutdown.GetProperty("available").GetBoolean().Should().BeTrue();
        shutdown.GetProperty("status").GetString().Should().Be("Completed");
        shutdown.GetProperty("durationMs").GetDouble().Should().Be(1250);
        shutdown.GetProperty("incompleteFlushCount").GetInt32().Should().Be(1);
        shutdown.GetProperty("warningCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task DiagnosticsMetrics_IncludesSafeProviderConnectionDiagnostics()
    {
        var registry = new ProviderRegistry();
        registry.Register(new DiagnosticProvider(
            "alpaca-secret-provider",
            "Alpaca accountNumber=ACCT-123456",
            new WebSocketConnectionDiagnostics(
                ProviderName: "Alpaca token=provider-secret",
                LifecycleState: ProviderConnectionLifecycleState.Reconnecting,
                WebSocketState: WebSocketState.Aborted,
                IsConnected: false,
                IsReconnecting: true,
                ReconnectAttempts: 2,
                LastConnectedAt: DateTimeOffset.UtcNow.AddMinutes(-5),
                LastDisconnectedAt: DateTimeOffset.UtcNow.AddSeconds(-30),
                LastHeartbeatReceivedAt: DateTimeOffset.UtcNow.AddSeconds(-20),
                LastMessageReceivedAt: DateTimeOffset.UtcNow.AddSeconds(-25),
                LastReconnectAttemptAt: DateTimeOffset.UtcNow.AddSeconds(-10),
                LastError: "raw provider error with token=raw-error-secret accountNumber=ACCT-654321",
                LastFailureKind: ProviderFailureKind.TransientNetworkFailure,
                ConnectionAge: null,
                IdleDuration: TimeSpan.FromSeconds(25))));

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(registry);
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsMetrics);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("providerConnections");
        payload.Should().Contain("[REDACTED]");
        payload.Should().Contain("TransientNetworkFailure");
        payload.Should().NotContain("provider-secret");
        payload.Should().NotContain("raw-error-secret");
        payload.Should().NotContain("ACCT-123456");
        payload.Should().NotContain("ACCT-654321");

        using var document = JsonDocument.Parse(payload);
        var providerConnections = document.RootElement.GetProperty("providerConnections");
        providerConnections.GetProperty("available").GetBoolean().Should().BeTrue();
        providerConnections.GetProperty("count").GetInt32().Should().Be(1);
        var provider = providerConnections.GetProperty("providers").EnumerateArray().Single();
        provider.GetProperty("lifecycleState").GetString().Should().Be("Reconnecting");
        provider.GetProperty("webSocketState").GetString().Should().Be("Aborted");
        provider.GetProperty("isReconnecting").GetBoolean().Should().BeTrue();
        provider.GetProperty("reconnectAttempts").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task DiagnosticsConfigEndpoints_RedactSensitivePaths()
    {
        Directory.CreateDirectory(_tempRoot);
        var sensitiveDataRoot = Path.Combine(_tempRoot, "accountNumber=ACCT-123456-data");
        var sensitiveCoordinationRoot = Path.Combine(_tempRoot, "externalAccountId=ACCT-987654-leases");
        var configPath = Path.Combine(_tempRoot, "appsettings.json");
        await File.WriteAllTextAsync(
            configPath,
            JsonSerializer.Serialize(
                new AppConfig(
                    DataRoot: sensitiveDataRoot,
                    Symbols: [new SymbolConfig("SPY")],
                    Coordination: new CoordinationConfig(
                        Enabled: true,
                        RootPath: sensitiveCoordinationRoot)),
                AppConfigJsonOptions.Write));

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new UiConfigStore(configPath));
        });

        var endpoints = new[]
        {
            (Method: HttpMethod.Get, Path: UiApiRoutes.DiagnosticsConfig),
            (Method: HttpMethod.Get, Path: UiApiRoutes.DiagnosticsQuickCheck),
            (Method: HttpMethod.Get, Path: UiApiRoutes.DiagnosticsShowConfig),
            (Method: HttpMethod.Post, Path: UiApiRoutes.DiagnosticsValidateConfig)
        };

        foreach (var (method, path) in endpoints)
        {
            using var request = new HttpRequestMessage(method, path);
            var response = await app.GetTestClient().SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var payload = await response.Content.ReadAsStringAsync();
            payload.Should().Contain("[REDACTED]");
            payload.Should().NotContain("ACCT-123456");
            payload.Should().NotContain("ACCT-987654");
        }
    }

    [Fact]
    public async Task DiagnosticsStorage_RedactsSensitiveStorageRoot()
    {
        var sensitiveRoot = Path.Combine(_tempRoot, "custodianAccountId=ACCT-445566-storage");

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new StorageOptions { RootPath = sensitiveRoot });
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsStorage);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("[REDACTED]");
        payload.Should().NotContain("ACCT-445566");
    }

    [Fact]
    public async Task DiagnosticsCoordination_RedactsSensitivePathsAndIdentifiers()
    {
        var sensitiveRoot = Path.Combine(_tempRoot, "accountNumber=ACCT-111111-leases");
        var sensitiveLeaseFile = Path.Combine(sensitiveRoot, "corrupted", "custodianAccountId=ACCT-222222.lease.json");

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<ILeaseManager>(new StubLeaseManager(new CoordinationSnapshot
            {
                Enabled = true,
                Mode = "SharedStorage",
                InstanceId = "ops-user",
                RootPath = sensitiveRoot,
                HeldLeaseCount = 1,
                OrphanedLeaseCount = 1,
                CorruptedLeaseCount = 1,
                HeldLeases =
                [
                    new LeaseRecord(
                        "symbol:accountNumber=ACCT-333333:AAPL",
                        "instance-accountId=ACCT-444444",
                        4,
                        DateTimeOffset.UtcNow.AddMinutes(-5),
                        DateTimeOffset.UtcNow.AddMinutes(5),
                        DateTimeOffset.UtcNow)
                ],
                OrphanedResources = ["orphaned:externalAccountId=ACCT-555555"],
                CorruptedLeaseFiles = [sensitiveLeaseFile]
            }));
        });

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.DiagnosticsCoordination);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("[REDACTED]");
        payload.Should().NotContain("ACCT-111111");
        payload.Should().NotContain("ACCT-222222");
        payload.Should().NotContain("ACCT-333333");
        payload.Should().NotContain("ACCT-444444");
        payload.Should().NotContain("ACCT-555555");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private static MarketEvent CreateTradeEvent(string symbol)
    {
        var trade = new Trade(
            Timestamp: DateTimeOffset.UtcNow,
            Symbol: symbol,
            Price: 100m,
            Size: 10,
            Aggressor: AggressorSide.Buy,
            SequenceNumber: 1,
            Venue: "TEST");

        return MarketEvent.Trade(DateTimeOffset.UtcNow, symbol, trade, source: "TEST");
    }

    private static async Task<WebApplication> CreateAppAsync(
        Action<IServiceCollection> configureServices,
        Action<WebApplication>? mapAdditionalEndpoints = null)
    {
        var applicationBuilder = WebApplication.CreateBuilder();
        applicationBuilder.WebHost.UseTestServer();
        applicationBuilder.Services.AddRouting();
        applicationBuilder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ =>
                RateLimitPartition.GetNoLimiter("diagnostics-test"));
        });
        configureServices(applicationBuilder.Services);

        var app = applicationBuilder.Build();
        app.UseRateLimiter();
        // Diagnostics mutations now require ViewDiagnostics (credential validation requires
        // ManageCredentials). This minimal app composes no login middleware, so seed the
        // permissions the way LoginSessionMiddleware would, with a header override so a test
        // can still exercise the unauthorized path.
        app.Use((context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "diagnostics-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] =
                context.Request.Headers.TryGetValue("X-Test-Permissions", out var configured) &&
                Enum.TryParse<UserPermission>(configured.ToString(), out var parsed)
                    ? parsed
                    : UserPermission.ViewDiagnostics | UserPermission.ManageCredentials;
            return next();
        });
        app.MapDiagnosticsEndpoints(JsonOptions);
        mapAdditionalEndpoints?.Invoke(app);
        await app.StartAsync();
        return app;
    }

    private sealed class TestEventMetrics : IEventMetrics
    {
        private long _published;
        private long _dropped;
        private long _trades;

        public long Published => Interlocked.Read(ref _published);
        public long Dropped => Interlocked.Read(ref _dropped);
        public long Integrity => 0;
        public long Trades => Interlocked.Read(ref _trades);
        public long DepthUpdates => 0;
        public long Quotes => 0;
        public long HistoricalBars => 0;
        public double EventsPerSecond => Published;
        public double DropRate => Published == 0 ? 0 : (double)Dropped / Published * 100;

        public void IncPublished() => Interlocked.Increment(ref _published);
        public void IncDropped() => Interlocked.Increment(ref _dropped);
        public void IncIntegrity() { }
        public void IncTrades() => Interlocked.Increment(ref _trades);
        public void IncDepthUpdates() { }
        public void IncQuotes() { }
        public void IncHistoricalBars() { }
        public void RecordLatency(long startTimestamp) { }
        public void Reset()
        {
            Interlocked.Exchange(ref _published, 0);
            Interlocked.Exchange(ref _dropped, 0);
            Interlocked.Exchange(ref _trades, 0);
        }

        public MetricsSnapshot GetSnapshot() => new(
            Published: Published,
            Dropped: Dropped,
            Integrity: Integrity,
            Trades: Trades,
            DepthUpdates: DepthUpdates,
            Quotes: Quotes,
            HistoricalBars: HistoricalBars,
            EventsPerSecond: EventsPerSecond,
            TradesPerSecond: Trades,
            DepthUpdatesPerSecond: 0,
            HistoricalBarsPerSecond: 0,
            DropRate: DropRate,
            AverageLatencyUs: 0,
            MinLatencyUs: 0,
            MaxLatencyUs: 0,
            LatencySampleCount: 0,
            Gc0Collections: 0,
            Gc1Collections: 0,
            Gc2Collections: 0,
            Gc0Delta: 0,
            Gc1Delta: 0,
            Gc2Delta: 0,
            MemoryUsageMb: 0,
            HeapSizeMb: 0,
            Timestamp: DateTimeOffset.UtcNow);
    }

    private sealed class NoOpStorageSink : IStorageSink
    {
        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default) => ValueTask.CompletedTask;
        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DiagnosticProvider : IProviderMetadata, IProviderConnectionDiagnosticsSource
    {
        private readonly WebSocketConnectionDiagnostics _diagnostics;

        public DiagnosticProvider(
            string providerId,
            string displayName,
            WebSocketConnectionDiagnostics diagnostics)
        {
            ProviderId = providerId;
            ProviderDisplayName = displayName;
            _diagnostics = diagnostics;
        }

        public string ProviderId { get; }
        public string ProviderDisplayName { get; }
        public string ProviderDescription => "Diagnostics endpoint test provider.";
        public int ProviderPriority => 10;
        public ProviderCapabilities ProviderCapabilities { get; } = ProviderCapabilities.Streaming();

        public event Action<WebSocketConnectionDiagnostics>? ConnectionDiagnosticsChanged
        {
            add { }
            remove { }
        }

        public WebSocketConnectionDiagnostics GetConnectionDiagnosticsSnapshot() => _diagnostics;
    }

    private sealed class DiagnosticsJsonlStoragePolicy : Meridian.Storage.Interfaces.IStoragePolicy
    {
        private readonly string _rootPath;

        public DiagnosticsJsonlStoragePolicy(string rootPath)
        {
            _rootPath = rootPath;
        }

        public string GetPath(MarketEvent evt) => Path.Combine(_rootPath, $"{evt.Symbol}.jsonl");
    }

    private sealed class StubLeaseManager : ILeaseManager
    {
        private readonly CoordinationSnapshot _snapshot;

        public StubLeaseManager(CoordinationSnapshot snapshot)
        {
            _snapshot = snapshot;
        }

        public bool Enabled => _snapshot.Enabled;
        public string InstanceId => _snapshot.InstanceId;
        public Task<LeaseAcquireResult> TryAcquireAsync(string resourceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RenewAsync(string resourceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> ReleaseAsync(string resourceId, CancellationToken ct = default) => throw new NotSupportedException();
        public bool HoldsLease(string resourceId) => false;
        public Task<CoordinationSnapshot> GetSnapshotAsync(CancellationToken ct = default) => Task.FromResult(_snapshot);
    }
}
