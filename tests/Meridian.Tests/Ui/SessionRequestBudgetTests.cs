using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Contracts.Tenancy;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// One reconciliation page load issues about 60 API reads. Signed-in operators therefore need a read
/// budget of their own; every other caller keeps the shared 120-per-minute budget.
/// </summary>
public sealed class SessionRequestBudgetTests
{
    private const string Read = "/api/budget-probe";
    private const string CurrentUser = "/api/auth/me";

    [Fact]
    public async Task SignedInReads_RepeatedPageLoads_AreServedUntilTheSessionBudgetIsSpent()
    {
        await using var app = await CreateHostAsync();
        using var alice = SignIn(app, "alice");

        (await SendAsync(alice, HttpMethod.Get, Read, 600)).Should().OnlyContain(status => status == HttpStatusCode.OK);

        using var rejected = await alice.GetAsync(Read);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        rejected.Headers.RetryAfter.Should().NotBeNull();
        using var problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("limit").GetInt32().Should().Be(600);
    }

    [Fact]
    public async Task SignedInUsers_OnOneAddress_DoNotShareABudget()
    {
        await using var app = await CreateHostAsync();
        using var alice = SignIn(app, "alice");
        using var bob = SignIn(app, "bob");

        await SendAsync(alice, HttpMethod.Get, Read, 601);

        (await SendAsync(bob, HttpMethod.Get, Read, 1)).Should().Equal(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SignedInUser_SecondSession_SharesTheSameBudget()
    {
        await using var app = await CreateHostAsync();
        using var first = SignIn(app, "alice");
        using var second = SignIn(app, "alice");

        await SendAsync(first, HttpMethod.Get, Read, 600);

        (await SendAsync(second, HttpMethod.Get, Read, 1)).Should().Equal(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task SignedInWrites_KeepTheSmallerBudget_AndReadsDoNotConsumeIt()
    {
        await using var app = await CreateHostAsync();
        using var alice = SignIn(app, "alice");

        await SendAsync(alice, HttpMethod.Get, Read, 200);
        var writes = await SendAsync(alice, HttpMethod.Post, Read, 121);

        writes.Take(120).Should().OnlyContain(status => status == HttpStatusCode.OK);
        writes[120].Should().Be(HttpStatusCode.TooManyRequests);
        (await SendAsync(alice, HttpMethod.Get, Read, 1)).Should().Equal(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CurrentUserReads_FollowTheSession_WhenTheAddressBudgetIsSpent()
    {
        await using var app = await CreateHostAsync();
        using var anonymous = app.GetTestClient();
        using var alice = SignIn(app, "alice");

        await SendAsync(anonymous, HttpMethod.Get, CurrentUser, 121);

        (await SendAsync(alice, HttpMethod.Get, CurrentUser, 1)).Should().Equal(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("forged-session-token")]
    public async Task CallersWithoutAValidSession_KeepTheAddressBudget(string? token)
    {
        await using var app = await CreateHostAsync();
        using var caller = app.GetTestClient();
        if (token is not null)
            caller.DefaultRequestHeaders.Add("Cookie", $"{LoginSessionMiddleware.SessionCookieName}={token}");

        var statuses = await SendAsync(caller, HttpMethod.Get, CurrentUser, 121);

        statuses.Take(120).Should().NotContain(HttpStatusCode.TooManyRequests);
        statuses[120].Should().Be(HttpStatusCode.TooManyRequests);
    }

    private static HttpClient SignIn(WebApplication app, string username)
    {
        var token = app.Services.GetRequiredService<LoginSessionService>().CreateSession(username, Password);
        token.Should().NotBeNullOrWhiteSpace();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Cookie", $"{LoginSessionMiddleware.SessionCookieName}={token}");
        return client;
    }

    private const string Password = "synthetic-request-budget-password";

    private static async Task<List<HttpStatusCode>> SendAsync(HttpClient client, HttpMethod method, string path, int count)
    {
        var statuses = new List<HttpStatusCode>(count);
        for (var index = 0; index < count; index++)
        {
            using var request = new HttpRequestMessage(method, path);
            using var response = await client.SendAsync(request);
            statuses.Add(response.StatusCode);
        }

        return statuses;
    }

    private static async Task<WebApplication> CreateHostAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var hash = PasswordHashing.HashPassword(Password);
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MDC_AUTH_MODE"] = "required",
            ["MDC_USERS"] = $$"""
                [{"username":"alice","passwordHash":"{{hash}}","role":"Admin","companyId":"company-a"},
                 {"username":"bob","passwordHash":"{{hash}}","role":"Admin","companyId":"company-a"}]
                """
        }).Build();
        var authentication = new AuthenticationConfiguration(settings);
        builder.Services.AddSingleton(authentication);
        builder.Services.AddSingleton(new UserProfileRegistry(null, null, TenantScopeEnforcementOptions.FailClosed, authentication));
        builder.Services.AddSingleton<LoginSessionService>();
        builder.Services.AddMeridianApiProblemDetails();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            // TestServer has no socket; every caller here deliberately shares one address.
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next();
        });
        app.UseLoginSessionAuthentication();
        app.UseApiKeyAuthentication();
        app.MapMethods(Read, [HttpMethods.Get, HttpMethods.Post], () => Results.Ok());
        app.MapGet(CurrentUser, () => Results.Ok());
        await app.StartAsync();
        return app;
    }
}
