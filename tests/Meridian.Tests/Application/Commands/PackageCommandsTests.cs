using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Core.Config;
using Meridian.Storage.Packaging;
using Serilog;
using Xunit;

namespace Meridian.Tests.Application.Commands;

/// <summary>
/// Tests for the PackageCommands CLI command handler.
/// Validates argument parsing and routing logic.
/// </summary>
public class PackageCommandsTests
{
    private static readonly AppConfig TestConfig = new()
    {
        DataRoot = "test-data"
    };

    private static readonly ILogger Logger = new LoggerConfiguration()
        .MinimumLevel.Debug()
        .WriteTo.Console()
        .CreateLogger();

    [Fact]
    public void CanHandle_WithPackageFlag_ReturnsTrue()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        cmd.CanHandle(new[] { "--package" }).Should().BeTrue();
    }

    [Fact]
    public void CanHandle_WithImportPackageFlag_ReturnsTrue()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        cmd.CanHandle(new[] { "--import-package", "test.zip" }).Should().BeTrue();
    }

    [Fact]
    public void CanHandle_WithListPackageFlag_ReturnsTrue()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        cmd.CanHandle(new[] { "--list-package", "test.zip" }).Should().BeTrue();
    }

    [Fact]
    public void CanHandle_WithValidatePackageFlag_ReturnsTrue()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        cmd.CanHandle(new[] { "--validate-package", "test.zip" }).Should().BeTrue();
    }

    [Fact]
    public void CanHandle_WithNoPackageFlags_ReturnsFalse()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        cmd.CanHandle(new[] { "--help" }).Should().BeFalse();
    }

    [Fact]
    public void CanHandle_CaseInsensitive_ReturnsTrue()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        cmd.CanHandle(new[] { "--PACKAGE" }).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_ImportWithoutPath_ReturnsErrorCode()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        var result = await CommandTestConsole.CaptureErrorAsync(
            () => cmd.ExecuteAsync(new[] { "--import-package" }));
        result.ExitCode.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteAsync_ListWithoutPath_ReturnsErrorCode()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        var result = await CommandTestConsole.CaptureErrorAsync(
            () => cmd.ExecuteAsync(new[] { "--list-package" }));
        result.ExitCode.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteAsync_ValidateWithoutPath_ReturnsErrorCode()
    {
        var cmd = new PackageCommands(TestConfig, Logger);
        var result = await CommandTestConsole.CaptureErrorAsync(
            () => cmd.ExecuteAsync(new[] { "--validate-package" }));
        result.ExitCode.Should().Be(2);
    }

    [Theory]
    [InlineData("zip", PackageFormat.Zip)]
    [InlineData("tar.gz", PackageFormat.TarGz)]
    [InlineData("tgz", PackageFormat.TarGz)]
    [InlineData("7z", PackageFormat.SevenZip)]
    public void TryParsePackageFormat_WithSupportedFormat_ReturnsFormat(
        string value,
        PackageFormat expected)
    {
        PackageCommands.TryParsePackageFormat(value, out var format).Should().BeTrue();
        format.Should().Be(expected);
    }

    [Fact]
    public async Task ExecuteAsync_WithUnsupportedPackageFormat_ReturnsValidationError()
    {
        var cmd = new PackageCommands(TestConfig, Logger);

        var result = await CommandTestConsole.CaptureErrorAsync(
            () => cmd.ExecuteAsync(new[] { "--package", "--package-format", "csv" }));

        result.Success.Should().BeFalse();
        result.ExitCode.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteAsync_ValidateCancelledByCaller_ReturnsCancelledNotSuccess()
    {
        // Arrange: a real, valid package, so the only reason not to answer VALID is the cancellation.
        var root = Path.Combine(Path.GetTempPath(), $"meridian-package-cmd-{Guid.NewGuid():N}");
        var dataRoot = Path.Combine(root, "data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "AAPL", "Trade"));
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(dataRoot, "AAPL", "Trade", "2026-01-03.jsonl"),
                "{\"Timestamp\":\"2026-01-03T10:00:00Z\",\"Symbol\":\"AAPL\",\"Price\":185.5,\"Size\":100}\n");
            var created = await new PortableDataPackager(dataRoot).CreatePackageAsync(new PackageOptions
            {
                Name = "validate-cancel",
                OutputDirectory = Path.Combine(root, "out")
            });
            created.Success.Should().BeTrue();
            var cmd = new PackageCommands(TestConfig, Logger);
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            // Act
            var result = await cmd.ExecuteAsync(new[] { "--validate-package", created.PackagePath! }, cts.Token);

            // Assert: not a pass, and not left to propagate (host shutdown handling exits 0).
            result.Success.Should().BeFalse();
            result.ExitCode.Should().Be(1);

            var completed = await cmd.ExecuteAsync(new[] { "--validate-package", created.PackagePath! });
            completed.Success.Should().BeTrue();
        }
        finally
        {
            try
            { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }
}
