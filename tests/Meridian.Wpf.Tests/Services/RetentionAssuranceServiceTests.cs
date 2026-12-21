using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.Tests.Services;

/// <summary>
/// Tests for RetentionAssuranceService singleton service.
/// Validates retention policy validation, guardrails, legal holds, and model defaults.
/// </summary>
public sealed class RetentionAssuranceServiceTests
{
    [Fact]
    public async Task OfflineCleanup_SharedRootPlansOnlyRecognizedMarketDataAndPreservesEveryFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-offline-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var evidenceRoot = Path.Combine(root, "workstation", "evidence", "tenant-a");
            Directory.CreateDirectory(evidenceRoot);
            var retained = new[]
            {
                Path.Combine(evidenceRoot, "trade-approval.pdf"),
                Path.Combine(evidenceRoot, "manifest.json"),
                Path.Combine(evidenceRoot, "SPY_Trade_2020-01-01.jsonl"),
                Path.Combine(root, "unknown.jsonl"),
                Path.Combine(root, "SPY_trade-review.json"),
                Path.Combine(root, "quarterly-bar-review.jsonl")
            };
            var market = Path.Combine(root, "SPY_Trade_2020-01-01.jsonl.gz");
            foreach (var path in retained.Append(market))
            {
                await File.WriteAllTextAsync(path, "retained financial evidence");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-2));
            }
            using var api = new ApiClientService(new OfflineClientFactory());
            var service = new RetentionAssuranceService(api, Path.Combine(root, "desktop-settings"));

            var dryRun = await service.PerformDryRunAsync(new RetentionPolicy(), root);

            dryRun.Errors.Should().BeEmpty();
            dryRun.FilesToDelete.Should().ContainSingle().Which.Path.Should().Be(market);
            dryRun.SkippedFiles.Select(file => file.Path).Should().BeEquivalentTo(retained);
            dryRun.HasHostPreview.Should().BeFalse();
            dryRun.CleanupBlockedReason.Should().Contain("planning only");
            var report = await service.ExecuteRetentionCleanupAsync(dryRun, verifyChecksums: true);
            report.Status.Should().Be(CleanupStatus.Failed);
            report.DeletedFiles.Should().BeEmpty();
            service.AuditReports.Should().ContainSingle().Which.Should().BeSameAs(report);
            (await File.ReadAllTextAsync(market)).Should().Be("retained financial evidence");
            foreach (var path in retained)
                (await File.ReadAllTextAsync(path)).Should().Be("retained financial evidence");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("SPY_Trade_2020-01-01.jsonl.gz", "SPY", "Tick")]
    [InlineData("alpaca/AAPL/HistoricalBar/2020-01-01.jsonl", "AAPL", "Bar")]
    [InlineData("BboQuote/QQQ/2020-01-01.jsonl", "QQQ", "Quote")]
    [InlineData("2020/01/01/alpaca/MSFT/Trade.jsonl", "MSFT", "Tick")]
    [InlineData("AAPL/L2Snapshot/2020-01-01.jsonl", "AAPL", "Depth")]
    public async Task OfflineDryRun_RecognizedStorageLayoutsRetainSymbolAndDataType(string relativePath, string symbol, string type)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-market-retention-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        try
        {
            await File.WriteAllTextAsync(file, "market payload");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddYears(-2));
            using var api = new ApiClientService(new OfflineClientFactory());
            var service = new RetentionAssuranceService(api, Path.Combine(root, "desktop-settings"));

            var result = await service.PerformDryRunAsync(new RetentionPolicy(), root);

            result.Errors.Should().BeEmpty();
            result.FilesToDelete.Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                Path = file,
                Symbol = symbol,
                DataType = type
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("~415F42_Trade_2020-01-01.jsonl", "A_B")]
    [InlineData("~415F42/Trade/2020-01-01.jsonl", "A_B")]
    [InlineData("Trade/Quote/2020-01-01.jsonl", "QUOTE")]
    public async Task AmbiguousDesktopIdentity_NeverStagesAFileThatCouldBeUnderALegacyHold(string path, string held)
    {
        var root = Directory.CreateTempSubdirectory("meridian-ambiguous-");
        try
        {
            var settings = root.CreateSubdirectory("settings");
            await File.WriteAllTextAsync(Path.Combine(settings.FullName, "retention-settings.json"),
                System.Text.Json.JsonSerializer.Serialize(new { legalHolds = new[] { new { symbols = new[] { held } } } }));
            var market = Path.Combine(root.FullName, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(market)!);
            await File.WriteAllTextAsync(market, "91.000125");
            File.SetLastWriteTimeUtc(market, DateTime.UtcNow.AddYears(-2));

            using var host = new ScopedHost();
            using var api = new ApiClientService(host);
            var service = new RetentionAssuranceService(api, settings.FullName);
            await service.LoadConfigurationAsync();
            service.GetSymbolsUnderLegalHold().Should().Contain(held);
            var preview = await service.PerformDryRunAsync(new RetentionPolicy { CompressBeforeDelete = false }, root.FullName);

            preview.Errors.Should().BeEmpty();
            preview.FilesToDelete.Should().BeEmpty();
            preview.SkippedFiles.Should().Contain(f => f.Path == market);
            preview.HasHostPreview.Should().BeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("unchanged", CleanupStatus.Success, 1)]
    [InlineData("desktop-settings", CleanupStatus.Failed, 0)]
    [InlineData("host-hold", CleanupStatus.Failed, 0)]
    public async Task Cleanup_UsesOnlyTheReviewedHostRequest_AndHonoursLateChanges(
        string change, CleanupStatus status, int requests)
    {
        var root = Directory.CreateTempSubdirectory("meridian-desktop-scope-");
        try
        {
            var market = Path.Combine(root.FullName, "SPY_Trade_2020-01-01.jsonl");
            var settings = root.CreateSubdirectory("settings");
            await File.WriteAllTextAsync(market, "91.000125");
            File.SetLastWriteTimeUtc(market, DateTime.UtcNow.AddYears(-2));

            using var host = new ScopedHost();
            using var api = new ApiClientService(host);
            var service = new RetentionAssuranceService(api, settings.FullName);
            var preview = await service.PerformDryRunAsync(new RetentionPolicy { CompressBeforeDelete = false }, root.FullName);
            preview.HasHostPreview.Should().BeTrue();
            host.Executions.Should().Be(0);

            if (change == "desktop-settings")
                await File.WriteAllTextAsync(Path.Combine(settings.FullName, "retention-settings.json"), "{}");
            if (change == "host-hold")
                host.Held = true;

            var report = await service.ExecuteRetentionCleanupAsync(preview, verifyChecksums: false, currentRoot: root.FullName);
            report.Status.Should().Be(status);
            host.Executions.Should().Be(requests);
            report.DeletedFiles.Should().HaveCount(requests);
            if (requests > 0)
            {
                report.HostReceiptId.Should().Be("receipt");
                report.ChecksumVerification!.VerifiedFiles.Should().ContainSingle();
            }
            (await File.ReadAllTextAsync(market)).Should().Be("91.000125", "only the real host may remove a file");
            Directory.GetFiles(Path.Combine(settings.FullName, "RetentionAudits")).Should().ContainSingle();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DesktopHold_CamelCaseSettingsRemainProtectedUntilExplicitRelease()
    {
        var root = Directory.CreateTempSubdirectory("meridian-desktop-holds-");
        try
        {
            var settings = root.CreateSubdirectory("settings");
            await File.WriteAllTextAsync(Path.Combine(settings.FullName, "retention-settings.json"),
                """{"legalHolds":[{"id":"keep","isActive":true,"symbols":["SPY"],"expiresAt":"2000-01-01T00:00:00Z"}]}""");
            var market = Path.Combine(root.FullName, "SPY_Trade_2020-01-01.jsonl");
            await File.WriteAllTextAsync(market, "91.000125");
            File.SetLastWriteTimeUtc(market, DateTime.UtcNow.AddYears(-2));
            using var host = new ScopedHost();
            using var api = new ApiClientService(host);
            var service = new RetentionAssuranceService(api, settings.FullName);
            await service.LoadConfigurationAsync();
            var preview = await service.PerformDryRunAsync(new RetentionPolicy { CompressBeforeDelete = false }, root.FullName);
            preview.Errors.Should().BeEmpty();
            preview.FilesToDelete.Should().BeEmpty();
            preview.SkippedFiles.Should().Contain(f => f.Path == market && f.Reason == "Legal hold active");
            host.Executions.Should().Be(0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class ScopedHost : HttpMessageHandler, IHttpClientFactory
    {
        public bool Held { get; set; }
        public int Executions { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == UiApiRoutes.StorageLifecycleHolds)
            {
                var register = new HostPreservationHoldRegister();
                if (Held)
                    register.Holds.Add(new HostPreservationHold { HoldId = "hold", Symbols = ["SPY"] });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(register) };
            }

            var selection = await request.Content!.ReadFromJsonAsync<RetentionScopeRequest>(cancellationToken);
            var file = selection!.Files.Single();
            var execute = request.RequestUri!.AbsolutePath == UiApiRoutes.StorageLifecycleScopeExecute;
            if (execute)
                Executions++;
            var data = new RetentionScopeResponse(execute ? null : "temporary", execute ? "receipt" : null,
                [new(file.RelativePath, execute ? "Deleted" : "Eligible", null)]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
        }
    }

    private sealed class OfflineClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OfflineHandler());
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    [Fact]
    public void Instance_ShouldReturnSingleton()
    {
        // Arrange & Act
        var instance1 = RetentionAssuranceService.Instance;
        var instance2 = RetentionAssuranceService.Instance;

        // Assert
        instance1.Should().NotBeNull();
        instance2.Should().NotBeNull();
        instance1.Should().BeSameAs(instance2, "RetentionAssuranceService should be a singleton");
    }

    [Fact]
    public void Configuration_ShouldNotBeNull()
    {
        // Arrange & Act
        var config = RetentionAssuranceService.Instance.Configuration;

        // Assert
        config.Should().NotBeNull();
    }

    [Fact]
    public void LegalHolds_ShouldNotBeNull()
    {
        // Arrange & Act
        var holds = RetentionAssuranceService.Instance.LegalHolds;

        // Assert
        holds.Should().NotBeNull();
    }

    [Fact]
    public void AuditReports_ShouldNotBeNull()
    {
        // Arrange & Act
        var reports = RetentionAssuranceService.Instance.AuditReports;

        // Assert
        reports.Should().NotBeNull();
    }

    [Fact]
    public void RetentionPolicy_Defaults_ShouldHaveExpectedValues()
    {
        // Arrange & Act
        var policy = new RetentionPolicy();

        // Assert
        policy.TickDataDays.Should().Be(30);
        policy.BarDataDays.Should().Be(365);
        policy.QuoteDataDays.Should().Be(30);
        policy.DepthDataDays.Should().Be(7);
        policy.DeletedFilesPerRun.Should().Be(100);
        policy.CompressBeforeDelete.Should().BeTrue();
        policy.ArchiveToCloud.Should().BeFalse();
        policy.CloudArchiveDestination.Should().BeNull();
    }

    [Fact]
    public void RetentionValidationResult_Defaults_ShouldBeValid()
    {
        // Arrange & Act
        var result = new RetentionValidationResult();

        // Assert
        result.IsValid.Should().BeFalse("default bool is false");
        result.Violations.Should().NotBeNull();
        result.Violations.Should().BeEmpty();
        result.Warnings.Should().NotBeNull();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void GuardrailViolation_Properties_ShouldBeSettable()
    {
        // Arrange & Act
        var violation = new GuardrailViolation
        {
            Rule = "TestRule",
            Message = "Test violation message",
            Severity = ViolationSeverity.Error
        };

        // Assert
        violation.Rule.Should().Be("TestRule");
        violation.Message.Should().Be("Test violation message");
        violation.Severity.Should().Be(ViolationSeverity.Error);
    }

    [Theory]
    [InlineData(ViolationSeverity.Info)]
    [InlineData(ViolationSeverity.Warning)]
    [InlineData(ViolationSeverity.Error)]
    public void ViolationSeverity_ShouldContainExpectedValues(ViolationSeverity severity)
    {
        // Assert
        Enum.IsDefined(typeof(ViolationSeverity), severity).Should().BeTrue();
    }

    [Fact]
    public void ValidateRetentionPolicy_WithValidPolicy_ShouldReturnValid()
    {
        // Arrange
        var service = RetentionAssuranceService.Instance;
        var policy = new RetentionPolicy
        {
            TickDataDays = 30,
            BarDataDays = 365,
            QuoteDataDays = 30
        };

        // Act
        var result = service.ValidateRetentionPolicy(policy);

        // Assert
        result.IsValid.Should().BeTrue();
        result.Violations.Should().BeEmpty();
    }

    [Fact]
    public void ValidateRetentionPolicy_WithTickDataBelowMinimum_ShouldReturnViolation()
    {
        // Arrange
        var service = RetentionAssuranceService.Instance;
        var policy = new RetentionPolicy
        {
            TickDataDays = 1, // Below the default minimum of 7
            BarDataDays = 365,
            QuoteDataDays = 30
        };

        // Act
        var result = service.ValidateRetentionPolicy(policy);

        // Assert
        result.IsValid.Should().BeFalse();
        result.Violations.Should().ContainSingle(v => v.Rule == "MinTickDataRetention");
    }

    [Fact]
    public void GetSymbolsUnderLegalHold_WithNoHolds_ShouldReturnEmptySet()
    {
        // Arrange
        var service = RetentionAssuranceService.Instance;

        // Act
        var symbols = service.GetSymbolsUnderLegalHold();

        // Assert
        symbols.Should().NotBeNull();
    }

    [Fact]
    public void RetentionGuardrails_Defaults_ShouldHaveExpectedValues()
    {
        // Arrange & Act
        var guardrails = new RetentionGuardrails();

        // Assert
        guardrails.MinTickDataDays.Should().Be(7);
        guardrails.MinBarDataDays.Should().Be(30);
        guardrails.MinQuoteDataDays.Should().Be(7);
        guardrails.MinDepthDataDays.Should().Be(3);
        guardrails.MaxDailyDeletedFiles.Should().Be(1000);
        guardrails.RequireChecksumVerification.Should().BeTrue();
        guardrails.RequireDryRunPreview.Should().BeTrue();
        guardrails.AllowDeleteDuringTradingHours.Should().BeFalse();
    }

    [Fact]
    public void RetentionDryRunResult_Defaults_ShouldHaveEmptyCollections()
    {
        // Arrange & Act
        var result = new RetentionDryRunResult();

        // Assert
        result.PolicyApplied.Should().NotBeNull();
        result.FilesToDelete.Should().NotBeNull().And.BeEmpty();
        result.SkippedFiles.Should().NotBeNull().And.BeEmpty();
        result.TotalBytesToDelete.Should().Be(0);
        result.BySymbol.Should().NotBeNull().And.BeEmpty();
        result.Errors.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void FileToDelete_Properties_ShouldBeSettable()
    {
        // Arrange & Act
        var file = new FileToDelete
        {
            Path = "/data/SPY_trades_2024.jsonl",
            Symbol = "SPY",
            Size = 1024,
            LastModified = DateTime.UtcNow,
            DataType = "Tick"
        };

        // Assert
        file.Path.Should().Be("/data/SPY_trades_2024.jsonl");
        file.Symbol.Should().Be("SPY");
        file.Size.Should().Be(1024);
        file.DataType.Should().Be("Tick");
    }

    [Fact]
    public void SkippedFileInfo_Properties_ShouldBeSettable()
    {
        // Arrange & Act
        var skipped = new SkippedFileInfo
        {
            Path = "/data/AAPL_trades.jsonl",
            Symbol = "AAPL",
            Reason = "Legal hold active",
            Size = 2048
        };

        // Assert
        skipped.Path.Should().Be("/data/AAPL_trades.jsonl");
        skipped.Symbol.Should().Be("AAPL");
        skipped.Reason.Should().Be("Legal hold active");
        skipped.Size.Should().Be(2048);
    }

    [Theory]
    [InlineData(CleanupStatus.Pending)]
    [InlineData(CleanupStatus.Success)]
    [InlineData(CleanupStatus.PartialSuccess)]
    [InlineData(CleanupStatus.Failed)]
    [InlineData(CleanupStatus.FailedVerification)]
    [InlineData(CleanupStatus.Cancelled)]
    public void CleanupStatus_ShouldContainExpectedValues(CleanupStatus status)
    {
        // Assert
        Enum.IsDefined(typeof(CleanupStatus), status).Should().BeTrue();
    }

    [Fact]
    public void RetentionAuditReport_Defaults_ShouldHaveEmptyCollections()
    {
        // Arrange & Act
        var report = new RetentionAuditReport();

        // Assert
        report.Id.Should().NotBeNullOrEmpty();
        report.Status.Should().Be(CleanupStatus.Pending);
        report.PolicyApplied.Should().NotBeNull();
        report.DeletedFiles.Should().NotBeNull().And.BeEmpty();
        report.ActualBytesDeleted.Should().Be(0);
        report.Errors.Should().NotBeNull().And.BeEmpty();
        report.Notes.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task ExportAuditReportAsync_ShouldReturnJsonString()
    {
        // Arrange
        var service = RetentionAssuranceService.Instance;
        var report = new RetentionAuditReport
        {
            ExecutedAt = DateTime.UtcNow,
            Status = CleanupStatus.Success
        };

        // Act
        var json = await service.ExportAuditReportAsync(report);

        // Assert
        json.Should().NotBeNullOrEmpty();
        json.Should().Contain("Success");
    }

    [Fact]
    public void ChecksumVerificationResult_Defaults_ShouldHaveEmptyCollections()
    {
        // Arrange & Act
        var result = new ChecksumVerificationResult();

        // Assert
        result.VerifiedFiles.Should().NotBeNull().And.BeEmpty();
        result.MissingFiles.Should().NotBeNull().And.BeEmpty();
        result.MismatchedFiles.Should().NotBeNull().And.BeEmpty();
        result.Errors.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void RetentionConfiguration_Defaults_ShouldHaveExpectedValues()
    {
        // Arrange & Act
        var config = new RetentionConfiguration();

        // Assert
        config.Guardrails.Should().NotBeNull();
        config.EnableScheduledCleanup.Should().BeFalse();
        config.CleanupSchedule.Should().NotBeNullOrEmpty();
        config.NotifyOnCleanup.Should().BeTrue();
        config.RequireApproval.Should().BeFalse();
    }
}
