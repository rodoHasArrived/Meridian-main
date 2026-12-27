using System.Reflection;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using FluentAssertions;
using Xunit;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Tests.Ui;

public sealed class WorkstationFeatureRouteContractTests
{
    [Fact]
    public async Task FeatureRoutes_PreserveTheScopedHttpContract()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        var actual = Capture(app);
        var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "http", "workstation-feature-routes.txt"));

        actual.Should().Equal(expected);
        actual.Should().OnlyHaveUniqueItems(row => string.Join("|", row.Split(" | ").Take(2)));
        actual.Should().OnlyContain(row => row.Contains(" | tenant | "));
    }

    private static string[] Capture(WebApplication app)
    {
        app.MapWorkstationEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText is { } route &&
                (route.Contains("reconciliation", StringComparison.OrdinalIgnoreCase)
                    || route.Contains("security-master", StringComparison.OrdinalIgnoreCase)))
            .Select(Describe)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string Describe(RouteEndpoint route)
    {
        var metadata = route.Metadata;
        var verbs = metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
        var name = metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;
        var scope = metadata.GetMetadata<WorkstationTenantScopeMetadata>() is null ? "unscoped" : "tenant";
        var request = metadata.GetMetadata<IAcceptsMetadata>();
        var parameters = metadata.GetMetadata<MethodInfo>()?.GetParameters()
            .Where(parameter => parameter.ParameterType != typeof(HttpContext)
                && parameter.ParameterType != typeof(CancellationToken)
                && !parameter.GetCustomAttributes().OfType<IFromServiceMetadata>().Any())
            .Select(parameter => $"{parameter.Name}={TypeName(parameter.ParameterType)}");
        var responses = metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Select(item =>
            $"{item.StatusCode} {TypeName(item.Type)} {string.Join(",", item.ContentTypes)}".TrimEnd());
        var permissions = metadata.GetOrderedMetadata<EndpointAuthorizationMetadata>().Select(item =>
            $"{(item.RequireAll ? "all" : "any")}({string.Join(",", item.Permissions)})");
        var limit = metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        return string.Join(" | ", string.Join(",", verbs), route.RoutePattern.RawText, name ?? "-",
            scope, string.Join("+", permissions), limit ?? "-", string.Join(",", parameters ?? []),
            TypeName(request?.RequestType),
            string.Join(",", request?.ContentTypes ?? []), string.Join(", ", responses)).TrimEnd();
    }

    private static string TypeName(Type? type)
    {
        if (type is null || type == typeof(void))
            return "-";
        if (!type.IsGenericType)
            return type.FullName ?? type.Name;
        return $"{type.Name.Split('`')[0]}<{string.Join(",", type.GetGenericArguments().Select(TypeName))}>";
    }
}
