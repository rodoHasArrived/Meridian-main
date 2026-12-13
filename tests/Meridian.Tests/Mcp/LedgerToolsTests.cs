using System.Net;
using System.Net.Http;
using FluentAssertions;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using Xunit;

namespace Meridian.Tests.Mcp;

public sealed class LedgerToolsTests
{
    [Fact]
    public async Task ReadTools_CallOnlyScopedLedgerGetRoutesWithEncodedQueryValues()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));
        await tools.GetRunningBalanceAsync("run-1", "Cash&other=value", financialAccountId: "");
        handler.Request!.Method.Should().Be(HttpMethod.Get);
        handler.Request.RequestUri!.AbsolutePath.Should().Be("/api/workstation/runs/run-1/ledger/running-balance");
        handler.Request.RequestUri.Query.Should().Contain("accountName=Cash%26other%3Dvalue").And.Contain("financialAccountId=");
        await tools.GetTrialBalanceAsync("run-1", "2026-01-02T00:00:00Z");
        handler.Request!.RequestUri!.AbsolutePath.Should().EndWith("trial-balance/as-of");
    }

    [Fact]
    public async Task ReadTools_StateAuthorizationRefusalAndRejectTraversal()
    {
        using var client = new HttpClient(new RecordingHandler(HttpStatusCode.Forbidden, "sensitive backend details")) { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));
        (await tools.GetAccountsAsync("run-1")).Should().Be(
            "Ledger accounts access refused by the workstation API. The configured operator session lacks the permission or scope; no identity other than the configured operator was tried.");
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetAccountsAsync("../other"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetSymbolLedgerAsync("run-1", ".."));
    }

    public static TheoryData<string> LedgerToolNames => new(LedgerReads.Keys.Order(StringComparer.Ordinal));

    /// <summary>One representative, valid call per ledger tool, keyed by its MCP name.</summary>
    private static readonly IReadOnlyDictionary<string, Func<LedgerTools, CancellationToken, Task<string>>> LedgerReads =
        new Dictionary<string, Func<LedgerTools, CancellationToken, Task<string>>>(StringComparer.Ordinal)
        {
            ["get_run_trial_balance"] = (tools, ct) => tools.GetRunTrialBalanceAsync("run-1", DateTimeOffset.Parse("2026-10-31T23:59:59Z"), ct),
            ["get_run_ledger_integrity"] = (tools, ct) => tools.GetRunLedgerIntegrityAsync("run-1", ct),
            ["get_posted_ledger_journal"] = (tools, ct) => tools.GetPostedJournalAsync(Period, ct),
            ["get_posted_trial_balance"] = (tools, ct) => tools.GetPostedTrialBalanceAsync(Period, ct),
            ["get_posted_running_balance"] = (tools, ct) => tools.GetPostedRunningBalanceAsync(Period, "1000", ct),
            ["explain_accounting_policy_resolution"] = (tools, ct) => tools.ExplainAccountingPolicyResolutionAsync("fund-1", ct: ct),
            ["compare_accounting_policy_versions"] = (tools, ct) => tools.CompareAccountingPolicyVersionsAsync("fund-1", "policy-1", "v1", "v2", ct: ct),
            ["get_ledger_completeness"] = (tools, ct) => tools.GetCompletenessAsync(Book, Period, Aggregate, "acct-1", ct: ct),
            ["get_ledger_journal"] = (tools, ct) => tools.GetJournalAsync("run-1", ct: ct),
            ["get_ledger_trial_balance"] = (tools, ct) => tools.GetTrialBalanceAsync("run-1", ct: ct),
            ["get_ledger_accounts"] = (tools, ct) => tools.GetAccountsAsync("run-1", ct: ct),
            ["get_ledger_running_balance"] = (tools, ct) => tools.GetRunningBalanceAsync("run-1", "Cash", ct: ct),
            ["get_symbol_ledger"] = (tools, ct) => tools.GetSymbolLedgerAsync("run-1", "ACME", ct: ct),
        };

    private static readonly Guid Period = Guid.Parse("3d2c1b0a-9f8e-4d7c-8b6a-5f4e3d2c1b0a");
    private static readonly Guid Book = Guid.Parse("a8d4c2e1-9b7f-4e6d-8c5b-3a2f1e0d9c8b");
    private static readonly Guid Aggregate = Guid.Parse("7c6b5a49-3827-4615-a4b3-c2d1e0f9a8b7");

    [Fact]
    public void FailureScenarios_CoverEveryLedgerTool()
    {
        typeof(LedgerTools).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Select(method => method.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false)
                .Cast<ModelContextProtocol.Server.McpServerToolAttribute>().SingleOrDefault()?.Name)
            .OfType<string>()
            .Should().BeEquivalentTo(LedgerReads.Keys, "a new ledger tool needs the same explicit failure statements");
    }

    [Theory]
    [MemberData(nameof(LedgerToolNames))]
    public async Task EveryLedgerTool_StatesRefusalInvisibilityAndServerFailure_WithoutTheResponseBody(string tool)
    {
        foreach (var (status, expected) in new[]
        {
            (HttpStatusCode.Forbidden, "access refused by the workstation API"),
            (HttpStatusCode.NotFound, "not visible"),
            (HttpStatusCode.BadRequest, "rejected by the workstation API as invalid"),
            (HttpStatusCode.ServiceUnavailable, "Nothing can be inferred from its absence"),
            (HttpStatusCode.InternalServerError, "HTTP 500"),
        })
        {
            using var client = new HttpClient(new RecordingHandler(status, "sensitive backend details")) { BaseAddress = new Uri("http://localhost/") };
            var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

            var result = await LedgerReads[tool](tools, CancellationToken.None);

            result.Should().Contain(expected, "{0} answered HTTP {1}", tool, (int)status).And.NotContain("sensitive");
        }
    }

    [Theory]
    [MemberData(nameof(LedgerToolNames))]
    public async Task EveryLedgerTool_SaysTheWorkstationIsUnreachable_RatherThanFailingUnexplained(string tool)
    {
        using var client = new HttpClient(new FailingHandler(_ => throw new HttpRequestException("connection refused 10.0.0.7"))) { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        var result = await LedgerReads[tool](tools, CancellationToken.None);

        result.Should().EndWith("unavailable: cannot reach the configured workstation API.").And.NotContain("10.0.0.7");
    }

    [Theory]
    [MemberData(nameof(LedgerToolNames))]
    public async Task EveryLedgerTool_NamesTheSettingToCorrect_WhenNoOperatorSessionIsConfigured(string tool)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        // A session setting that carries a cookie name is refused before any request is sent.
        var tools = new LedgerTools(new LedgerApiClient(client, new(sessionToken: "mdc-session=synthetic-secret-value")));

        var result = await LedgerReads[tool](tools, CancellationToken.None);

        result.Should().Contain("no usable workstation operator session").And.Contain("MDC_LEDGER_SESSION_TOKEN")
            .And.Contain("Nothing was read").And.NotContain("synthetic-secret-value");
        handler.Request.Should().BeNull();
    }

    [Fact]
    public async Task ClientTimeout_IsStatedAsSafeToRepeat_WhileCallerCancellationStillPropagates()
    {
        using var client = new HttpClient(new FailingHandler(async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        }))
        { BaseAddress = new Uri("http://localhost/"), Timeout = TimeSpan.FromMilliseconds(100) };
        var tools = new LedgerTools(new LedgerApiClient(client, new(sessionToken: new string('a', 64))));

        (await tools.GetAccountsAsync("run-1")).Should().Be(
            "Ledger accounts unavailable: the workstation API did not answer before the MCP client timeout. No data was returned. The call only signs in and reads, so repeating it is safe.");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.GetAccountsAsync("run-1", ct: cancelled.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FailedSignIn_IsNeverStatedAsARefusalOrAbsenceOfTheData(HttpStatusCode loginStatus)
    {
        var reads = 0;
        using var client = new HttpClient(new FailingHandler(_ =>
        {
            reads++;
            return Task.FromResult(new HttpResponseMessage(loginStatus) { Content = new StringContent("sensitive login detail") });
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        var result = await tools.GetRunTrialBalanceAsync("run-1", DateTimeOffset.Parse("2026-10-31T23:59:59Z"));

        result.Should().Be("Trial balance unavailable: the MCP server has no usable workstation operator session. " +
            $"Meridian operator sign-in failed (HTTP {(int)loginStatus}). Check the configured ledger operator credentials and server login policy. " +
            "Nothing was read, so nothing can be inferred about the data.");
        reads.Should().Be(1, "only the sign-in was attempted");
    }

    [Fact]
    public async Task RefusedIssuedSessionWithoutSignInCredentials_AsksForANewSession_NotForMorePermission()
    {
        using var client = new HttpClient(new RecordingHandler(HttpStatusCode.Unauthorized, "sensitive")) { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new(sessionToken: new string('a', 64))));

        var result = await tools.GetAccountsAsync("run-1");

        result.Should().Contain("no usable workstation operator session").And.Contain("refused or expired")
            .And.Contain("MDC_LEDGER_SESSION_TOKEN").And.NotContain("lacks the permission").And.NotContain(new string('a', 64));
    }

    [Theory]
    [InlineData(-1, 500, "offset must be 0 or greater.", "offset")]
    [InlineData(0, 10001, "limit must be between 1 and 10000.", "limit")]
    public async Task PagingBounds_NameTheParameterThatIsOutOfRange(int offset, int limit, string message, string parameter)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        foreach (var read in new Func<Task<string>>[]
        {
            () => tools.GetJournalAsync("run-1", offset: offset, limit: limit),
            () => tools.GetSymbolLedgerAsync("run-1", "ACME", offset: offset, limit: limit),
        })
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(read);
            error.ParamName.Should().Be(parameter);
            error.Message.Should().StartWith(message);
        }
        handler.Request.Should().BeNull();
    }

    [Fact]
    public async Task UnexpectedFailure_IsNotRewordedAsAStatement()
    {
        using var client = new HttpClient(new FailingHandler(_ => throw new InvalidOperationException("internal detail"))) { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new(sessionToken: new string('a', 64))));

        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.GetAccountsAsync("run-1"));
    }

    [Fact]
    public async Task TrialBalance_UsesIssuedSessionApiReadAndEscapesRunIdentifier()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{\"lines\":[]}");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        var result = await tools.GetRunTrialBalanceAsync("run?x=y", DateTimeOffset.Parse("2026-01-31T23:59:59Z"));

        result.Should().Be("{\"lines\":[]}");
        handler.Request!.RequestUri!.AbsolutePath.Should().Contain("run%3Fx%3Dy/ledger/trial-balance");
        handler.Request.RequestUri.Query.Should().StartWith("?asOf=");
        handler.Request.Headers.GetValues("Cookie").Single().Should().Contain("mdc-session=");
        handler.Request.Headers.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "refused")]
    [InlineData(HttpStatusCode.NotFound, "unavailable")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task TrialBalance_RefusalDoesNotDiscloseResponseBody(HttpStatusCode status, string expected)
    {
        using var client = new HttpClient(new RecordingHandler(status, "sensitive backend details")) { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        var result = await tools.GetRunTrialBalanceAsync("run", DateTimeOffset.UtcNow);

        result.Should().Contain(expected).And.NotContain("sensitive");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrialBalance_RefusesResponseAboveTheMcpSizeLimit(bool unknownLength)
    {
        using var client = new HttpClient(new RecordingHandler(HttpStatusCode.OK, new string('x', 1_048_577), unknownLength))
        {
            BaseAddress = new Uri("http://localhost/")
        };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        var result = await tools.GetRunTrialBalanceAsync("run", DateTimeOffset.UtcNow);

        result.Should().Contain("exceeds the MCP response size limit");
    }

    [Fact]
    public async Task TrialBalance_ResponseExactlyAtTheMcpSizeLimitIsReturned()
    {
        var content = new string('x', 1_048_576);
        using var client = new HttpClient(new RecordingHandler(HttpStatusCode.OK, content, unknownLength: true))
        {
            BaseAddress = new Uri("http://localhost/")
        };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        (await tools.GetRunTrialBalanceAsync("run", DateTimeOffset.UtcNow)).Should().Be(content);
    }

    [Fact]
    public async Task ReadTools_ExistingViewsRetainUncappedResponses()
    {
        var content = new string('x', 1_048_577);
        using var client = new HttpClient(new RecordingHandler(HttpStatusCode.OK, content, unknownLength: true))
        {
            BaseAddress = new Uri("http://localhost/")
        };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        (await tools.GetAccountsAsync("run")).Should().Be(content);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1_048_577)]
    public async Task ReadTools_CallerCannotDisableOrRaiseTheResponseLimit(int limit)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var api = new LedgerApiClient(client, new("synthetic-operator", "synthetic-password"));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => api.ReadAsync("run", "accounts", null,
            CancellationToken.None, maxResponseCharacters: limit));
        handler.Request.Should().BeNull();
    }

    [Fact]
    public async Task TrialBalance_StillBoundsTheResponseAfterSessionRenewal()
    {
        var handler = new RenewalHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var tools = new LedgerTools(new LedgerApiClient(client, new("synthetic-operator", "synthetic-password")));

        var result = await tools.GetRunTrialBalanceAsync("run", DateTimeOffset.UtcNow);

        result.Should().Contain("exceeds the MCP response size limit");
        handler.LoginCount.Should().Be(2);
        handler.ReadCount.Should().Be(2);
        handler.SessionCookies.Should().OnlyHaveUniqueItems();
    }

    private sealed class RecordingHandler(HttpStatusCode status, string content = "[]", bool unknownLength = false) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/login")
            {
                var login = new HttpResponseMessage(HttpStatusCode.OK);
                login.Headers.Add("Set-Cookie", $"mdc-session={new string('A', 64)}; Path=/; HttpOnly");
                return Task.FromResult(login);
            }
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = unknownLength ? new UnknownLengthContent(content) : new StringContent(content)
            });
        }
    }

    private sealed class FailingHandler(Func<CancellationToken, Task<HttpResponseMessage>> fail) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => fail(ct);
    }

    private sealed class UnknownLengthContent(string value) : HttpContent
    {
        private readonly byte[] _bytes = System.Text.Encoding.UTF8.GetBytes(value);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes).AsTask();

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new MemoryStream(_bytes, writable: false));
    }

    private sealed class RenewalHandler : HttpMessageHandler
    {
        public int LoginCount { get; private set; }
        public int ReadCount { get; private set; }
        public List<string> SessionCookies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/login")
            {
                var login = new HttpResponseMessage(HttpStatusCode.OK);
                login.Headers.Add("Set-Cookie", $"mdc-session={new string((char)('A' + LoginCount++), 64)}; Path=/; HttpOnly");
                return Task.FromResult(login);
            }
            SessionCookies.Add(request.Headers.GetValues("Cookie").Single());
            var first = ReadCount++ == 0;
            return Task.FromResult(new HttpResponseMessage(first ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = first ? new StringContent("expired") : new UnknownLengthContent(new string('x', 1_048_577))
            });
        }
    }
}
