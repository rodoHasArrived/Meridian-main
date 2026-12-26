using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Platform.Results;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Serilog.Core;
using Xunit;

namespace Meridian.Tests.Application.Commands;

[Trait("Category", "Unit")]
[Collection("Sequential")]
public sealed class SecurityMasterCommandsEdgarTests
{
    [Fact]
    public async Task ExecuteAsync_EdgarProvider_InvokesOrchestratorWithoutFileImportService()
    {
        var orchestrator = new FakeEdgarIngestOrchestrator();
        var command = new SecurityMasterCommands(
            importService: null,
            log: Logger.None,
            securityMasterService: null,
            edgarIngestOrchestrator: orchestrator);

        var originalOut = Console.Out;
        try
        {
            using var writer = new StringWriter();
            Console.SetOut(writer);

            var result = await command.ExecuteAsync(
                [
                    "--security-master-ingest",
                    "--provider", "edgar",
                    "--scope", "all-filers",
                    "--include-xbrl",
                    "--include-filing-documents",
                    "--cik", "789019",
                    "--max-filers", "5",
                    "--dry-run"
                ],
                CancellationToken.None);

            result.Success.Should().BeTrue();
            orchestrator.LastRequest.Should().NotBeNull();
            orchestrator.LastRequest!.Scope.Should().Be("all-filers");
            orchestrator.LastRequest.IncludeXbrl.Should().BeTrue();
            orchestrator.LastRequest.IncludeFilingDocuments.Should().BeTrue();
            orchestrator.LastRequest.Cik.Should().Be("789019");
            orchestrator.LastRequest.MaxFilers.Should().Be(5);
            orchestrator.LastRequest.DryRun.Should().BeTrue();
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public async Task ExecuteAsync_FileIngestWithoutPath_ReturnsRequiredFieldBeforeConfiguration()
    {
        var command = new SecurityMasterCommands(
            importService: null,
            log: Logger.None);

        var originalError = Console.Error;
        try
        {
            using var writer = new StringWriter();
            Console.SetError(writer);

            var result = await command.ExecuteAsync(["--security-master-ingest"]);

            result.Error.Should().Be(ErrorCode.RequiredFieldMissing);
            writer.ToString().Should().Contain("Usage: --security-master-ingest <file.csv|file.json>");
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task ExecuteAsync_FileIngestUnsupportedExtension_ReturnsValidationBeforeConfiguration()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-security-master-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "securities.txt");
        await File.WriteAllTextAsync(filePath, "Ticker,Name,AssetClass,Currency\nSPY,SPDR S&P 500 ETF,Equity,USD\n");

        var command = new SecurityMasterCommands(
            importService: null,
            log: Logger.None);

        var originalError = Console.Error;
        try
        {
            using var writer = new StringWriter();
            Console.SetError(writer);

            var result = await command.ExecuteAsync(["--security-master-ingest", filePath]);

            result.Error.Should().Be(ErrorCode.ValidationFailed);
            writer.ToString().Should().Contain("Unsupported file format: .txt");
        }
        finally
        {
            Console.SetError(originalError);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_FileIngestWithoutValidatedAuthority_FailsBeforeImportServiceCall()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-security-master-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "securities.csv");
        await File.WriteAllTextAsync(filePath, "Ticker,Name,AssetClass,Currency\nSPY,SPDR S&P 500 ETF,Equity,USD\n");
        var importService = new TrackingImportService();
        var command = new SecurityMasterCommands(importService, Logger.None);

        var originalError = Console.Error;
        try
        {
            using var writer = new StringWriter();
            Console.SetError(writer);

            var result = await command.ExecuteAsync(
                ["--security-master-ingest", filePath, "--imported-by", "spoofed.operator"]);

            result.Error.Should().Be(ErrorCode.AuthenticationFailed);
            importService.CallCount.Should().Be(0);
            writer.ToString().Should().Contain("requires a validated operator or workload authority");
        }
        finally
        {
            Console.SetError(originalError);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("{", false)]
    [InlineData("[]", true)]
    public async Task ExecuteAsync_FileWithZeroCountedRows_RefusesMalformedJsonAndAcceptsEmptyBatch(string content, bool expectedSuccess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var path = Path.Combine(Path.GetTempPath(), $"securities-{Guid.NewGuid():N}.json");
        var service = Substitute.For<ISecurityMasterService>();
        var importer = new SecurityMasterImportService(service, new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance);
        var command = new SecurityMasterCommands(importer, Logger.None, fileImportAuthority: new TestFileAuthority());
        try
        {
            await File.WriteAllTextAsync(path, content, timeout.Token);
            var result = await command.ExecuteAsync(["--security-master-ingest", path], timeout.Token);
            result.Success.Should().Be(expectedSuccess);
            if (!expectedSuccess)
                result.Error.Should().Be(ErrorCode.ValidationFailed);
            await service.DidNotReceive().CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class TestFileAuthority : ISecurityMasterCliImportAuthority
    {
        public bool TryResolveActor(out string actor)
        {
            actor = "synthetic-import-operator";
            return true;
        }
    }

    private sealed class FakeEdgarIngestOrchestrator : IEdgarIngestOrchestrator
    {
        public EdgarIngestRequest? LastRequest { get; private set; }

        public Task<EdgarIngestResult> IngestAsync(
            EdgarIngestRequest request, Func<CreateSecurityRequest, CancellationToken, Task<Guid>>? stageDraft, CancellationToken ct)
            => IngestAsync(request, ct);

        public Task<EdgarIngestResult> IngestAsync(EdgarIngestRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(new EdgarIngestResult(
                FilersProcessed: 0,
                TickerAssociationsStored: 0,
                FactsStored: 0,
                SecurityDataStored: 0,
                SecuritiesCreated: 0,
                SecuritiesAmended: 0,
                SecuritiesSkipped: 0,
                ConflictsDetected: 0,
                DryRun: request.DryRun,
                Errors: []));
        }
    }

    private sealed class TrackingImportService : ISecurityMasterImportService
    {
        public int CallCount { get; private set; }

        public Task<SecurityMasterImportResult> ImportAsync(
            string fileContent,
            string fileExtension,
            string actor,
            IProgress<SecurityMasterImportProgress>? progress = null,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(new SecurityMasterImportResult(0, 0, 0, 0, []));
        }
    }
}
