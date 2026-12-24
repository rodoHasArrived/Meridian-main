using FluentAssertions;
using Meridian.Application.Composition.Startup;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.Core.Exceptions;
using Meridian.DataIntegration.Credentials;
using Meridian.Platform.Results;
using Meridian.Testing;
using Xunit;

namespace Meridian.Tests.Application.Composition.Startup;

/// <summary>A missing configuration file is a first run only when nothing shows an earlier installation.</summary>
[Trait("Category", "Unit")]
[Collection("Sequential")]
public sealed class MissingConfigurationGuardTests : IDisposable
{
    private const string DataRootVariable = "MDC_DATA_ROOT";
    private readonly string? _originalDataRoot = Environment.GetEnvironmentVariable(DataRootVariable);
    private readonly TestArtifactDirectory _artifacts = TestArtifactDirectory.Create(nameof(MissingConfigurationGuardTests));

    public MissingConfigurationGuardTests() => Environment.SetEnvironmentVariable(DataRootVariable, null);

    private string ConfigPath => Path.Combine(_artifacts.RootPath, "appsettings.json");

    private string DataRoot => Path.Combine(_artifacts.RootPath, "data");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DataRootVariable, _originalDataRoot);
        _artifacts.Dispose();
    }

    [Fact]
    public void FreshStart_IsAllowed_AndLookingForEvidenceCreatesNothing()
    {
        MissingConfigurationGuard.FindExistingInstallation(ConfigPath).Should().BeNull();
        Directory.EnumerateFileSystemEntries(_artifacts.RootPath).Should().BeEmpty();

        Start().Should().NotThrow();
    }

    [Theory]
    [InlineData("_logs/meridian-20260101.log")]
    [InlineData("postgresql/data/PG_VERSION")]
    [InlineData("runtime/lifecycle/receipts/start.json")]
    [InlineData("demo-workspace/appsettings.demo.json")]
    [InlineData("lost+found/block")]
    public void FilesThatDoNotShowAConfiguration_AreNotEvidence(string file)
    {
        WriteData(DataRoot, file);
        Directory.CreateDirectory(Path.Combine(DataRoot, "governance"));

        Start().Should().NotThrow();
    }

    [Fact]
    public void SecondStart_AfterAFreshOneThatSavedData_IsAllowed()
    {
        MissingConfigurationGuard.EnsureCanStart(ConfigPath);
        WriteData(DataRoot, "governance/user-accounts.json");

        Start().Should().NotThrow();
    }

    [Fact]
    public void CollectorRun_IsNeverRefused_AndDoesNotBlockALaterFreshHost()
    {
        MissingConfigurationGuard.RecordStart(ConfigPath);
        WriteData(DataRoot, "SPY/trades.jsonl");
        Start().Should().NotThrow();

        File.WriteAllText(ConfigPath + ".backup-20260101-000000", "{}");
        var collector = () => MissingConfigurationGuard.RecordStart(ConfigPath);
        collector.Should().NotThrow();
        Start().Should().Throw<LostConfigurationException>("the collector run must not hide the loss");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedProviderCredentials_Refuse_EvenAfterAFreshStart(bool startedFresh)
    {
        if (startedFresh)
            MissingConfigurationGuard.EnsureCanStart(ConfigPath);
        await new FileProviderCredentialStore(DataRoot).SaveAsync(new("alpaca",
            new Dictionary<string, string?> { ["KeyId"] = "vault-key", ["SecretKey"] = "vault-secret" }, "paper"));

        Start().Should().Throw<LostConfigurationException>().Which.Message
            .Should().Contain(ConfigPath).And.Contain("saved provider credentials").And.Contain("Restore the file");
    }

    [Theory]
    [InlineData("appsettings.json.backup-20260101-000000")]
    [InlineData("appsettings.json.backup.20260101-000000")]
    [InlineData("appsettings.json.last-known-good")]
    [InlineData("appsettings.json.invalid-20260101.bak")]
    [InlineData("config/appsettings.json.backup-20260101-000000")]
    public void EarlierCopies_Refuse(string copy)
    {
        WriteData(_artifacts.RootPath, copy);

        Start().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public async Task FileSavedDuringAFreshRunAndThenLost_Refuses()
    {
        MissingConfigurationGuard.EnsureCanStart(ConfigPath);
        await new ConfigStore(ConfigPath).SaveAsync(new AppConfig());
        File.Delete(ConfigPath);

        Start().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public void LinkToALostFile_Refuses()
    {
        File.CreateSymbolicLink(ConfigPath, Path.Combine(_artifacts.RootPath, "mounted", "appsettings.json"));

        Start().Should().Throw<LostConfigurationException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedData_Refuses_UnderTheDefaultOrTheEnvironmentDataRoot(bool fromEnvironment)
    {
        var root = fromEnvironment ? Path.Combine(_artifacts.RootPath, "mounted") : DataRoot;
        if (fromEnvironment)
            Environment.SetEnvironmentVariable(DataRootVariable, root);
        WriteData(root, "governance/user-accounts.json");

        Start().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public void EvidenceThatCannotBeRead_Refuses()
    {
        // A file where the data directory belongs cannot be listed by any user, including root.
        File.WriteAllText(DataRoot, string.Empty);

        Start().Should().Throw<LostConfigurationException>().Which.Message.Should().Contain("could not be checked");
    }

    [Fact]
    public void ReadOnlyConfigurationDirectory_StillRecordsThatAFileWasUsed()
    {
        MissingConfigurationGuard.EnsureCanStart(ConfigPath);
        File.WriteAllText(ConfigPath, "{}");
        // A directory in the way of the record stands in for a directory that cannot be written.
        Directory.CreateDirectory(ConfigPath + MissingConfigurationGuard.StartedWithFileSuffix);
        MissingConfigurationGuard.EnsureCanStart(ConfigPath);
        Directory.Delete(ConfigPath + MissingConfigurationGuard.StartedWithFileSuffix);
        File.Delete(ConfigPath);

        Start().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public void NewFile_IsTheDeliberateWayToStartFresh()
    {
        WriteData(DataRoot, "governance/user-accounts.json");
        Start().Should().Throw<LostConfigurationException>();

        File.WriteAllText(ConfigPath, "{}");

        Start().Should().NotThrow();
    }

    [Fact]
    public void Refusal_IsShownAsAMissingConfigurationWhateverThePathContains()
    {
        var error = new LostConfigurationException("/srv/tls-timeout/appsettings.json", "saved data exists");

        FriendlyErrorFormatter.Format(error).Code.Should().Be("Meridian-CFG-005");
        ErrorCodeExtensions.FromException(error).Should().Be(ErrorCode.ConfigurationMissing);
    }

    private Action Start() => () => MissingConfigurationGuard.EnsureCanStart(ConfigPath);

    private static void WriteData(string root, string relativePath)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
    }
}
