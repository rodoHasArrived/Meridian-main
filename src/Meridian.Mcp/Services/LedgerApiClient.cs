using System.Net.Http;
using System.Net;
using System.Net.Http.Json;

namespace Meridian.Mcp.Services;

/// <summary>
/// Read-only bridge to the workstation's authenticated, tenant-scoped API: the ledger views and
/// the allowlisted operations reads. It only ever issues GET requests after sign-in.
/// </summary>
public sealed class LedgerApiClient
{
    private const string SessionCookieName = "mdc-session";
    private const int MaximumResponseCharacters = 1_048_576;
    private readonly HttpClient client;
    private readonly LedgerApiCredentials? _credentials;
    private readonly CookieContainer _cookies = new();
    private readonly SemaphoreSlim _signInGate = new(1, 1);

    public LedgerApiClient(HttpClient client, LedgerApiCredentials? credentials = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        ValidateAddress(client.BaseAddress);
        _credentials = credentials;
    }

    public async Task<string> ReadAsync(string runId, string view, IReadOnlyDictionary<string, string?>? query,
        CancellationToken ct, int? maxResponseCharacters = null)
    {
        ValidateSegment(runId, nameof(runId));
        if (maxResponseCharacters is <= 0 or > MaximumResponseCharacters)
            throw new ArgumentOutOfRangeException(nameof(maxResponseCharacters), "The response limit must be positive and cannot exceed the trial-balance tool's limit.");
        if (view is not ("entries" or "accounts" or "trial-balance" or "trial-balance/as-of" or "running-balance" or "integrity") && !view.StartsWith("symbols/", StringComparison.Ordinal))
            throw new ArgumentException("Unsupported ledger view.", nameof(view));
        var path = $"api/workstation/runs/{Uri.EscapeDataString(runId.Trim())}/ledger/{view}";
        if (query is not null)
        {
            var pairs = query.Where(pair => pair.Value is not null)
                .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}");
            path += "?" + string.Join('&', pairs);
        }
        return await SendReadAsync(path, ct, maxResponseCharacters).ConfigureAwait(false);
    }

    /// <summary>
    /// GET routes the operations tools may read. Every entry is a read the workstation already
    /// authorizes for the signed-in operator; nothing here can assign, resolve, approve or post.
    /// </summary>
    internal static readonly IReadOnlySet<string> OperationsReadRoutes = new HashSet<string>(StringComparer.Ordinal)
    {
        "api/workstation/operator/inbox",
        "api/workstation/operator/investigations",
        "api/workstation/operator/investigations/{investigationId}/freshness",
        "api/workstation/setup-assistant",
        "api/workstation/setup-assistant/page-readiness",
        "api/workstation/settings/feature-capabilities",
        "api/workstation/reconciliation/break-queue",
        "api/workstation/reconciliation/break-queue/{breakId}",
        "api/workstation/reconciliation/break-queue/{breakId}/audit",
        "api/fund-accounts/{accountId}/close-readiness",
        "api/workstation/security-master/securities",
        "api/workstation/security-master/securities/{securityId}",
        "api/workstation/security-master/securities/{securityId}/history",
        "api/execution/audit/search",
        "api/workstation/runs/history",
        "api/workstation/runs/{runId}/research-comparison",
        "api/workstation/runs/{runId}/revision-assessment",
        "api/workstation/runs/{runId}/strategy-version-diff",
        "api/workstation/runs/{runId}/review-packet",
        "api/workstation/runs/{runId}/attribution",
        "api/workstation/runs/{runId}/reviews",
        "api/workstation/runs/{runId}/monitoring",
        "api/workstation/run-reviews/queue",
        "api/workstation/runs/{runId}/deployment-drafts",
        "api/workstation/deployment-drafts/{draftId}",
        "api/execution/order-terms",
        "api/execution/health",
        "api/providers/capability-matrix",
        "api/providers/instrument-availability",
        "api/workstation/strategy/backtest-support",
        "api/workstation/portfolio/multi-asset-coverage",
        "api/portfolio/aggregate",
        "api/portfolio/exposure",
        "api/portfolio/symbols/{symbol}/exposure",
        "api/workstation/trading/readiness",
        "api/portfolio/cash-ladder/scenarios",
        "api/execution/sessions",
        "api/execution/sessions/{sessionId}/tca",
    };

    /// <summary>
    /// Reads one allowlisted operations route with the operator's session. Route values are
    /// validated as single path segments and escaped; responses are bounded like the trial balance.
    /// </summary>
    public Task<string> ReadOperationsAsync(string routeTemplate, IReadOnlyDictionary<string, string>? routeValues,
        IReadOnlyDictionary<string, string?>? query, CancellationToken ct)
    {
        if (!OperationsReadRoutes.Contains(routeTemplate))
            throw new ArgumentException("Unsupported operations read route.", nameof(routeTemplate));
        var path = routeTemplate;
        foreach (var (name, value) in routeValues ?? new Dictionary<string, string>())
        {
            var token = "{" + name + "}";
            if (!path.Contains(token, StringComparison.Ordinal))
                throw new ArgumentException($"Route value '{name}' is not part of the route.", nameof(routeValues));
            ValidateSegment(value, name);
            if (value.Any(char.IsControl))
                throw new ArgumentException("A route identifier must not contain control characters.", name);
            path = path.Replace(token, Uri.EscapeDataString(value.Trim()), StringComparison.Ordinal);
        }
        if (path.Contains('{'))
            throw new ArgumentException("Every route value is required.", nameof(routeValues));
        var pairs = (query ?? new Dictionary<string, string?>())
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!.Trim())}")
            .ToArray();
        if (pairs.Length > 0)
            path += "?" + string.Join('&', pairs);
        return SendReadAsync(path, ct, MaximumResponseCharacters);
    }

    public Task<string> ReadPeriodAsync(Guid periodId, string view, string? account, CancellationToken ct)
    {
        if (periodId == Guid.Empty || view is not ("journal-entries" or "trial-balance" or "accounts/running-balance"))
            throw new ArgumentException("A period and supported ledger view are required.");
        var path = $"api/ledger/periods/{periodId:D}/{view}";
        if (account is not null)
            path += "?account=" + Uri.EscapeDataString(account);
        return SendReadAsync(path, ct);
    }

    /// <summary>
    /// Reads the read-only accounting-policy selection explanation for a fund. The route is fixed and
    /// only known query keys are forwarded; it cannot create, activate or post anything.
    /// </summary>
    public Task<string> ReadAccountingPolicyResolutionAsync(IReadOnlyDictionary<string, string?> query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.TryGetValue("fundProfileId", out var fund) || string.IsNullOrWhiteSpace(fund))
            throw new ArgumentException("A fund profile is required.", nameof(query));
        var unknown = query.Keys.Where(key => !AccountingPolicyResolutionQueryKeys.Contains(key)).ToArray();
        if (unknown.Length > 0)
            throw new ArgumentException($"Unsupported accounting-policy query key '{unknown[0]}'.", nameof(query));
        var pairs = query.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!.Trim())}");
        return SendReadAsync("api/ledger/accounting-policies/resolution?" + string.Join('&', pairs), ct, MaximumResponseCharacters);
    }

    /// <summary>
    /// Reads the read-only comparison of two retained accounting-policy versions for a fund. The route
    /// is fixed and only known query keys are forwarded; it cannot create, activate or post anything.
    /// </summary>
    public Task<string> ReadAccountingPolicyComparisonAsync(IReadOnlyDictionary<string, string?> query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.TryGetValue("fundProfileId", out var fund) || string.IsNullOrWhiteSpace(fund))
            throw new ArgumentException("A fund profile is required.", nameof(query));
        var unknown = query.Keys.Where(key => !AccountingPolicyComparisonQueryKeys.Contains(key)).ToArray();
        if (unknown.Length > 0)
            throw new ArgumentException($"Unsupported accounting-policy comparison key '{unknown[0]}'.", nameof(query));
        var pairs = query.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!.Trim())}");
        return SendReadAsync("api/ledger/accounting-policies/comparison?" + string.Join('&', pairs), ct, MaximumResponseCharacters);
    }

    internal static readonly IReadOnlySet<string> AccountingPolicyComparisonQueryKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "fundProfileId", "accountingBasis", "baselinePolicyId", "baselineVersion", "candidatePolicyId", "candidateVersion",
        "candidateAccountingBasis", "sourceEventTypes"
    };

    internal static readonly IReadOnlySet<string> AccountingPolicyResolutionQueryKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "fundProfileId", "accountingBasis", "effectiveDate", "policyId", "policyVersion", "fundStructureNodeId",
        "instrumentId", "sourceEventId", "ruleId", "treatmentKind", "sourceEventType"
    };

    public Task<string> ReadCompletenessAsync(Guid ledgerBookId, Guid periodId, Guid aggregateId,
        string financialAccountId, string sourceKinds, string? sessionId, CancellationToken ct)
    {
        if (ledgerBookId == Guid.Empty || periodId == Guid.Empty || aggregateId == Guid.Empty)
            throw new ArgumentException("Book, period and aggregate identifiers are required.");
        var path = $"api/ledger/books/{ledgerBookId:D}/periods/{periodId:D}/completeness" +
            $"?aggregateId={aggregateId:D}&financialAccountId={Uri.EscapeDataString(financialAccountId)}&sourceKinds={Uri.EscapeDataString(sourceKinds)}";
        if (sessionId is not null)
            path += "&sessionId=" + Uri.EscapeDataString(sessionId);
        return SendReadAsync(path, ct);
    }

    private async Task<string> SendReadAsync(string path, CancellationToken ct, int? maxResponseCharacters = null)
    {
        var session = await EnsureSessionAsync(rejectedSession: null, ct).ConfigureAwait(false);
        using (var first = await SendSessionReadAsync(path, maxResponseCharacters.HasValue, ct).ConfigureAwait(false))
        {
            if (first.StatusCode != HttpStatusCode.Unauthorized)
            {
                first.EnsureSuccessStatusCode();
                return await ReadResponseAsync(first, maxResponseCharacters, ct).ConfigureAwait(false);
            }
        }

        // A revoked/expired server session may be replaced once. Permission/scope refusals never
        // trigger another sign-in or a fallback identity, and concurrent reads reuse a renewed cookie.
        await EnsureSessionAsync(session, ct).ConfigureAwait(false);
        using var renewed = await SendSessionReadAsync(path, maxResponseCharacters.HasValue, ct).ConfigureAwait(false);
        renewed.EnsureSuccessStatusCode();
        return await ReadResponseAsync(renewed, maxResponseCharacters, ct).ConfigureAwait(false);
    }

    private static async Task<string> ReadResponseAsync(HttpResponseMessage response, int? maxResponseCharacters, CancellationToken ct)
    {
        if (maxResponseCharacters is not { } limit)
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("The ledger response exceeds the MCP response size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var buffer = new char[limit + 1];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            count += read;
        }
        if (count > limit)
            throw new InvalidDataException("The ledger response exceeds the MCP response size limit.");
        return new string(buffer, 0, count);
    }

    private async Task<HttpResponseMessage> SendSessionReadAsync(string path, bool boundedResponse, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", _cookies.GetCookieHeader(client.BaseAddress!));
        return await client.SendAsync(request, boundedResponse ? HttpCompletionOption.ResponseHeadersRead
            : HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
    }

    private async Task<string> EnsureSessionAsync(string? rejectedSession, CancellationToken ct)
    {
        await _signInGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var token = _cookies.GetCookies(client.BaseAddress!)[SessionCookieName]?.Value;
            if (!string.IsNullOrWhiteSpace(token) && token != rejectedSession)
                return token;
            var credentials = _credentials ?? LedgerApiCredentials.FromEnvironment();
            if (!string.IsNullOrEmpty(credentials.SessionToken) && credentials.SessionToken != rejectedSession)
            {
                if (credentials.SessionToken.Length != 64 || !credentials.SessionToken.All(char.IsAsciiHexDigit))
                    throw new WorkstationSessionConfigurationException("MDC_LEDGER_SESSION_TOKEN must contain only the issued session token, without a cookie name or headers.");
                _cookies.Add(client.BaseAddress!, new Cookie(SessionCookieName, credentials.SessionToken, "/")
                { Secure = client.BaseAddress!.Scheme == Uri.UriSchemeHttps, HttpOnly = true });
                return credentials.SessionToken;
            }
            if (string.IsNullOrWhiteSpace(credentials.Username) || string.IsNullOrEmpty(credentials.Password))
                throw new WorkstationSessionConfigurationException("The configured Meridian operator session was refused or expired. Supply a new issued session token in MDC_LEDGER_SESSION_TOKEN or configure operator sign-in credentials.");
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/login")
            {
                Content = JsonContent.Create(new LedgerApiLoginRequest(credentials.Username, credentials.Password),
                    LedgerApiAuthenticationJsonContext.Default.LedgerApiLoginRequest)
            };
            // Some deployments protect the login transport with their existing API-key policy.
            // It is never forwarded on ledger reads and never supplies their company/tenant scope.
            if (!string.IsNullOrEmpty(credentials.ApiKey))
                request.Headers.Add("X-Api-Key", credentials.ApiKey);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                // A failed sign-in is not an answer about the data, so it never carries the read's status.
                throw new WorkstationSessionConfigurationException($"Meridian operator sign-in failed (HTTP {(int)response.StatusCode}). Check the configured ledger operator credentials and server login policy.");
            try
            {
                if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
                    foreach (var cookie in cookies)
                        _cookies.SetCookies(client.BaseAddress!, cookie);
            }
            catch (CookieException)
            {
                throw new WorkstationSessionConfigurationException("Meridian login returned invalid session cookies.");
            }
            token = _cookies.GetCookies(client.BaseAddress!)[SessionCookieName]?.Value;
            if (string.IsNullOrWhiteSpace(token) && client.BaseAddress!.Scheme == Uri.UriSchemeHttp)
            {
                var httpsOrigin = new UriBuilder(client.BaseAddress) { Scheme = Uri.UriSchemeHttps }.Uri;
                if (_cookies.GetCookies(httpsOrigin)[SessionCookieName]?.Secure == true)
                    throw new WorkstationSessionConfigurationException("Meridian issued a Secure session cookie. Use HTTPS in MDC_API_URL; loopback HTTP sign-in requires the server's declared LocalWorkstation posture and loopback connection. The Secure cookie will not be sent over HTTP.");
            }
            if (string.IsNullOrWhiteSpace(token) || token == rejectedSession)
                throw new WorkstationSessionConfigurationException("Meridian login did not issue a usable session cookie. A configured operator login is required for scoped ledger reads.");
            return token;
        }
        finally { _signInGate.Release(); }
    }

    /// <summary>
    /// Refuses a route identifier that is blank, too long, a dot segment or contains a path
    /// separator. Callers send the trimmed value, so the dot-segment check is made on the trimmed
    /// value too: <c>" .."</c> would otherwise pass here and reach the URL as <c>..</c>, which
    /// the HTTP client collapses into a different route.
    /// </summary>
    internal static void ValidateSegment(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Trim() is "." or ".." || value.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("A nonempty route identifier without path separators is required.", parameter);
    }

    public static HttpClient CreateHttpClient()
    {
        var address = Environment.GetEnvironmentVariable("MDC_API_URL") ?? "http://localhost:8080/";
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
            throw new WorkstationSessionConfigurationException("MDC_API_URL must be an absolute API URL.");
        ValidateAddress(uri);
        return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    private static void ValidateAddress(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new WorkstationSessionConfigurationException("MDC_API_URL must be an HTTPS API origin or a loopback HTTP origin, without credentials, query or fragment.");
    }
}
