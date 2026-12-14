using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.WebUtilities;
using WireMock.RequestBuilders;
using WireMock.Matchers;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Settings;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>Isolated per-case WireMock state machine with guarded loopback-only HTTP transport.</summary>
internal sealed class ProviderSimulation : IDisposable
{
    private const string StepHeader = "X-Meridian-Simulation-Step";
    private readonly WireMockServer _server;
    private readonly ProviderScenario _scenario;
    private readonly Uri _loopback;
    private int _attempts;
    private int _matched;
    private int _invalid;
    private int _inFlight;

    public ProviderSimulation(ProviderScenario scenario)
    {
        _scenario = scenario.Snapshot();
        Clock = new FakeTimeProvider(_scenario.EffectiveClock);
        _server = WireMockServer.Start(new WireMockServerSettings
        {
            StartAdminInterface = false,
            ReadStaticMappings = false,
            WatchStaticMappings = false,
            AllowPartialMapping = false,
            MaxRequestLogCount = 128
        });
        try
        {
            if (_server.Urls.Any(url => !new Uri(url).IsLoopback))
                throw new InvalidOperationException("Simulation must bind only to loopback.");
            _loopback = new Uri($"http://127.0.0.1:{_server.Ports.Single()}");
            for (var i = 0; i < _scenario.Steps.Count; i++)
            {
                var step = _scenario.Steps[i];
                var request = Request.Create().WithPath(new ExactMatcher(step.Path));
                switch (step.Method)
                {
                    case "GET":
                        request.UsingGet();
                        break;
                    case "POST":
                        request.UsingPost();
                        break;
                    case "DELETE":
                        request.UsingDelete();
                        break;
                    case "PATCH":
                        request.UsingPatch();
                        break;
                    case "PUT":
                        request.UsingPut();
                        break;
                }
                if (step.QueryName is not null)
                    request.WithParam(step.QueryName, new ExactMatcher(step.QueryValue!));
                if (step.HeaderName is not null)
                    request.WithHeader(step.HeaderName, new ExactMatcher(step.HeaderValue!));
                foreach (var pair in step.Query ?? new Dictionary<string, string>())
                    request.WithParam(pair.Key, new ExactMatcher(pair.Value));
                foreach (var pair in step.Headers ?? new Dictionary<string, string>())
                    request.WithHeader(pair.Key, new ExactMatcher(pair.Value));
                if (step.RequestJsonSubset is not null)
                    request.WithBody(new JsonPartialMatcher(step.RequestJsonSubset));
                var response = Response.Create().WithStatusCode(step.Status)
                    .WithHeader("Content-Type", step.ContentType).WithHeader(StepHeader, i.ToString(CultureInfo.InvariantCulture));
                if (step.Status != 204)
                    response.WithBody(step.Body);
                if (step.DelayMilliseconds > 0)
                    response.WithDelay(TimeSpan.FromMilliseconds(step.DelayMilliseconds));
                if (step.RetryAfter is not null)
                    response.WithHeader("Retry-After", step.RetryAfter);
                foreach (var pair in step.ResponseHeaders ?? new Dictionary<string, string>())
                    response.WithHeader(pair.Key, pair.Value);
                var mapping = _server.Given(request).InScenario("ordered-financial-replay");
                if (i > 0)
                    mapping.WhenStateIs(State(i));
                mapping.WillSetStateTo(State(i + 1)).RespondWith(response);
            }
        }
        catch { _server.Dispose(); throw; }
    }

    private static string State(int step) => "step-" + step.ToString(CultureInfo.InvariantCulture);
    public HttpMessageHandler CreateHandler() => new GuardedLoopbackHandler(this);
    public HttpClient CreateClient() => new(CreateHandler()) { Timeout = TimeSpan.FromSeconds(15) };
    public ProviderScenario Scenario => _scenario;
    public FakeTimeProvider Clock { get; }
    public int Attempts => Volatile.Read(ref _attempts);
    public int Matched => Volatile.Read(ref _matched);
    public bool Complete => Attempts == _scenario.Steps.Count && Matched == Attempts && Volatile.Read(ref _invalid) == 0;
    public string ScenarioId => _scenario.Id;
    public string ScenarioDigest => _scenario.Digest;
    public void Dispose() => _server.Dispose();

    private sealed class GuardedLoopbackHandler(ProviderSimulation owner) : DelegatingHandler(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var original = request.RequestUri ?? throw new InvalidOperationException("Missing simulation request URI.");
            if (!original.IsAbsoluteUri || original.Scheme != "https" || original.Port != 443
                || !string.Equals(original.Host, owner._scenario.Host, StringComparison.OrdinalIgnoreCase)
                || original.UserInfo.Length != 0 || original.Fragment.Length != 0
                || Uri.UnescapeDataString(original.AbsolutePath).StartsWith("/__admin", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref owner._invalid);
                throw new HttpRequestException("Simulation refused an unapproved origin.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref owner._inFlight, 1, 0) != 0)
            {
                Interlocked.Increment(ref owner._invalid);
                throw new HttpRequestException("An ordered scenario cannot accept concurrent requests.");
            }
            var index = Interlocked.Increment(ref owner._attempts) - 1;
            if (index >= owner._scenario.Steps.Count)
            {
                Interlocked.Increment(ref owner._invalid);
                Volatile.Write(ref owner._inFlight, 0);
                throw new HttpRequestException("Simulation request budget exhausted.");
            }
            request.RequestUri = new UriBuilder(original)
            { Scheme = owner._loopback.Scheme, Host = owner._loopback.Host, Port = owner._loopback.Port }.Uri;
            var originalHost = request.Headers.Host;
            request.Headers.Host = null;
            try
            {
                var step = owner._scenario.Steps[index];
                var query = QueryHelpers.ParseQuery(original.Query);
                var names = (step.Query?.Keys ?? Enumerable.Empty<string>())
                    .Concat(step.QueryName is null ? [] : new[] { step.QueryName });
                if (names.Any(name => query.TryGetValue(name, out var queryValues) && queryValues.Count != 1))
                {
                    Interlocked.Increment(ref owner._invalid);
                    throw new HttpRequestException("Simulation refused ambiguous repeated query parameters.");
                }
                var headerNames = (step.Headers?.Keys ?? Enumerable.Empty<string>())
                    .Concat(step.HeaderName is null ? [] : new[] { step.HeaderName });
                foreach (var name in headerNames)
                {
                    if (!request.Headers.TryGetValues(name, out var headerValues) && request.Content is not null)
                        request.Content.Headers.TryGetValues(name, out headerValues);
                    if (headerValues is not null && headerValues.Count() != 1)
                    {
                        Interlocked.Increment(ref owner._invalid);
                        throw new HttpRequestException("Simulation refused ambiguous repeated request headers.");
                    }
                }
                if (request.Content is not null)
                    await request.Content.LoadIntoBufferAsync(1_000_000, cancellationToken).ConfigureAwait(false);
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.Headers.TryGetValues(StepHeader, out var values)
                    && values.SequenceEqual([index.ToString(CultureInfo.InvariantCulture)]))
                {
                    Interlocked.Increment(ref owner._matched);
                    if (step.AdvanceClockTicks > 0)
                        owner.Clock.Advance(TimeSpan.FromTicks(step.AdvanceClockTicks));
                    if (step.Fault == SimulationTransportFault.TimeoutAfterResponse)
                    {
                        response.Dispose();
                        throw new TaskCanceledException("Synthetic response lost after the server accepted the request.", new TimeoutException());
                    }
                }
                else
                    Interlocked.Increment(ref owner._invalid);
                response.Headers.Remove(StepHeader);
                return response;
            }
            finally
            {
                request.RequestUri = original;
                request.Headers.Host = originalHost;
                Volatile.Write(ref owner._inFlight, 0);
            }
        }
    }
}
