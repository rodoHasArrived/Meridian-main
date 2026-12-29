using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The warm-up moves the cost of building endpoints out of the first request without changing what
/// a request does, and never outlives or fails the host.
/// </summary>
[Trait("Category", "Unit")]
public sealed class EndpointWarmupTests
{
    [Fact]
    public async Task RequestContracts_AreResolvedBeforeTheFirstRequest_AndNotAgainByIt()
    {
        var resolved = new ConcurrentQueue<Type>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolver = new RecordingResolver(resolved));
        await using var app = builder.Build();
        app.MapPost("/orders", (OrderRequest request) => Results.Text($"{request.Symbol}:{request.Limit.Price}"));
        app.MapGroup("/group").MapPost("/notes", (NoteRequest request) => Results.Text(request.Text));

        var warmup = EndpointWarmup.Start(((IEndpointRouteBuilder)app).DataSources, workers: 2, NullLogger.Instance);
        await warmup!.Completion;

        // Nested contracts too: they are most of the work.
        resolved.Should().Contain([typeof(OrderRequest), typeof(LimitRequest), typeof(NoteRequest)]);
        resolved.Clear();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var order = await client.PostAsJsonAsync("/orders", new OrderRequest("MSFT", new LimitRequest(410.25m)));
        order.StatusCode.Should().Be(HttpStatusCode.OK);
        (await order.Content.ReadAsStringAsync()).Should().Be("MSFT:410.25");
        using var note = await client.PostAsJsonAsync("/group/notes", new NoteRequest("checked"));
        (await note.Content.ReadAsStringAsync()).Should().Be("checked");
        resolved.Should().NotContain([typeof(OrderRequest), typeof(LimitRequest), typeof(NoteRequest)]);
    }

    [Fact]
    public async Task AFailingRouteGroup_IsLogged_AndDoesNotFaultTheWarmup()
    {
        var logger = new RecordingLogger();
        var failing = new StubDataSource(static () => throw new InvalidOperationException("bad route"));

        await EndpointWarmup.Start([failing], workers: 1, logger)!.Completion;

        logger.Levels.Should().Equal(LogLevel.Warning);
    }

    [Fact]
    public async Task Stop_WaitsForTheGroupBeingBuilt_AndStartsNoOther()
    {
        using var building = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var secondBuilt = false;
        var first = new StubDataSource(() =>
        {
            building.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        });
        var logger = new RecordingLogger();
        var warmup = EndpointWarmup.Start([first, new StubDataSource(() => secondBuilt = true)], workers: 1, logger)!;
        building.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

        var stop = warmup.StopAsync();
        stop.IsCompleted.Should().BeFalse("the group being built still uses the host's services");
        release.Set();
        await stop.WaitAsync(TimeSpan.FromSeconds(30));

        secondBuilt.Should().BeFalse();
        logger.Levels.Should().BeEmpty("stopping is not a failure");
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(4, 2)]
    [InlineData(64, 4)]
    public void WorkersFor_LeavesProcessorsForTheRestOfStartup(int processors, int expected)
        => EndpointWarmup.WorkersFor(processors).Should().Be(expected);

    [Fact]
    public void Start_WithoutWorkers_DoesNothing()
        => EndpointWarmup.Start([new StubDataSource(static () => throw new InvalidOperationException())], 0, NullLogger.Instance)
            .Should().BeNull();

    public sealed record OrderRequest(string Symbol, LimitRequest Limit);

    public sealed record LimitRequest(decimal Price);

    public sealed record NoteRequest(string Text);

    private sealed class RecordingResolver(ConcurrentQueue<Type> resolved) : DefaultJsonTypeInfoResolver
    {
        public override JsonTypeInfo GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            resolved.Enqueue(type);
            return base.GetTypeInfo(type, options);
        }
    }

    private sealed class StubDataSource(Action onBuild) : EndpointDataSource
    {
        public override IReadOnlyList<Endpoint> Endpoints
        {
            get
            {
                onBuild();
                return [];
            }
        }

        public override IChangeToken GetChangeToken() => NullChangeToken.Singleton;
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<LogLevel> Levels { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel > LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Levels.Enqueue(logLevel);
        }
    }
}
