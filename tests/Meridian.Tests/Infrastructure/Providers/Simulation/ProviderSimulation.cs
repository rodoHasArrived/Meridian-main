using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.Matchers;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>One ordered, bounded HTTP response. All fixture bodies and credentials must be synthetic
/// or an explicitly reviewed projection; there is no live recording or proxying.</summary>
internal sealed record SimulationStep(
    string Method, string Path, int Status, string Body,
    string? QueryName = null, string? QueryValue = null,
    string? HeaderName = null, string? HeaderValue = null,
    int DelayMilliseconds = 0, string? RetryAfter = null, string? RequestJsonSubset = null);

internal sealed record ProviderScenario(string Id, int Version, string Host, IReadOnlyList<SimulationStep> Steps)
{
    public string Digest => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { Id, Version, Host, Steps })));

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Version < 1 || Uri.CheckHostName(Host) != UriHostNameType.Dns
            || Steps.Count is < 1 or > 64)
            throw new ArgumentException("Invalid simulation scenario identity or size.");
        foreach (var step in Steps)
        {
            if (step.Method is not ("GET" or "POST" or "DELETE") || !step.Path.StartsWith('/')
                || step.Path.StartsWith("//", StringComparison.Ordinal)
                || step.Path.IndexOfAny(['*', '?', '\\', '#']) >= 0
                || step.Path.StartsWith("/__admin", StringComparison.OrdinalIgnoreCase)
                || step.Status is < 200 or > 599 || step.DelayMilliseconds is < 0 or > 10_000
                || step.Body.Length > 1_000_000 || step.RequestJsonSubset is { Length: > 16_384 } || (step.QueryName is null) != (step.QueryValue is null)
                || (step.HeaderName is null) != (step.HeaderValue is null))
                throw new ArgumentException("Invalid bounded simulation step.");
        }
    }
}

/// <summary>Isolated per-case WireMock state machine with a guarded loopback-only HTTP transport.
/// No proxy, redirect, production configuration, or real provider DNS is used.</summary>
internal sealed class ProviderSimulation : IDisposable
{
    private const string StepHeader = "X-Meridian-Simulation-Step";
    private readonly WireMockServer _server;
    private readonly ProviderScenario _scenario;
    private readonly Uri _loopback;
    private int _attempts;
    private int _matched;
    private int _invalid;

    public ProviderSimulation(ProviderScenario scenario)
    {
        scenario.Validate();
        _scenario = scenario with { Steps = Array.AsReadOnly(scenario.Steps.ToArray()) };
        _server = WireMockServer.Start();
        try
        {
            if (_server.Urls.Any(url => !new Uri(url).IsLoopback))
                throw new InvalidOperationException("Simulation must bind only to loopback.");
            _loopback = new Uri($"http://127.0.0.1:{_server.Ports.Single()}");
            for (var i = 0; i < _scenario.Steps.Count; i++)
            {
                var step = _scenario.Steps[i];
                var request = Request.Create().WithPath(step.Path);
                switch (step.Method)
                {
                    case "GET": request.UsingGet(); break;
                    case "POST": request.UsingPost(); break;
                    case "DELETE": request.UsingDelete(); break;
                }
                if (step.QueryName is not null)
                    request.WithParam(step.QueryName, step.QueryValue!);
                if (step.HeaderName is not null)
                    request.WithHeader(step.HeaderName, step.HeaderValue!);
                if (step.RequestJsonSubset is not null)
                    request.WithBody(new JsonPartialMatcher(step.RequestJsonSubset));
                var response = Response.Create().WithStatusCode(step.Status)
                    .WithHeader("Content-Type", "application/json")
                    .WithHeader(StepHeader, i.ToString(CultureInfo.InvariantCulture));
                if (step.Status != 204)
                    response.WithBody(step.Body);
                if (step.DelayMilliseconds > 0)
                    response.WithDelay(TimeSpan.FromMilliseconds(step.DelayMilliseconds));
                if (step.RetryAfter is not null)
                    response.WithHeader("Retry-After", step.RetryAfter);
                var mapping = _server.Given(request).InScenario("ordered-financial-replay");
                if (i > 0)
                    mapping.WhenStateIs(State(i));
                mapping.WillSetStateTo(State(i + 1)).RespondWith(response);
            }
        }
        catch
        {
            _server.Dispose();
            throw;
        }
    }

    private static string State(int step) => "step-" + step.ToString(CultureInfo.InvariantCulture);

    public HttpMessageHandler CreateHandler() => new GuardedLoopbackHandler(this);
    public HttpClient CreateClient() => new(CreateHandler()) { Timeout = TimeSpan.FromSeconds(15) };

    public int Attempts => Volatile.Read(ref _attempts);
    public int Matched => Volatile.Read(ref _matched);
    public bool Complete => Attempts == _scenario.Steps.Count && Matched == Attempts
        && Volatile.Read(ref _invalid) == 0;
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
                || original.UserInfo.Length != 0
                || original.AbsolutePath.StartsWith("/__admin", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref owner._invalid);
                throw new HttpRequestException("Simulation refused an unapproved origin.");
            }
            var index = Interlocked.Increment(ref owner._attempts) - 1;
            request.RequestUri = new UriBuilder(original)
            {
                Scheme = owner._loopback.Scheme, Host = owner._loopback.Host, Port = owner._loopback.Port
            }.Uri;
            var originalHost = request.Headers.Host;
            request.Headers.Host = null;
            try
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.Headers.TryGetValues(StepHeader, out var values)
                    && values.SequenceEqual([index.ToString(CultureInfo.InvariantCulture)]))
                    Interlocked.Increment(ref owner._matched);
                else
                    Interlocked.Increment(ref owner._invalid);
                response.Headers.Remove(StepHeader);
                return response;
            }
            finally
            {
                request.RequestUri = original;
                request.Headers.Host = originalHost;
            }
        }
    }
}
