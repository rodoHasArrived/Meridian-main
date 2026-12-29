using FluentAssertions;
using Meridian.Application.Composition.Startup;
using Meridian.Core.Logging;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Application.Composition.Startup;

/// <summary>
/// The handlers for faults nothing catches (performance-010). Sequential because they write to and
/// close the process's Serilog logger.
/// </summary>
[Collection("Sequential")]
public sealed class HostFaultHandlerTests : TempDirectoryTestBase
{
    [Fact]
    public void FaultsReachTheLogFile_AndOnlyATerminatingOneClosesTheLogger()
    {
        LoggingSetup.Initialize(new LoggingOptions(), TestDataRoot);
        try
        {
            SharedStartupBootstrapper.OnUnobservedTaskException(null, new UnobservedTaskExceptionEventArgs(
                new AggregateException(new InvalidOperationException("background fault"))));
            LoggingSetup.ForContext("Program").Information("still logging");
            SharedStartupBootstrapper.OnUnhandledException(this, new UnhandledExceptionEventArgs(
                new InvalidOperationException("fatal fault"), isTerminating: true));
        }
        finally
        {
            LoggingSetup.CloseAndFlush();
        }

        var log = string.Concat(Directory.GetFiles(Path.Combine(TestDataRoot, "_logs")).Select(File.ReadAllText));
        log.Should().Contain("background fault");
        log.Should().Contain("still logging", "an unobserved task exception does not end the host, so its log must stay open");
        log.Should().MatchRegex(@"\[FTL\].*terminating on an unhandled exception").And.Contain("fatal fault");
    }
}
