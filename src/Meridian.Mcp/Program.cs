using Meridian.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

McpProfile profile;
try
{
    profile = McpProfiles.Resolve(args, Environment.GetEnvironmentVariable(McpProfiles.EnvironmentVariable));
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

var builder = Host.CreateApplicationBuilder(args);

// MCP servers communicate over stdio; all logging must go to stderr
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddMeridianMcpServices(profile);

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithMeridianSurface(profile);

// The active profile is stated on stderr so a mistyped option name is visible in the client's log.
Console.Error.WriteLine($"Meridian MCP server profile: {profile}");
await builder.Build().RunAsync();
return 0;
