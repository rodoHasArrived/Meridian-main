using System.Net;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaBrokerageGatewayTests
{
    [Fact]
    public async Task SubmitOrderAsync_RedactsBrokerRejectionBeforeLoggingAndPublishing()
    {
        // Deliberately use a bare sink to verify the broker boundary even with a different logger.
        var sink = new RejectionSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        using var factory = new SerilogLoggerFactory(logger);
        var handler = new ConstantStubHandler(HttpStatusCode.BadRequest, BuildJson(new
        {
            message = "insufficient funds",
            secret_key = "synthetic-echo",
            account_number = "ACCT-987654"
        }));
        await using var gateway = new AlpacaBrokerageGateway(
            new StubHttpClientFactory(handler),
            new AlpacaOptions(KeyId: "test-key", SecretKey: "test-secret", UseSandbox: true),
            factory.CreateLogger<AlpacaBrokerageGateway>());
        MarkConnected(gateway);

        var report = await gateway.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });

        report.ReportType.Should().Be(ExecutionReportType.Rejected);
        var rejection = sink.Events.Should().ContainSingle(e => e.Properties.ContainsKey("Body")).Which;
        foreach (var text in new[] { rejection.RenderMessage(), rejection.Properties["Body"].ToString(), report.RejectReason })
        {
            text.Should().Contain("insufficient funds").And.Contain("[REDACTED]")
                .And.NotContain("synthetic-echo").And.NotContain("987654");
        }
    }

    [Fact]
    public void SensitiveDataEnricher_RedactsContextScalarsAndNestedBrokerDataBeforeTheSink()
    {
        var sink = new RejectionSink();
        using var logger = new LoggerConfiguration()
            .Enrich.With<SensitiveDataEnricher>()
            .WriteTo.Sink(sink)
            .CreateLogger();

        logger.ForContext("ApiKey", "context-value")
            .Error("Broker rejected {AccountId} {@Details} {Body}", 987654,
                new
                {
                    Status = "invalid",
                    Attempts = new[] { new { ClientSecret = "private-value" } },
                    Headers = new Dictionary<string, string> { ["Authorization"] = "header-value" }
                },
                "Bearer synthetic+/= account_number=ACCT-765432");

        var rejection = sink.Events.Should().ContainSingle().Which;
        rejection.Properties["ApiKey"].ToString().Should().Contain("[REDACTED]");
        var message = rejection.RenderMessage();
        message.Should().Contain("invalid").And.Contain("[REDACTED]");
        foreach (var secret in new[] { "987654", "private-value", "header-value", "synthetic", "765432" })
        {
            message.Should().NotContain(secret);
            rejection.Properties.Values.Should().NotContain(v => v.ToString().Contains(secret));
        }
    }

    private sealed class RejectionSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
