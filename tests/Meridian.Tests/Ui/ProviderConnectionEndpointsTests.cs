using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Application.Config.Credentials;
using Meridian.DataIntegration.Credentials;
using Meridian.DataIntegration.AccountingSystem;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;
using Meridian.Contracts.AccountingSystem;
using Meridian.Identity.Auth;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Integrity;
using Meridian.ProviderSdk.AccountingSystem;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Meridian.Tests.Ui;

[Collection(AlpacaCredentialEnvironmentCollection.Name)]
public sealed class ProviderConnectionEndpointsTests
{
    [Fact]
    public async Task GetProviderConnections_WithoutManageCredentials_ReturnsForbidden()
    {
        await using var app = await CreateAppAsync(_ => { }, UserPermission.ViewTrades);

        var response = await app.GetTestClient().GetAsync("/api/providers/connections");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetProviderConnections_WithoutTenantScope_ReturnsForbidden()
    {
        await using var app = await CreateAppAsync(
            _ => { },
            UserPermission.ManageCredentials,
            includeTenantScope: false);

        var response = await app.GetTestClient().GetAsync("/api/providers/connections");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PutProviderCredentials_SavesEncryptedCredentialAndReturnsMaskedStatus()
    {
        using var env = AlpacaEnvScope.Clear();
        await using var app = await CreateAppAsync(_ => { });
        var store = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();

        var response = await app.GetTestClient().PutAsync(
            "/api/providers/alpaca/credentials",
            JsonContent(new
            {
                credentials = new
                {
                    KeyId = "endpoint-key",
                    SecretKey = "endpoint-secret"
                },
                environment = "paper"
            }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync<ProviderCredentialMutationResultDto>(response);
        result.ProviderId.Should().Be("alpaca");
        result.CredentialSource.Should().Be(ProviderCredentialSourceDto.LocalEncryptedStore);
        result.MaskedKeyPreview.Should().NotContain("endpoint-key");
        result.Warnings.Should().Contain(warning => warning.Contains("environment variables were not changed", StringComparison.OrdinalIgnoreCase));
        Environment.GetEnvironmentVariable(AlpacaCredentialEnvironment.KeyIdName).Should().NotBe("endpoint-key");
        Environment.GetEnvironmentVariable(AlpacaCredentialEnvironment.SecretKeyName).Should().NotBe("endpoint-secret");

        var rawVault = await File.ReadAllTextAsync(store.VaultPath);
        rawVault.Should().NotContain("endpoint-key");
        rawVault.Should().NotContain("endpoint-secret");

        var listResponse = await app.GetTestClient().GetAsync("/api/providers/connections");
        var listJson = await listResponse.Content.ReadAsStringAsync();
        listJson.Should().Contain("\"providerId\":\"alpaca\"");
        listJson.Should().NotContain("endpoint-key");
        listJson.Should().NotContain("endpoint-secret");
    }

    [Fact]
    public async Task PutProviderCredentials_UnknownCredentialFields_ReturnsBadRequestWithoutPersistingValues()
    {
        await using var app = await CreateAppAsync(_ => { });
        var store = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await app.GetTestClient().PutAsync(
            "/api/providers/alpaca/credentials",
            JsonContent(new { credentials = new { KeyId = "safe-key", SecretKey = "safe-secret" }, environment = "paper" }));

        var response = await app.GetTestClient().PutAsync(
            "/api/providers/alpaca/credentials",
            JsonContent(new { credentials = new { KeyId = "replacement-key", AccessToken = "unknown-secret" }, environment = "paper" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("AccessToken");
        var read = await store.ReadForProviderAsync("alpaca");
        read.Should().NotBeNull();
        read!.Get("KeyId").Should().Be("safe-key");
        read.Get("AccessToken").Should().BeNull();

        var vaultText = await File.ReadAllTextAsync(store.VaultPath);
        var auditText = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(store.VaultPath)!, "provider-credentials.audit.jsonl"));
        vaultText.Should().NotContain("unknown-secret");
        auditText.Should().NotContain("AccessToken");
        auditText.Should().NotContain("unknown-secret");
    }

    [Fact]
    public async Task PutProviderCredentials_KnownCredentialFields_AreCaseInsensitive()
    {
        await using var app = await CreateAppAsync(_ => { });
        var store = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();

        var response = await app.GetTestClient().PutAsync(
            "/api/providers/alpaca/credentials",
            JsonContent(new { credentials = new { keyid = "case-key", SECRETKEY = "case-secret" }, environment = "paper" }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var read = await store.ReadForProviderAsync("alpaca");
        read.Should().NotBeNull();
        read!.Credentials.Keys.Should().BeEquivalentTo(["KeyId", "SecretKey"]);
        read.Get("KeyId").Should().Be("case-key");
        read.Get("SecretKey").Should().Be("case-secret");
    }

    [Fact]
    public async Task PutProviderCredentials_BlankKnownCredentialField_RemovesExistingValue()
    {
        await using var app = await CreateAppAsync(_ => { });
        var store = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await app.GetTestClient().PutAsync(
            "/api/providers/alpaca/credentials",
            JsonContent(new { credentials = new { KeyId = "keep-key", SecretKey = "remove-secret" }, environment = "paper" }));

        var response = await app.GetTestClient().PutAsync(
            "/api/providers/alpaca/credentials",
            JsonContent(new { credentials = new { secretkey = "" }, environment = "paper" }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var read = await store.ReadForProviderAsync("alpaca");
        read.Should().NotBeNull();
        read!.Get("KeyId").Should().Be("keep-key");
        read.Get("SecretKey").Should().BeNull();
        var result = await ReadAsync<ProviderCredentialMutationResultDto>(response);
        result.CredentialState.Should().Be(ProviderCredentialStateDto.Partial);
    }


    [Fact]
    public async Task PostProviderVerify_UsesStoredAlpacaCredentialsAndRecordsAccount()
    {
        using var env = AlpacaEnvScope.Clear();
        HttpRequestMessage? capturedRequest = null;
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IHttpClientFactory>(_ => new StubHttpClientFactory(new CapturingStubHandler(
                request => capturedRequest = request,
                new StringContent("{\"account_number\":\"PA-CENTER\"}", Encoding.UTF8, "application/json"))));
        });

        await app.GetTestClient().PutAsync(
            "/api/providers/alpaca/credentials",
            JsonContent(new
            {
                credentials = new
                {
                    KeyId = "verify-key",
                    SecretKey = "verify-secret"
                },
                environment = "paper"
            }));

        var response = await app.GetTestClient().PostAsync("/api/providers/alpaca/verify", JsonContent(new { }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync<ProviderCredentialVerificationResultDto>(response);
        result.Success.Should().BeTrue();
        result.VerificationState.Should().Be(ProviderVerificationStateDto.Verified);
        result.ExternalAccountId.Should().Be("PA-CENTER");
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Headers.GetValues("APCA-API-KEY-ID").Should().ContainSingle().Which.Should().Be("verify-key");

        var rows = await ReadAsync<ProviderConnectionRowDto[]>(
            await app.GetTestClient().GetAsync("/api/providers/connections"));
        rows.Single(row => row.ProviderId == "alpaca").Should().Match<ProviderConnectionRowDto>(row =>
            row.CredentialState == ProviderCredentialStateDto.Verified &&
            row.ExternalAccountId == "PA-CENTER");
    }

    [Fact]
    public async Task DeleteProviderCredentials_RemovesLocalStore()
    {
        await using var app = await CreateAppAsync(_ => { });
        await app.GetTestClient().PutAsync(
            "/api/providers/polygon/credentials",
            JsonContent(new { credentials = new { ApiKey = "polygon-secret" } }));

        var response = await app.GetTestClient().DeleteAsync("/api/providers/polygon/credentials");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync<ProviderCredentialMutationResultDto>(response);
        result.CredentialState.Should().Be(ProviderCredentialStateDto.Missing);
        result.CredentialSource.Should().Be(ProviderCredentialSourceDto.None);
    }

    [Fact]
    public async Task PostProviderVerify_DelegatesQuickBooksOnlineAccountingVerifier()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IAccountingSystemProvider>(sp =>
                new FakeQuickBooksAccountingVerifier(sp.GetRequiredService<IProviderCredentialStore>()));
        });

        await app.GetTestClient().PutAsync(
            "/api/providers/quickbooks/credentials",
            JsonContent(new
            {
                credentials = new
                {
                    ClientId = "qbo-client-id",
                    ClientSecret = "qbo-client-secret",
                    RefreshToken = "qbo-refresh-token",
                    RealmId = "9130359087654321",
                    CompanyName = "Meridian-Dev"
                },
                environment = "sandbox"
            }));

        var response = await app.GetTestClient().PostAsync("/api/providers/quickbooks/verify", JsonContent(new { }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync<ProviderCredentialVerificationResultDto>(response);
        result.Success.Should().BeTrue();
        result.VerificationState.Should().Be(ProviderVerificationStateDto.Verified);
        result.ExternalAccountId.Should().Be("9130359087654321");

        var rows = await ReadAsync<ProviderConnectionRowDto[]>(
            await app.GetTestClient().GetAsync("/api/providers/connections"));
        var quickBooks = rows.Single(row => row.ProviderId == "quickbooks");
        quickBooks.Should().Match<ProviderConnectionRowDto>(row =>
            row.CredentialState == ProviderCredentialStateDto.Verified &&
            row.ExternalAccountId == "9130359087654321" &&
            row.Capability == ProviderConnectionCapabilityDto.AccountingSystem);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "ClientId" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "ClientSecret" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "RefreshToken" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "RealmId" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Text);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "CompanyName" &&
            !field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Text);
        quickBooks.EnvironmentOptions.Should().Contain(option => option.Value == "sandbox" && option.IsDefault);
        quickBooks.EnvironmentOptions.Should().Contain(option => option.Value == "production");

        var rawConnections = await app.GetTestClient().GetStringAsync("/api/providers/connections");
        rawConnections.Should().NotContain("qbo-client-id");
        rawConnections.Should().NotContain("qbo-client-secret");
        rawConnections.Should().NotContain("qbo-refresh-token");
    }

    [Fact]
    public async Task CredentialMutationAudit_UsesAuthenticatedActorForSaveVerifyAndDelete()
    {
        using var env = AlpacaEnvScope.Clear();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(new CapturingStubHandler(_ => { }, new StringContent("{\"account_number\":\"audit-account\"}", Encoding.UTF8, "application/json")))));
        var client = app.GetTestClient();
        var save = await client.PutAsync("/api/providers/alpaca/credentials", new StringContent(
            """{"credentials":{"KeyId":"audit-test-key","SecretKey":"audit-test-secret"},"environment":"paper","requestedBy":"forged-operator"}""", Encoding.UTF8, "application/json"));
        save.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/providers/alpaca/verify", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync("/api/providers/alpaca/credentials")).StatusCode.Should().Be(HttpStatusCode.OK);
        var store = app.Services.GetRequiredService<IProviderCredentialStore>();
        var auditPath = Path.Combine(Path.GetDirectoryName(store.VaultPath)!, "provider-credentials.audit.jsonl");
        var entries = (await File.ReadAllLinesAsync(auditPath)).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        entries.Should().HaveCount(3);
        entries.Should().OnlyContain(entry => entry.GetProperty("actor").GetString() == "provider-ops");
        entries.Select(entry => entry.GetProperty("action").GetString()).Should().Equal("save", "verify-success", "delete");
    }

    [Theory]
    [InlineData("polygon")]
    [InlineData("tiingo")]
    [InlineData("finnhub")]
    public async Task CredentialPresence_DoesNotCreateVerificationEvidence(string providerId)
    {
        await using var app = await CreateAppAsync(_ => { });
        var client = app.GetTestClient();
        (await client.PutAsync($"/api/providers/{providerId}/credentials", JsonContent(new { credentials = new { ApiKey = "presence-only-key" } })))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var store = app.Services.GetRequiredService<IProviderCredentialStore>();
        var before = await File.ReadAllTextAsync(store.VaultPath);
        var result = await ReadAsync<ProviderCredentialVerificationResultDto>(await client.PostAsync($"/api/providers/{providerId}/verify", null));
        result.Success.Should().BeFalse();
        result.VerificationState.Should().Be(ProviderVerificationStateDto.NotVerified);
        result.LastVerifiedAt.Should().BeNull();
        result.ExternalAccountId.Should().BeNull();
        (await store.ReadForProviderAsync(providerId))!.LastVerifiedAt.Should().BeNull();
        (await File.ReadAllTextAsync(store.VaultPath)).Should().Be(before);
    }

    [Fact]
    public async Task CredentialSave_WithoutAuthenticatedActorCannotUseRequestedByAsIdentity()
    {
        await using var app = await CreateAppAsync(_ => { }, includeActor: false);
        var response = await app.GetTestClient().PutAsync("/api/providers/polygon/credentials", new StringContent(
            """{"credentials":{"apiKey":"audit-test-key"},"requestedBy":"forged-operator"}""", Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        File.Exists(app.Services.GetRequiredService<IProviderCredentialStore>().VaultPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("http")]
    [InlineData("transport")]
    [InlineData("json")]
    [InlineData("missing-account")]
    public async Task VerificationFailure_RedactsProviderDetailsRejectsMissingIdentityAndCanRetry(string failureKind)
    {
        using var env = AlpacaEnvScope.Clear();
        const string secret = "provider-echoed-secret";
        var logger = new VerificationLogger();
        using var handler = new VerificationRecoveryHandler(failureKind, secret);
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler));
            services.AddSingleton<ILogger<ProviderConnectionLifecycleService>>(logger);
        });
        var client = app.GetTestClient();
        (await client.PutAsync("/api/providers/alpaca/credentials", JsonContent(new
        {
            credentials = new { KeyId = "verify-key", SecretKey = "verify-secret" },
            environment = "paper"
        }))).StatusCode.Should().Be(HttpStatusCode.OK);

        var failedResponse = await client.PostAsync("/api/providers/alpaca/verify", null);
        var failedJson = await failedResponse.Content.ReadAsStringAsync();
        failedJson.Should().NotContain(secret);
        var failed = await ReadAsync<ProviderCredentialVerificationResultDto>(failedResponse);
        failed.Success.Should().BeFalse();
        failed.VerificationState.Should().Be(ProviderVerificationStateDto.Failed);
        failed.Health.Should().Be(ProviderContinuityHealthDto.Blocked);
        failed.LastError.Should().Be("Alpaca account verification failed.");
        failed.ExternalAccountId.Should().BeNull();
        var store = app.Services.GetRequiredService<IProviderCredentialStore>();
        var retained = await store.ReadForProviderAsync("alpaca");
        retained!.LastError.Should().Be(failed.LastError);
        retained.ExternalAccountId.Should().BeNull();
        logger.Messages.Should().NotBeEmpty().And.OnlyContain(message => !message.Contains(secret));
        logger.Exceptions.Should().OnlyContain(exception => exception == null);

        var recovered = await ReadAsync<ProviderCredentialVerificationResultDto>(await client.PostAsync("/api/providers/alpaca/verify", null));
        recovered.Success.Should().BeTrue();
        recovered.ExternalAccountId.Should().Be("PA-RECOVERED");
        (await store.GetStatusAsync("alpaca")).AuditMetadata["lastVerifiedBy"].Should().Be("provider-ops");
    }

    [Theory]
    [InlineData(false, "replaced", true)]
    [InlineData(false, "replaced", false)]
    [InlineData(false, "deleted", true)]
    [InlineData(false, "deleted", false)]
    [InlineData(false, "recreated", true)]
    [InlineData(false, "recreated", false)]
    [InlineData(true, "replaced", true)]
    [InlineData(true, "replaced", false)]
    [InlineData(true, "deleted", true)]
    [InlineData(true, "deleted", false)]
    [InlineData(true, "recreated", true)]
    [InlineData(true, "recreated", false)]
    public async Task AlpacaVerification_CredentialChangesRejectTheInFlightResultWithoutMutation(
        bool scoped, string transition, bool providerSucceeds)
    {
        using var env = AlpacaEnvScope.Clear();
        using var handler = new PausedVerificationHandler(providerSucceeds);
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(handler)));
        if (scoped)
            await RetainConnectionAsync(app, "owned", "provider-tenant", "alpaca", "account-a", "paper");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        var scope = new ProviderCredentialScope("provider-tenant", "owned", "account-a", "paper");
        var otherScope = new ProviderCredentialScope("another-tenant", "owned", "account-a", "paper");
        await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("alpaca",
            new Dictionary<string, string?> { ["KeyId"] = "foreign-key", ["SecretKey"] = "foreign-secret" }, "paper"), otherScope);
        var suffix = scoped ? "?connectionId=owned" : string.Empty;
        var credentialRoute = "/api/providers/alpaca/credentials" + suffix;
        var client = app.GetTestClient();
        (await client.PutAsync(credentialRoute, JsonContent(new
        {
            credentials = new { KeyId = "tested-key", SecretKey = "tested-secret" },
            environment = "paper"
        }))).StatusCode.Should().Be(HttpStatusCode.OK);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var verification = client.PostAsync("/api/providers/alpaca/verify" + suffix, null, timeout.Token);
        byte[] vaultBefore;
        string auditBefore;
        var auditPath = Path.Combine(Path.GetDirectoryName(vault.VaultPath)!, "provider-credentials.audit.jsonl");
        try
        {
            await handler.Started.WaitAsync(timeout.Token);
            handler.TestedKey.Should().Be("tested-key");
            if (transition is "deleted" or "recreated")
                (await client.DeleteAsync(credentialRoute)).StatusCode.Should().Be(HttpStatusCode.OK);
            if (transition is "replaced" or "recreated")
            {
                (await client.PutAsync(credentialRoute, JsonContent(new
                {
                    credentials = new { KeyId = "replacement-key", SecretKey = "replacement-secret" },
                    environment = "paper"
                }))).StatusCode.Should().Be(HttpStatusCode.OK);
            }
            vaultBefore = await File.ReadAllBytesAsync(vault.VaultPath);
            auditBefore = await File.ReadAllTextAsync(auditPath);
        }
        finally
        {
            handler.Release();
        }

        var response = await verification;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync<ProviderCredentialVerificationResultDto>(response);
        result.Success.Should().BeFalse();
        result.VerificationState.Should().Be(ProviderVerificationStateDto.NotVerified);
        result.Health.Should().Be(ProviderContinuityHealthDto.Blocked);
        result.LastVerifiedAt.Should().BeNull();
        result.ExternalAccountId.Should().BeNull();
        result.LastError.Should().Be("Provider credentials changed during verification. Verify the current connection again.");
        (await File.ReadAllBytesAsync(vault.VaultPath)).Should().Equal(vaultBefore,
            "neither a stale success nor a stale failure may modify the current credential generation");
        (await File.ReadAllTextAsync(auditPath)).Should().Be(auditBefore,
            "rejected verification must not create misleading verification audit evidence");
        var current = scoped ? await vault.ReadScopedAsync("alpaca", scope) : await vault.ReadForProviderAsync("alpaca");
        if (transition == "deleted")
            current.Should().BeNull();
        else
        {
            current!.Get("KeyId").Should().Be("replacement-key");
            current.LastVerifiedAt.Should().BeNull();
            current.LastError.Should().BeNull();
        }
        (await vault.ReadScopedAsync("alpaca", otherScope))!.Get("KeyId").Should().Be("foreign-key");
    }

    private sealed class PausedVerificationHandler(bool succeeds) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => _started.Task;
        public string? TestedKey { get; private set; }
        public void Release() => _released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            TestedKey = request.Headers.GetValues("APCA-API-KEY-ID").Single();
            _started.TrySetResult();
            await _released.Task.WaitAsync(ct);
            return new HttpResponseMessage(succeeds ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"account_number":"account-a"}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class VerificationRecoveryHandler(string failureKind, string secret) : HttpMessageHandler
    {
        private int _calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) > 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"account_number":"PA-RECOVERED"}""", Encoding.UTF8, "application/json") });
            if (failureKind == "transport")
                throw new HttpRequestException(secret, new IOException(secret));
            return Task.FromResult(new HttpResponseMessage(failureKind == "http" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                ReasonPhrase = secret,
                Content = new StringContent(failureKind == "json" ? "{\"id\":{\"" + secret + "\":1}}" : "{}", Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class VerificationLogger : ILogger<ProviderConnectionLifecycleService>
    {
        public List<string> Messages { get; } = [];
        public List<Exception?> Exceptions { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            Exceptions.Add(exception);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedCredentialRoute_VerifiesOnlyRetainedAccountAndDeletesOnlyItsRecord(bool accountMatches)
    {
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(new CapturingStubHandler(_ => { },
                new StringContent(JsonSerializer.Serialize(new { account_number = accountMatches ? "account-a" : "account-b" }), Encoding.UTF8, "application/json")))));
        await RetainConnectionAsync(app, "owned", "provider-tenant", "alpaca", "account-a", "paper");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await vault.SaveAsync(new ProviderCredentialSaveRequest("alpaca", new Dictionary<string, string?> { ["KeyId"] = "legacy-key", ["SecretKey"] = "legacy-secret" }, "paper"));
        var scope = new ProviderCredentialScope("provider-tenant", "owned", "account-a", "paper");
        var client = app.GetTestClient();
        var saved = await client.PutAsync("/api/providers/alpaca/credentials?connectionId=owned", JsonContent(new
        {
            credentials = new { KeyId = "scoped-key", SecretKey = "scoped-secret" },
            environment = "paper",
            requestedBy = "spoofed-actor"
        }));
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await vault.ReadScopedAsync("alpaca", scope))!.Get("KeyId").Should().Be("scoped-key");
        var rows = await ReadAsync<ProviderConnectionRowDto[]>(await client.GetAsync("/api/providers/connections?connectionId=owned"));
        rows.Should().ContainSingle();
        rows[0].ExternalAccountId.Should().Be("account-a");
        rows[0].CredentialState.Should().Be(ProviderCredentialStateDto.Configured);
        rows[0].FallbackActive.Should().BeFalse();
        var verification = await ReadAsync<ProviderCredentialVerificationResultDto>(await client.PostAsync("/api/providers/alpaca/verify?connectionId=owned", JsonContent(new { })));
        verification.Success.Should().Be(accountMatches);
        (await vault.ReadScopedAsync("alpaca", scope))!.ExternalAccountId.Should().Be("account-a");
        (await client.DeleteAsync("/api/providers/alpaca/credentials?connectionId=owned")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await vault.ReadScopedAsync("alpaca", scope)).Should().BeNull();
        var deletedRows = await ReadAsync<ProviderConnectionRowDto[]>(await client.GetAsync("/api/providers/connections?connectionId=owned"));
        deletedRows.Single().CredentialState.Should().Be(ProviderCredentialStateDto.Missing);
        deletedRows.Single().ExternalAccountId.Should().Be("account-a");
        (await vault.ReadForProviderAsync("alpaca"))!.Get("KeyId").Should().Be("legacy-key");
        var audit = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(vault.VaultPath)!, "provider-credentials.audit.jsonl"));
        audit.Should().Contain("provider-ops").And.NotContain("spoofed-actor").And.NotContain("scoped-secret");
    }

    [Theory]
    [InlineData("other")]
    [InlineData("missing")]
    [InlineData("wrong-provider")]
    [InlineData("")]
    [InlineData("owned&connectionId=other")]
    public async Task ScopedCredentialRoute_RefusesUnownedOrAmbiguousConnectionBeforeMutation(string query)
    {
        await using var app = await CreateAppAsync(_ => { });
        await RetainConnectionAsync(app, "owned", "provider-tenant", "alpaca", "account-a", "paper");
        await RetainConnectionAsync(app, "other", "another-tenant", "alpaca", "account-b", "paper");
        await RetainConnectionAsync(app, "wrong-provider", "provider-tenant", "polygon", "account-c", "default");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        var client = app.GetTestClient();
        var route = "/api/providers/alpaca/credentials?connectionId=" + query;
        (await client.PutAsync(route, JsonContent(new { credentials = new { KeyId = "refused", SecretKey = "refused" } }))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync("/api/providers/alpaca/verify?connectionId=" + query, JsonContent(new { }))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        if (query != "wrong-provider")
            (await client.GetAsync("/api/providers/connections?connectionId=" + query)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        File.Exists(vault.VaultPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("provider-tenant")]
    [InlineData("another-tenant")]
    public async Task ScopedCredentialRoute_RejectsDuplicateRetainedIds(string duplicateTenant)
    {
        await using var app = await CreateAppAsync(_ => { });
        await RetainConnectionAsync(app, "owned", "provider-tenant", "alpaca", "account-a", "paper");
        var store = new Meridian.Application.UI.ConfigStore(app.Services.GetRequiredService<ConfigStore>().ConfigPath);
        var config = store.Load();
        var original = config.ProviderConnections!.Connections!.Single();
        config = config with
        {
            ProviderConnections = config.ProviderConnections with
            {
                Connections = [original, original with { ConnectionId = "OWNED", TenantId = duplicateTenant, ExternalAccountId = "account-b" }]
            }
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));
        var before = await File.ReadAllTextAsync(store.ConfigPath);
        var service = new Meridian.Application.ProviderRouting.ProviderConnectionService(store);
        (await service.GetCredentialScopeForTenantAsync("owned", "provider-tenant")).Should().BeNull();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteForTenantAsync("owned", "provider-tenant"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertForTenantAsync(
            new Meridian.Contracts.Api.CreateProviderConnectionRequest("owned", "alpaca", "Owned", ExternalAccountId: "account-a"), "provider-tenant", "paper"));
        var client = app.GetTestClient();
        (await client.GetAsync("/api/providers/connections?connectionId=owned")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PutAsync("/api/providers/alpaca/credentials?connectionId=owned", JsonContent(new { credentials = new { KeyId = "refused", SecretKey = "refused" } }))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync("/api/providers/alpaca/credentials?connectionId=owned")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync("/api/providers/alpaca/verify?connectionId=owned", JsonContent(new { }))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await File.ReadAllTextAsync(store.ConfigPath)).Should().Be(before);
        File.Exists(((FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>()).VaultPath).Should().BeFalse();
    }

    [Fact]
    public async Task ScopedCredentialVerification_DoesNotInvokeProviderWideAccountingVerifier()
    {
        await using var app = await CreateAppAsync(services => services.AddSingleton<IAccountingSystemProvider>(sp =>
            new FakeQuickBooksAccountingVerifier(sp.GetRequiredService<IProviderCredentialStore>())));
        await RetainConnectionAsync(app, "books", "provider-tenant", "quickbooks", "realm-a", "sandbox");
        var client = app.GetTestClient();
        var saved = await client.PutAsync("/api/providers/quickbooks/credentials?connectionId=books", JsonContent(new
        {
            credentials = new { ClientId = "client", ClientSecret = "secret", RefreshToken = "refresh", RealmId = "realm-a" },
            environment = "sandbox"
        }));
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync<ProviderCredentialVerificationResultDto>(await client.PostAsync("/api/providers/quickbooks/verify?connectionId=books", JsonContent(new { })));
        result.Success.Should().BeFalse();
        result.VerificationState.Should().Be(ProviderVerificationStateDto.NotVerified);
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        (await vault.ReadScopedAsync("quickbooks", new ProviderCredentialScope("provider-tenant", "books", "realm-a", "sandbox")))!.LastVerifiedAt.Should().BeNull();
        var audit = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(vault.VaultPath)!, "provider-credentials.audit.jsonl"));
        audit.Should().NotContain("test-quickbooks-verifier");
    }

    [Theory]
    [InlineData("xero")]
    [InlineData("netsuite")]
    [InlineData("quickbooks")]
    public async Task ScopedAccountingVerification_UsesAndRotatesOnlyTheSelectedRetainedConnection(string providerId)
    {
        var accounts = providerId == "xero"
            ? new[] { "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222" }
            : new[] { "account-a", "account-b" };
        var handler = new ScopedAccountingHandler(providerId);
        using var http = new HttpClient(handler);
        await using var app = await CreateAppAsync(services => services.AddSingleton<IAccountingSystemProvider>(sp =>
            RealAccountingProvider(providerId, sp.GetRequiredService<IProviderCredentialStore>(), http)));
        var client = app.GetTestClient();
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await vault.SaveAsync(new(providerId, AccountingCredentials(providerId, "global", accounts[0]), "sandbox"));
        for (var index = 0; index < 2; index++)
        {
            var connectionId = index == 0 ? "books-a" : "books-b";
            await RetainConnectionAsync(app, connectionId, "provider-tenant", providerId, accounts[index], "sandbox");
            var saved = await client.PutAsync($"/api/providers/{providerId}/credentials?connectionId={connectionId}",
                JsonContent(new { credentials = AccountingCredentials(providerId, connectionId, accounts[index]), environment = "sandbox" }));
            saved.EnsureSuccessStatusCode();
        }
        var scopeA = new ProviderCredentialScope("provider-tenant", "books-a", accounts[0], "sandbox");
        var scopeB = new ProviderCredentialScope("provider-tenant", "books-b", accounts[1], "sandbox");

        var resultA = await ReadAsync<ProviderCredentialVerificationResultDto>(await client.PostAsync(
            $"/api/providers/{providerId}/verify?connectionId=books-a", JsonContent(new { })));

        resultA.Success.Should().BeTrue();
        resultA.ExternalAccountId.Should().Be(accounts[0]);
        (await vault.GetScopedStatusAsync(providerId, scopeA)).VerificationState.Should().Be(ProviderVerificationStateDto.Verified);
        (await vault.GetScopedStatusAsync(providerId, scopeB)).VerificationState.Should().Be(ProviderVerificationStateDto.NotVerified);
        (await vault.ReadScopedAsync(providerId, scopeA))!.Get("RefreshToken").Should().Be("rotated-books-a");
        (await vault.ReadScopedAsync(providerId, scopeB))!.Get("RefreshToken").Should().Be("refresh-books-b");
        (await vault.ReadForProviderAsync(providerId))!.Get("RefreshToken").Should().Be("refresh-global");
        (await vault.GetStatusAsync(providerId)).VerificationState.Should().Be(ProviderVerificationStateDto.NotVerified);

        // A second retained connection must send its own credentials and account identity as well.
        var resultB = await ReadAsync<ProviderCredentialVerificationResultDto>(await client.PostAsync(
            $"/api/providers/{providerId}/verify?connectionId=books-b", JsonContent(new { })));
        resultB.Success.Should().BeTrue();
        resultB.ExternalAccountId.Should().Be(accounts[1]);
        handler.TokenConnections.Should().Equal("books-a", "books-b");
        handler.VerifiedAccounts.Should().Equal(accounts);
        (await vault.ReadScopedAsync(providerId, scopeA))!.Get("RefreshToken").Should().Be("rotated-books-a");
        (await vault.ReadScopedAsync(providerId, scopeB))!.Get("RefreshToken").Should().Be("rotated-books-b");
        var audit = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(vault.VaultPath)!, "provider-credentials.audit.jsonl"));
        audit.Split('\n').Where(line => line.Contains("\"action\":\"verify-success\"", StringComparison.Ordinal)).Should().HaveCount(2)
            .And.OnlyContain(line => line.Contains("provider-ops", StringComparison.Ordinal));

        // Recovering the backup must keep the selected rotations and the unrelated provider record.
        await File.WriteAllTextAsync(vault.VaultPath, "");
        var recovered = new FileProviderCredentialStore(Path.GetDirectoryName(Path.GetDirectoryName(vault.VaultPath))!);
        (await recovered.ReadScopedAsync(providerId, scopeA))!.Get("RefreshToken").Should().Be("rotated-books-a");
        (await recovered.ReadScopedAsync(providerId, scopeB))!.Get("RefreshToken").Should().Be("rotated-books-b");
        (await recovered.ReadForProviderAsync(providerId))!.Get("RefreshToken").Should().Be("refresh-global");
    }

    [Theory]
    [InlineData("xero")]
    [InlineData("netsuite")]
    [InlineData("quickbooks")]
    public async Task ScopedAccountingVerification_ConcurrentCredentialReplacementWinsOverTokenRotation(string providerId)
    {
        var account = providerId == "xero" ? "11111111-1111-1111-1111-111111111111" : "account-a";
        var handler = new ScopedAccountingHandler(providerId);
        using var http = new HttpClient(handler);
        await using var app = await CreateAppAsync(services => services.AddSingleton<IAccountingSystemProvider>(sp =>
            RealAccountingProvider(providerId, sp.GetRequiredService<IProviderCredentialStore>(), http)));
        await RetainConnectionAsync(app, "books-a", "provider-tenant", providerId, account, "sandbox");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        var scope = new ProviderCredentialScope("provider-tenant", "books-a", account, "sandbox");
        await vault.SaveScopedAsync(new(providerId, AccountingCredentials(providerId, "books-a", account), "sandbox"), scope);
        handler.BeforeTokenResponse = () => vault.SaveScopedAsync(new(providerId,
            AccountingCredentials(providerId, "replacement", account), "sandbox"), scope);

        var result = await ReadAsync<ProviderCredentialVerificationResultDto>(await app.GetTestClient().PostAsync(
            $"/api/providers/{providerId}/verify?connectionId=books-a", JsonContent(new { })));

        result.Success.Should().BeFalse();
        result.LastError.Should().Contain("changed");
        var retained = (await vault.ReadScopedAsync(providerId, scope))!;
        retained.Get("ClientId").Should().Be("client-replacement");
        retained.Get("RefreshToken").Should().Be("refresh-replacement");
        retained.LastVerifiedAt.Should().BeNull();
        (await vault.GetScopedStatusAsync(providerId, scope)).VerificationState.Should().Be(ProviderVerificationStateDto.NotVerified);
        handler.VerifiedAccounts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("xero", "{AABBCCDD-1111-2222-3333-444444444444}", "aabbccdd-1111-2222-3333-444444444444", true)]
    [InlineData("xero", "aabbccdd111122223333444444444444", "AABBCCDD-1111-2222-3333-444444444444", true)]
    [InlineData("netsuite", "ACCOUNT_SB1", "account-sb1", true)]
    [InlineData("netsuite", "account-sb1", "ACCOUNT_SB1", true)]
    [InlineData("quickbooks", "realm-a", "realm-a", true)]
    [InlineData("xero", "aabbccdd-1111-2222-3333-444444444444", "aabbccdd-1111-2222-3333-444444444445", false)]
    [InlineData("netsuite", "123456_SB1", "123456_SB2", false)]
    [InlineData("quickbooks", "Realm-A", "realm-a", false)]
    [InlineData("quickbooks", "realm_a", "realm-a", false)]
    public async Task ScopedAccountingVerification_UsesProviderIdentityEquivalenceAndRetainsExactScope(
        string providerId, string retainedAccountId, string credentialAccountId, bool expectedSuccess)
    {
        var handler = new ScopedAccountingHandler(providerId);
        using var http = new HttpClient(handler);
        await using var app = await CreateAppAsync(services => services.AddSingleton<IAccountingSystemProvider>(sp =>
            RealAccountingProvider(providerId, sp.GetRequiredService<IProviderCredentialStore>(), http)));
        await RetainConnectionAsync(app, "books-a", "provider-tenant", providerId, retainedAccountId, "sandbox");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        var scope = new ProviderCredentialScope("provider-tenant", "books-a", retainedAccountId, "sandbox");
        await vault.SaveScopedAsync(new(providerId, AccountingCredentials(providerId, "books-a", credentialAccountId), "sandbox"), scope);

        var response = await app.GetTestClient().PostAsync($"/api/providers/{providerId}/verify?connectionId=books-a", JsonContent(new { }));
        response.EnsureSuccessStatusCode();
        var result = await ReadAsync<ProviderCredentialVerificationResultDto>(response);

        result.Success.Should().Be(expectedSuccess);
        result.ExternalAccountId.Should().Be(expectedSuccess ? retainedAccountId : null);
        var status = await vault.GetScopedStatusAsync(providerId, scope);
        status.ExternalAccountId.Should().Be(retainedAccountId, "verification must preserve the retained vault ownership identity");
        status.VerificationState.Should().Be(expectedSuccess ? ProviderVerificationStateDto.Verified : ProviderVerificationStateDto.Failed);
        (await vault.ReadScopedAsync(providerId, scope))!.Get("RefreshToken").Should().Be("rotated-books-a");
        if (expectedSuccess)
            status.LastSuccessfulAt.Should().NotBeNull();
        else
        {
            status.LastSuccessfulAt.Should().BeNull();
            result.LastError.Should().Contain("does not match the selected retained connection");
        }
    }

    private static IAccountingSystemProvider RealAccountingProvider(string providerId, IProviderCredentialStore store, HttpClient http)
        => providerId switch
        {
            "xero" => new XeroAccountingProvider(store, http),
            "netsuite" => new NetSuiteAccountingProvider(store, http),
            _ => new QuickBooksOnlineAccountingProvider(new QuickBooksOnlineProviderCredentialConnectionStore(store), new QuickBooksOnlineHttpClient(http))
        };

    private static Dictionary<string, string?> AccountingCredentials(string providerId, string connectionId, string account)
    {
        var fields = new Dictionary<string, string?>
        {
            ["ClientId"] = "client-" + connectionId,
            ["ClientSecret"] = "secret-" + connectionId,
            ["RefreshToken"] = "refresh-" + connectionId
        };
        fields[providerId == "xero" ? "TenantId" : providerId == "netsuite" ? "AccountId" : "RealmId"] = account;
        if (providerId == "netsuite")
        {
            fields["SubsidiaryId"] = "2";
            fields["AccountingBookId"] = "1";
        }
        return fields;
    }

    private sealed class ScopedAccountingHandler(string providerId) : HttpMessageHandler
    {
        public Func<Task>? BeforeTokenResponse { get; set; }
        public List<string> TokenConnections { get; } = [];
        public List<string> VerifiedAccounts { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("token", StringComparison.Ordinal) || path.EndsWith("bearer", StringComparison.Ordinal))
            {
                request.Headers.Authorization!.Scheme.Should().Be("Basic");
                var credentials = Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)).Split(':');
                var connectionId = credentials[0]["client-".Length..];
                credentials[1].Should().Be("secret-" + connectionId);
                (await request.Content!.ReadAsStringAsync(ct)).Should().Contain("refresh_token=refresh-" + connectionId);
                TokenConnections.Add(connectionId);
                if (BeforeTokenResponse is not null)
                    await BeforeTokenResponse();
                return JsonResponse(new { access_token = "access-" + connectionId, refresh_token = "rotated-" + connectionId, expires_in = 3600 });
            }
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            if (providerId == "xero")
            {
                var account = request.Headers.GetValues("xero-tenant-id").Single();
                VerifiedAccounts.Add(account);
                return JsonResponse(new { Organisations = new[] { new { OrganisationID = account, BaseCurrency = "USD", FinancialYearEndMonth = 12, FinancialYearEndDay = 31 } } });
            }
            if (providerId == "quickbooks")
            {
                var account = path.Split('/')[3];
                VerifiedAccounts.Add(account);
                return JsonResponse(new { CompanyInfo = new { Id = "1", CompanyName = "Company " + account } });
            }
            using var query = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (query.RootElement.GetProperty("q").GetString()!.Contains("FROM subsidiary", StringComparison.Ordinal))
            {
                VerifiedAccounts.Add(request.RequestUri.Host.Split('.')[0]);
                return JsonResponse(new { items = new[] { new { id = "2", currency = "USD" } }, offset = 0, count = 1, totalResults = 1, hasMore = false });
            }
            return JsonResponse(new { items = new[] { new { id = "1" } }, offset = 0, count = 1, totalResults = 1, hasMore = false });
        }
        private static HttpResponseMessage JsonResponse(object value)
            => new(HttpStatusCode.OK) { Content = JsonContent(value) };
    }

    [Fact]
    public async Task ProviderReadiness_CountsOnlyTheTenantsOwnScopedCredentials()
    {
        await using var app = await CreateAppAsync(_ => { });
        await RetainConnectionAsync(app, "owned", "provider-tenant", "polygon", "account-a", "default");
        await RetainConnectionAsync(app, "foreign", "another-tenant", "finnhub", "account-b", "default");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("polygon", new Dictionary<string, string?> { ["ApiKey"] = "owned-key" }, "default"),
            new ProviderCredentialScope("provider-tenant", "owned", "account-a", "default"));
        await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("finnhub", new Dictionary<string, string?> { ["ApiKey"] = "foreign-key" }, "default"),
            new ProviderCredentialScope("another-tenant", "foreign", "account-b", "default"));

        var rows = await ReadAsync<ProviderConnectionRowDto[]>(await app.GetTestClient().GetAsync("/api/providers/connections"));

        rows.Single(row => row.ProviderId == "polygon").CredentialState.Should().Be(ProviderCredentialStateDto.Configured,
            "a scoped save on the tenant's own connection makes the provider ready for that tenant");
        rows.Single(row => row.ProviderId == "polygon").DisplayName.Should().Be(ProviderCredentialCatalog.Find("polygon")!.DisplayName,
            "the provider-level row keeps the provider's name rather than the connection's");
        rows.Single(row => row.ProviderId == "finnhub").CredentialState.Should().NotBe(ProviderCredentialStateDto.Configured,
            "another tenant's scoped credentials never contribute");
    }

    [Fact]
    public async Task ProviderReadiness_PicksTheBestOwnedConnectionAndProviderScopeReadsOnlyProviderWideRecords()
    {
        await using var app = await CreateAppAsync(_ => { });
        await RetainConnectionAsync(app, "a-configured", "provider-tenant", "polygon", "account-a", "default");
        await RetainConnectionAsync(app, "b-verified", "provider-tenant", "polygon", "account-b", "default");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        var configured = new ProviderCredentialScope("provider-tenant", "a-configured", "account-a", "default");
        var verified = new ProviderCredentialScope("provider-tenant", "b-verified", "account-b", "default");
        await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("polygon", new Dictionary<string, string?> { ["ApiKey"] = "key-a" }, "default"), configured);
        await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("polygon", new Dictionary<string, string?> { ["ApiKey"] = "key-b" }, "default"), verified);
        await vault.RecordScopedVerificationAsync(new ProviderCredentialVerificationUpdate("polygon", Success: true, ExternalAccountId: "account-b",
            VerifiedAt: DateTimeOffset.UtcNow, Actor: "provider-ops")
        { ExpectedCredentialGeneration = (await vault.ReadScopedAsync("polygon", verified))!.CredentialGeneration }, verified);
        var client = app.GetTestClient();

        var tenantRows = await ReadAsync<ProviderConnectionRowDto[]>(await client.GetAsync("/api/providers/connections"));
        var providerWideRows = await ReadAsync<ProviderConnectionRowDto[]>(await client.GetAsync("/api/providers/connections?scope=provider"));

        var polygon = tenantRows.Single(row => row.ProviderId == "polygon");
        polygon.CredentialState.Should().Be(ProviderCredentialStateDto.Verified,
            "every owned connection is evaluated, so a later Verified connection wins over an earlier Configured one");
        polygon.ExternalAccountId.Should().Be("account-b");
        providerWideRows.Single(row => row.ProviderId == "polygon").CredentialState.Should().NotBe(ProviderCredentialStateDto.Configured)
            .And.NotBe(ProviderCredentialStateDto.Verified, "scope=provider must not count the tenant's connection credentials");
    }

    [Fact]
    public async Task ScopedCredentialRoute_AcceptsARetainedProviderAlias()
    {
        await using var app = await CreateAppAsync(_ => { });
        await RetainConnectionAsync(app, "av", "provider-tenant", "alpha-vantage", "account-a", "default");
        var client = app.GetTestClient();

        var saved = await client.PutAsync("/api/providers/alphavantage/credentials?connectionId=av",
            JsonContent(new { credentials = new { ApiKey = "alias-key" } }));

        saved.StatusCode.Should().Be(HttpStatusCode.OK, "the retained alias and the requested provider resolve to one catalog entry");
        var rows = await ReadAsync<ProviderConnectionRowDto[]>(await client.GetAsync("/api/providers/connections?connectionId=av"));
        rows.Should().ContainSingle().Which.CredentialState.Should().Be(ProviderCredentialStateDto.Configured);
    }

    [Fact]
    public async Task ScopedStatusRead_ReturnsNotFoundForAnOwnedConnectionOutsideTheCredentialCatalog()
    {
        await using var app = await CreateAppAsync(_ => { });
        await RetainConnectionAsync(app, "plugin-owned", "provider-tenant", "uncatalogued-plugin", "account-a", "default");

        var response = await app.GetTestClient().GetAsync("/api/providers/connections?connectionId=plugin-owned");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, "a provider without managed credentials is a controlled answer, not a server error");
    }

    private static Task<Meridian.Contracts.Api.ProviderConnectionDto> RetainConnectionAsync(WebApplication app, string id, string tenant, string provider, string account, string environment)
        => new Meridian.Application.ProviderRouting.ProviderConnectionService(
            new Meridian.Application.UI.ConfigStore(app.Services.GetRequiredService<ConfigStore>().ConfigPath))
            .UpsertForTenantAsync(new Meridian.Contracts.Api.CreateProviderConnectionRequest(id, provider, id, ExternalAccountId: account), tenant, environment);

    [Theory]
    [InlineData("polygon", "api.polygon.io", "Authorization", """{"status":"OK","results":{"ticker":"AAPL"}}""")]
    [InlineData("tiingo", "api.tiingo.com", "Authorization", "{\"message\":\"You successfully sent a request\"}")]
    [InlineData("finnhub", "finnhub.io", "X-Finnhub-Token", "{\"c\":100}")]
    public async Task DraftVerification_UsesReadOnlyVendorProbeAndLeavesTheVaultUntouched(
        string providerId, string host, string header, string payload)
    {
        HttpRequestMessage? sent = null;
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(new CapturingStubHandler(request => sent = request, new StringContent(payload)))));
        await RetainConnectionAsync(app, "owned", "provider-tenant", providerId, "example-account", "default");
        var client = app.GetTestClient();
        var vault = app.Services.GetRequiredService<IProviderCredentialStore>();
        var response = await client.PostAsync($"/api/providers/{providerId}/verify-draft?connectionId=owned",
            JsonContent(new { credentials = new { ApiKey = "fixture-draft" } }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ReadAsync<ProviderCredentialDraftVerificationResultDto>(response);
        result.Status.Should().Be(ProviderCredentialDraftStatusDto.Verified);
        sent!.Method.Should().Be(HttpMethod.Get);
        sent.RequestUri!.Host.Should().Be(host);
        sent.RequestUri.Query.Should().NotContain("fixture-draft");
        sent.Headers.GetValues(header).Should().ContainSingle(value => value.EndsWith("fixture-draft"));
        File.Exists(vault.VaultPath).Should().BeFalse();
    }

    [Fact]
    public async Task DraftVerification_RejectsForeignOwnershipBeforeCallingTheVendor()
    {
        var calls = 0;
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(new CapturingStubHandler(_ => calls++, new StringContent("{\"status\":\"OK\"}")))));
        await RetainConnectionAsync(app, "foreign", "other-tenant", "polygon", "example-account", "default");
        var response = await app.GetTestClient().PostAsync("/api/providers/polygon/verify-draft?connectionId=foreign",
            JsonContent(new { credentials = new { ApiKey = "fixture-foreign" } }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);
    }

    [Fact]
    public async Task DraftVerification_RequiresCompleteInputForDisabledOwnedConnection()
    {
        var calls = 0;
        const string account = "fixture-account";
        var scope = new ProviderCredentialScope("provider-tenant", "disabled-alpaca", account, "paper");
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(new CapturingStubHandler(_ => calls++,
                new StringContent("{\"account_number\":\"fixture-account\"}")))));
        await RetainConnectionAsync(app, scope.ConnectionId, scope.TenantId, "alpaca", account, "paper");
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("alpaca",
            new Dictionary<string, string?> { ["KeyId"] = "saved-id", ["SecretKey"] = "saved-secret" }, "paper"), scope);
        var core = new Meridian.Application.UI.ConfigStore(app.Services.GetRequiredService<ConfigStore>().ConfigPath);
        await core.UpdateAsync(config => config with
        {
            ProviderConnections = config.ProviderConnections! with
            {
                Connections = config.ProviderConnections.Connections!.Select(connection => connection with { Enabled = false }).ToArray()
            }
        });

        var client = app.GetTestClient();
        const string route = "/api/providers/alpaca/verify-draft?connectionId=disabled-alpaca";
        var incomplete = await ReadAsync<ProviderCredentialDraftVerificationResultDto>(await client.PostAsync(route,
            JsonContent(new { credentials = new { KeyId = "draft-id" } })));
        incomplete.Status.Should().Be(ProviderCredentialDraftStatusDto.Rejected);
        calls.Should().Be(0);
        var complete = await ReadAsync<ProviderCredentialDraftVerificationResultDto>(await client.PostAsync(route,
            JsonContent(new { credentials = new { KeyId = "draft-id", SecretKey = "draft-secret" } })));
        complete.Status.Should().Be(ProviderCredentialDraftStatusDto.Verified);
        calls.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ProviderCredentialDraftStatusDto.Rejected)]
    [InlineData(HttpStatusCode.TooManyRequests, ProviderCredentialDraftStatusDto.Unavailable)]
    public async Task DraftVerification_SanitizesVendorRejectionsAndThrottling(
        HttpStatusCode status, ProviderCredentialDraftStatusDto expected)
    {
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(new RequestStubHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("fixture-secret-echo") })))));
        await RetainConnectionAsync(app, "owned", "provider-tenant", "polygon", "example-account", "default");
        var client = app.GetTestClient();
        (await client.PutAsync("/api/providers/polygon/credentials?connectionId=owned",
            JsonContent(new { credentials = new { ApiKey = "fixture-old" } }))).EnsureSuccessStatusCode();
        var vault = app.Services.GetRequiredService<IProviderCredentialStore>();
        var retainedBefore = await File.ReadAllBytesAsync(vault.VaultPath);

        var response = await client.PostAsync("/api/providers/polygon/verify-draft?connectionId=owned",
            JsonContent(new { credentials = new { ApiKey = "fixture-secret-echo" } }));

        (await ReadAsync<ProviderCredentialDraftVerificationResultDto>(response)).Status.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("fixture-secret-echo");
        (await File.ReadAllBytesAsync(vault.VaultPath)).Should().Equal(retainedBefore);
        var rows = await ReadAsync<ProviderConnectionRowDto[]>(await client.GetAsync("/api/providers/connections?connectionId=owned"));
        rows.Should().ContainSingle().Which.RotationDueAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(90), TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false, HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.OK, false, HttpStatusCode.UnprocessableEntity, """{"trade":{"t":"2026-11-20T15:00:00Z"}}""")]
    [InlineData(HttpStatusCode.PartialContent, false, HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.OK, true, HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.OK, false, HttpStatusCode.OK)]
    public async Task AlpacaFeed_SaveRequiresPositiveSipEvidenceForTheSelectedCredentialGeneration(
        HttpStatusCode probeStatus, bool rotateDuringProbe, HttpStatusCode expectedStatus, string? overrideBody = null)
    {
        const string account = "example-sip-account";
        var scope = new ProviderCredentialScope("provider-tenant", "owned-alpaca", account, "paper");
        FileProviderCredentialStore? vault = null;
        var probes = new List<Uri>();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory(new RequestStubHandler(async (request, ct) =>
            {
                probes.Add(request.RequestUri!);
                if (request.RequestUri!.AbsolutePath == "/v2/account")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(new { account_number = account }) };
                if (rotateDuringProbe)
                    await vault!.SaveScopedAsync(new ProviderCredentialSaveRequest("alpaca",
                        new Dictionary<string, string?> { ["KeyId"] = "fixture-rotated", ["SecretKey"] = "fixture-rotated-secret" }, "paper"), scope, ct);
                return new HttpResponseMessage(probeStatus)
                {
                    Content = new StringContent(overrideBody ?? (probeStatus is HttpStatusCode.OK or HttpStatusCode.PartialContent
                        ? """{"symbol":"AAPL","trade":{"t":"2026-11-20T15:00:00Z","i":1,"x":"P","p":25,"s":100,"c":["@"],"z":"C"}}"""
                        : "{\"message\":\"fixture-secret\"}"))
                };
            }))), UserPermission.ManageCredentials | UserPermission.ModifyConfig, includeConfigEndpoints: true);
        await RetainConnectionAsync(app, scope.ConnectionId, scope.TenantId, "alpaca", account, "paper");
        vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("alpaca",
            new Dictionary<string, string?> { ["KeyId"] = "fixture-key", ["SecretKey"] = "fixture-secret" }, "paper"), scope);
        var configStore = app.Services.GetRequiredService<ConfigStore>();
        var core = new Meridian.Application.UI.ConfigStore(configStore.ConfigPath);
        await core.UpdateAsync(config => config with
        {
            Alpaca = new(Feed: "iex", OptionsFeed: "indicative"),
            Backfill = new(Providers: new(Alpaca: new(Feed: "iex", Adjustment: "raw"))),
            DataSources = new(Sources: [new("named-alpaca", "Alpaca feed", DataSourceKind.Alpaca,
                Alpaca: new(Feed: "iex", CryptoFeed: "us"))]),
            ProviderModules = new(new() { ["alpaca-api"] = new(Settings: new() { ["FeEd"] = "iex" }) })
        });
        var runtime = new Meridian.Application.ProviderRouting.ProviderRuntimeCredentialService(core, vault);
        await runtime.BindAsync("alpaca", scope.ConnectionId, scope.TenantId);
        var client = app.GetTestClient();
        var rejectedByLegacyRoute = await client.PostAsync("/api/config/alpaca", JsonContent(new { feed = "sip" }));
        rejectedByLegacyRoute.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        probes.Should().BeEmpty();

        var response = await client.PutAsync("/api/config/alpaca/feed", JsonContent(new { feed = "sip", sourceId = "named-alpaca" }));

        response.StatusCode.Should().Be(expectedStatus);
        probes.Select(uri => uri.AbsolutePath).Should().Equal("/v2/account", "/v2/stocks/AAPL/trades/latest");
        probes.Last().Query.Should().Be("?feed=sip");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("fixture-secret");
        if (expectedStatus == HttpStatusCode.OK)
        {
            var status = await ReadAsync<ConfigurationChangeStatus>(response);
            status.Revision.Should().NotBeNull();
            status.Revision!.ContentHash.Should().Be(Sha256Digest.Compute(await File.ReadAllBytesAsync(configStore.ConfigPath)));
            status.RuntimeState.Should().Be(ConfigurationRuntimeState.Saved);
            status.CollectorAcknowledgement.Should().BeNull();
        }

        var config = configStore.Load();
        var expectedFeed = expectedStatus == HttpStatusCode.OK ? "sip" : "iex";
        config.Alpaca!.Feed.Should().Be(expectedFeed);
        config.Alpaca.OptionsFeed.Should().Be("indicative");
        config.Backfill!.Providers!.Alpaca!.Feed.Should().Be(expectedFeed);
        config.Backfill.Providers.Alpaca.Adjustment.Should().Be("raw");
        config.DataSources!.Sources!.Single().Alpaca!.Feed.Should().Be(expectedFeed);
        config.ProviderModules!.Modules!["alpaca-api"].Settings!.Single(setting =>
            setting.Key.Equals("feed", StringComparison.OrdinalIgnoreCase)).Value.Should().Be(expectedFeed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenericSettingsWrite_BlocksAliasedModuleSipOrUnmaskingAShadowedSipFeed(bool removeOverride)
    {
        await using var app = await CreateAppAsync(_ => { });
        var store = app.Services.GetRequiredService<ConfigStore>();
        var core = new Meridian.Application.UI.ConfigStore(store.ConfigPath);
        await core.UpdateAsync(config => config with
        {
            Alpaca = new(Feed: removeOverride ? "sip" : "iex"),
            ProviderModules = new(new() { ["alpaca-api"] = new(Settings: new() { ["FeEd"] = "iex" }) })
        });

        var update = async () => await store.UpdateAsync(config => config with
        {
            ProviderModules = removeOverride ? null : new(new()
            {
                ["alpaca-api"] = new(Settings: new()
                {
                    ["feed"] = "iex",
                    ["FeEd"] = "sip"
                })
            })
        });

        var failure = await update.Should().ThrowAsync<UiConfigurationValidationException>();
        failure.Which.Errors.Should().ContainKey("Alpaca.Feed");
    }

    [Theory]
    [InlineData("iex", "iex", "sip")]
    [InlineData("sip", "iex", null)]
    public async Task GenericSettingsWrite_BlocksIntroducingSipInTheHistoricalAdapter(
        string hostFeed, string startingOverride, string? proposedOverride)
    {
        await using var app = await CreateAppAsync(_ => { });
        var store = app.Services.GetRequiredService<ConfigStore>();
        var core = new Meridian.Application.UI.ConfigStore(store.ConfigPath);
        await core.UpdateAsync(config => config with
        {
            Alpaca = new(Feed: hostFeed),
            Backfill = new(Providers: new(Alpaca: new(Feed: startingOverride)))
        });

        var update = async () => await store.UpdateAsync(config => config with
        {
            Backfill = new(Providers: new(Alpaca: proposedOverride is null ? null : new(Feed: proposedOverride)))
        });

        var failure = await update.Should().ThrowAsync<UiConfigurationValidationException>();
        failure.Which.Errors.Should().ContainKey("Alpaca.Feed");
        store.Load().Backfill!.Providers!.Alpaca!.Feed.Should().Be(startingOverride);
    }

    private static async Task<WebApplication> CreateAppAsync(
        Action<IServiceCollection> configureServices,
        UserPermission permissions = UserPermission.ManageCredentials,
        bool includeTenantScope = true,
        bool includeActor = true,
        bool includeConfigEndpoints = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "provider-connection-endpoints", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "appsettings.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new { dataRoot = Path.Combine(root, "data") }));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IProviderCredentialStore>(_ => new FileProviderCredentialStore(Path.Combine(root, "data")));
        builder.Services.AddSingleton(new ConfigStore(configPath));
        builder.Services.AddSingleton(NullLogger<ProviderConnectionLifecycleService>.Instance);
        builder.Services.AddSingleton<ProviderConnectionLifecycleService>();
        builder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ =>
                RateLimitPartition.GetNoLimiter<string>("test"));
        });
        configureServices(builder.Services);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (includeActor)
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "provider-ops";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            if (includeTenantScope)
            {
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "provider-tenant";
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "provider-tenant";
            }

            await next();
        });
        app.UseRateLimiter();
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        app.MapProviderConnectionEndpoints(jsonOptions);
        if (includeConfigEndpoints)
            app.MapConfigEndpoints(jsonOptions);

        await app.StartAsync();
        return app;
    }

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        result.Should().NotBeNull($"expected {typeof(T).Name}, got {json}");
        return result!;
    }

    private sealed class CapturingStubHandler : HttpMessageHandler
    {
        private readonly Action<HttpRequestMessage> _capture;
        private readonly HttpContent _content;

        public CapturingStubHandler(Action<HttpRequestMessage> capture, HttpContent content)
        {
            _capture = capture;
            _content = content;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _capture(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = CloneContent(_content)
            });
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RequestStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class FakeQuickBooksAccountingVerifier : IAccountingSystemProvider, IAccountingSystemConnectionVerifier
    {
        private readonly IProviderCredentialStore _credentialStore;

        public FakeQuickBooksAccountingVerifier(IProviderCredentialStore credentialStore)
        {
            _credentialStore = credentialStore;
        }

        public string ProviderId => "quickbooks";

        public string DisplayName => "QuickBooks Online";

        public AccountingSystemProviderCapabilities Capabilities { get; } = new(
            SupportsChartOfAccounts: true,
            SupportsJournalEntries: true,
            SupportsTrialBalance: true,
            SupportsPosting: false,
            EvidenceKinds: ["QuickBooksAccount", "QuickBooksJournalEntry", "QuickBooksTrialBalance"],
            RequiresCredentials: true);

        public Task<AccountingSystemImportDetailDto> ImportAsync(
            AccountingSystemImportRequestDto request,
            CancellationToken ct = default)
            => throw new NotSupportedException("Verification test does not import QuickBooks evidence.");

        public async Task<AccountingSystemConnectionVerificationResult> VerifyConnectionAsync(CancellationToken ct = default)
        {
            await _credentialStore.RecordVerificationAsync(
                new ProviderCredentialVerificationUpdate(
                    "quickbooks",
                    Success: true,
                    ExternalAccountId: "9130359087654321",
                    VerifiedAt: DateTimeOffset.UtcNow,
                    Actor: "test-quickbooks-verifier"),
                ct).ConfigureAwait(false);

            return new AccountingSystemConnectionVerificationResult(
                Success: true,
                ExternalCompanyId: "9130359087654321",
                LastError: null,
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                Warnings: ["QuickBooks Online read-only token exchange succeeded."]);
        }
    }

    private sealed class AlpacaEnvScope : IDisposable
    {
        private static readonly string[] Names =
        [
            AlpacaCredentialEnvironment.KeyIdName,
            AlpacaCredentialEnvironment.SecretKeyName,
            AlpacaCredentialEnvironment.TradingEnvironmentName,
            "APCA_API_KEY_ID",
            "APCA_API_SECRET_KEY"
        ];

        private readonly Dictionary<string, string?> _values;

        private AlpacaEnvScope()
        {
            _values = Names.ToDictionary(static name => name, static name => Environment.GetEnvironmentVariable(name));
        }

        public static AlpacaEnvScope Clear()
        {
            var scope = new AlpacaEnvScope();
            foreach (var name in Names)
            {
                Environment.SetEnvironmentVariable(name, null);
            }

            return scope;
        }

        public void Dispose()
        {
            foreach (var (name, value) in _values)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    private static HttpContent CloneContent(HttpContent content)
    {
        var raw = content.ReadAsStringAsync().GetAwaiter().GetResult();
        var mediaType = content.Headers.ContentType?.MediaType ?? "application/json";
        return new StringContent(raw, Encoding.UTF8, mediaType);
    }
}
