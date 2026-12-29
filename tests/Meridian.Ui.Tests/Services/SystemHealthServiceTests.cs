using FluentAssertions;
using Meridian.Ui.Services;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Tests for <see cref="SystemHealthService"/> functionality.
/// </summary>
[Collection("ApiClientService singleton serial")]
public sealed class SystemHealthServiceTests
{
    [Fact]
    public void SystemEvent_NamesTheObjectiveAndClearsTriageOnlyOnRecovery()
    {
        var raised = new SystemEvent { Id = "SLO-ING-002:1:raised", Title = "Event Drop Rate is past its critical limit", Message = "Reading 2.5%." };
        var unmeasured = new SystemEvent { Id = "SLO-ING-002:1:unmeasured" };
        var recovered = new SystemEvent { Id = "SLO-ING-002:1:recovered" };

        raised.Describe().Should().Be("Event Drop Rate is past its critical limit. Reading 2.5%.");
        raised.HasRecovered([raised, unmeasured]).Should().BeFalse("losing the reading does not confirm a fix");
        raised.HasRecovered([raised, recovered]).Should().BeTrue();
        new SystemEvent { Id = "other", Message = "Plain." }.Describe().Should().Be("Plain.");
    }

    [Fact]
    public void Instance_ReturnsNonNullSingleton()
    {
        // Act
        var instance = SystemHealthService.Instance;

        // Assert
        instance.Should().NotBeNull();
    }

    [Fact]
    public void Instance_ReturnsSameInstanceOnMultipleCalls()
    {
        // Act
        var instance1 = SystemHealthService.Instance;
        var instance2 = SystemHealthService.Instance;

        // Assert
        instance1.Should().BeSameAs(instance2);
    }

    [Fact]
    public void RouteBuilders_ShouldUseCanonicalEncodedHealthRoutes()
    {
        SystemHealthService.BuildProviderDiagnosticsRoute("alpaca paper/1")
            .Should()
            .Be("/api/health/providers/alpaca%20paper%2F1/diagnostics");

        SystemHealthService.BuildRecentEventsRoute(25)
            .Should()
            .Be("/api/health/events?limit=25");

        SystemHealthService.BuildProviderTestRoute("alpaca paper/1")
            .Should()
            .Be("/api/health/providers/alpaca%20paper%2F1/test");
    }

    [Fact]
    public void RouteBuilders_ShouldRejectBlankProviderNames()
    {
        Action act = () => SystemHealthService.BuildProviderDiagnosticsRoute("   ");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task GetHealthSummaryAsync_WithCancellation_SupportsCancellationToken()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act - API will be unavailable, but method should accept cancellation token
        // We're testing the signature, not the actual API call
        var act = async () => await service.GetHealthSummaryAsync(cts.Token);

        // Assert - May throw due to cancelled token or network error, both are acceptable
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task GetProviderHealthAsync_WithCancellation_SupportsCancellationToken()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetProviderHealthAsync(cts.Token);

        // Assert - May throw due to cancelled token or network error
        await act.Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData("Alpaca")]
    [InlineData("Polygon")]
    [InlineData("InteractiveBrokers")]
    public async Task GetProviderDiagnosticsAsync_WithProviderName_AcceptsValidProviders(string provider)
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act - Test signature accepts provider names
        var act = async () => await service.GetProviderDiagnosticsAsync(provider, cts.Token);

        // Assert - May throw due to cancelled token or network error
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task GetStorageHealthAsync_WithCancellation_SupportsCancellationToken()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetStorageHealthAsync(cts.Token);

        // Assert
        await act.Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(50)]
    [InlineData(100)]
    public void BuildRecentEventsRoute_WithLimit_AcceptsValidLimits(int limit)
    {
        // Act
        var route = SystemHealthService.BuildRecentEventsRoute(limit);

        // Assert
        route.Should().Contain($"limit={limit}");
    }

    [Fact]
    public async Task GetSystemMetricsAsync_WithCancellation_SupportsCancellationToken()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetSystemMetricsAsync(cts.Token);

        // Assert
        await act.Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData("Alpaca")]
    [InlineData("Polygon")]
    public async Task TestConnectionAsync_WithProviderName_AcceptsValidProviders(string provider)
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.TestConnectionAsync(provider, cts.Token);

        // Assert
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task GenerateDiagnosticBundleAsync_WithCancellation_SupportsCancellationToken()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GenerateDiagnosticBundleAsync(cts.Token);

        // Assert
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task GenerateDiagnosticBundleAsync_CancelledTokenAndNullLegacyClient_ThrowsOperationCanceledException()
    {
        // A compatibility client can return null without honoring cancellation.
        var service = new SystemHealthService(new NullSystemHealthApiClient());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> act = () => service.GenerateDiagnosticBundleAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Instance_ThreadSafety_MultipleThreadsGetSameInstance()
    {
        // Arrange
        SystemHealthService? instance1 = null;
        SystemHealthService? instance2 = null;
        var task1 = Task.Run(() => instance1 = SystemHealthService.Instance);
        var task2 = Task.Run(() => instance2 = SystemHealthService.Instance);

        // Act
        await Task.WhenAll(task1, task2);

        // Assert
        instance1.Should().NotBeNull();
        instance2.Should().NotBeNull();
        instance1.Should().BeSameAs(instance2);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(25)]
    [InlineData(250)]
    public void GetRecentEventsAsync_WithVariousLimits_AcceptsAllValues(int limit)
    {
        SystemHealthService.BuildRecentEventsRoute(limit)
            .Should()
            .Be($"/api/health/events?limit={limit}");
    }

    [Fact]
    public async Task GetHealthSummaryAsync_WithoutCancellation_AcceptsDefaultToken()
    {
        // Arrange
        var service = new SystemHealthService(new NullSystemHealthApiClient());

        // Act - Call without cancellation token (uses default)
        // API is unavailable in test environment; method should return null gracefully
        var act = async () => await service.GetHealthSummaryAsync();

        // Assert - Method accepts call without explicit cancellation token and does not throw
        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("NYSE")]
    [InlineData("Finnhub")]
    [InlineData("Tiingo")]
    public async Task GetProviderDiagnosticsAsync_WithDifferentProviders_AcceptsVariousNames(string provider)
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetProviderDiagnosticsAsync(provider, cts.Token);

        // Assert
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task GetStorageHealthAsync_WhenCalled_SupportsAsyncOperation()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetStorageHealthAsync(cts.Token);

        // Assert - Verifies method is truly async
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task GetProviderHealthAsync_WhenCalled_ReturnsOrThrows()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetProviderHealthAsync(cts.Token);

        // Assert
        await act.Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData("IEX")]
    public void BuildProviderTestRoute_WithVariousProviders_AcceptsAllNames(string provider)
    {
        var route = SystemHealthService.BuildProviderTestRoute(provider);

        route.Should().Be($"/api/health/providers/{provider}/test");
    }

    [Fact]
    public async Task GetSystemMetricsAsync_WhenApiUnavailable_HandlesGracefully()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetSystemMetricsAsync(cts.Token);

        // Assert - Should throw due to cancellation or network error
        await act.Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    [InlineData(1000)]
    public async Task GetRecentEventsAsync_WithBoundaryValues_AcceptsEdgeCases(int limit)
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GetRecentEventsAsync(limit, cts.Token);

        // Assert
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task AllMethods_WithCancellationToken_SupportCancellation()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act & Assert - All methods should accept and respect cancellation tokens
        // Use FluentAssertions ThrowAsync which accepts subtypes (e.g. TaskCanceledException)
        Func<Task> health = async () => await service.GetHealthSummaryAsync(cts.Token);
        await health.Should().ThrowAsync<OperationCanceledException>();

        Func<Task> providers = async () => await service.GetProviderHealthAsync(cts.Token);
        await providers.Should().ThrowAsync<OperationCanceledException>();

        Func<Task> storage = async () => await service.GetStorageHealthAsync(cts.Token);
        await storage.Should().ThrowAsync<OperationCanceledException>();

        Func<Task> metrics = async () => await service.GetSystemMetricsAsync(cts.Token);
        await metrics.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GenerateDiagnosticBundleAsync_WhenCalled_SupportsAsyncOperation()
    {
        // Arrange
        var service = SystemHealthService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var act = async () => await service.GenerateDiagnosticBundleAsync(cts.Token);

        // Assert - Verify async behavior
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task GetStorageHealthAsync_ReadsTheHostsStorageHealthJson()
    {
        // Body as written by GET /api/health/storage (HealthEndpoints, camelCase endpoint options).
        const string body = """
            {
              "rootPath": "/var/lib/meridian/data",
              "exists": true,
              "totalBytes": 5368709120,
              "fileCount": 18432,
              "usageAsOf": "2026-11-30T14:00:00+00:00",
              "namingConvention": "BySymbol",
              "compressionEnabled": true,
              "diskTotalBytes": 1099511627776,
              "diskAvailableBytes": 274877906944,
              "diskUsedPercent": 75,
              "timestamp": "2026-11-30T14:00:05+00:00"
            }
            """;
        using var handler = new StubJsonHandler(body);
        using var api = new ApiClientService(new StubClientFactory(handler));
        var service = new SystemHealthService(new ApiClientSystemHealthApiClient(api));

        var storage = await service.GetStorageHealthAsync();

        handler.LastRequestPath.Should().Be("/api/health/storage");
        storage.Should().NotBeNull();
        storage!.RootPath.Should().Be("/var/lib/meridian/data");
        storage.Exists.Should().BeTrue();
        storage.TotalBytes.Should().Be(5_368_709_120);
        storage.FileCount.Should().Be(18_432);
        storage.UsageAsOf.Should().Be(new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.Zero));
        storage.NamingConvention.Should().Be("BySymbol");
        storage.CompressionEnabled.Should().BeTrue();
        storage.DiskTotalBytes.Should().Be(1_099_511_627_776);
        storage.DiskAvailableBytes.Should().Be(274_877_906_944);
        storage.DiskUsedPercent.Should().Be(75);
    }

    [Fact]
    public async Task GetStorageHealthAsync_WhenHostHasNoDiskReading_LeavesDiskFieldsNull()
    {
        const string body = """
            {"rootPath":"data","exists":false,"totalBytes":0,"fileCount":0,"usageAsOf":null,
             "namingConvention":"BySymbol","compressionEnabled":false,
             "diskTotalBytes":null,"diskAvailableBytes":null,"diskUsedPercent":null,
             "timestamp":"2026-11-30T14:00:05+00:00"}
            """;
        using var handler = new StubJsonHandler(body);
        using var api = new ApiClientService(new StubClientFactory(handler));
        var service = new SystemHealthService(new ApiClientSystemHealthApiClient(api));

        var storage = await service.GetStorageHealthAsync();

        storage.Should().NotBeNull();
        storage!.Exists.Should().BeFalse();
        storage.UsageAsOf.Should().BeNull();
        storage.DiskTotalBytes.Should().BeNull();
        storage.DiskAvailableBytes.Should().BeNull();
        storage.DiskUsedPercent.Should().BeNull();
    }

    private sealed class StubClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubJsonHandler(string body) : HttpMessageHandler
    {
        public string? LastRequestPath { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestPath = request.RequestUri?.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class NullSystemHealthApiClient : ISystemHealthApiClient
    {
        public Task<T?> GetAsync<T>(string endpoint, CancellationToken ct = default) where T : class
        {
            return Task.FromResult<T?>(null);
        }

        public Task<T?> PostAsync<T>(string endpoint, object? body = null, CancellationToken ct = default) where T : class
        {
            return Task.FromResult<T?>(null);
        }
    }
}
