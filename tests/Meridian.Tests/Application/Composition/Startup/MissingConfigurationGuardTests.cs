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
    private readonly string _originalDirectory = Environment.CurrentDirectory;
    private readonly TestArtifactDirectory _artifacts = TestArtifactDirectory.Create(nameof(MissingConfigurationGuardTests));

    public MissingConfigurationGuardTests() => Environment.SetEnvironmentVariable(DataRootVariable, null);

    private string ConfigPath => Path.Combine(_artifacts.RootPath, "appsettings.json");

    private string DataRoot => Path.Combine(_artifacts.RootPath, "data");

    public void Dispose()
    {
        Environment.CurrentDirectory = _originalDirectory;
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

    [Theory]
    [InlineData("config/appsettings.json")]
    [InlineData("appsettings.json")]
    public void FileLostFromAnAncestor_AfterAStartThatUsedIt_Refuses(string file)
    {
        StartFrom("opt/meridian/bin");
        WriteData(_artifacts.RootPath, Path.Combine("opt/meridian", file));
        var used = DefaultConfigPathResolver.Resolve();
        used.Should().Be(Path.Combine(_artifacts.RootPath, "opt/meridian", file));
        MissingConfigurationGuard.EnsureCanStart(used);
        File.Delete(used);

        StartOnDefaultPath().Should().Throw<LostConfigurationException>().Which.Message
            .Should().Contain(used + MissingConfigurationGuard.StartedWithFileSuffix);
    }

    [Theory]
    [InlineData("opt/meridian/config/appsettings.json.backup-20260101-000000")]
    [InlineData("opt/meridian/data/.started-with-configuration")]
    [InlineData("opt/meridian/data/_catalog/manifest.json")]
    [InlineData("opt/appsettings.json.last-known-good")]
    public void MeridianRecordsInAnAncestor_Refuse(string file)
    {
        StartFrom("opt/meridian/bin");
        WriteData(_artifacts.RootPath, file);

        StartOnDefaultPath().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public async Task SavedProviderCredentialsInAnAncestor_Refuse()
    {
        StartFrom("opt/meridian/bin");
        await new FileProviderCredentialStore(Path.Combine(_artifacts.RootPath, "opt", "meridian", "data")).SaveAsync(new("alpaca",
            new Dictionary<string, string?> { ["KeyId"] = "vault-key", ["SecretKey"] = "vault-secret" }, "paper"));

        StartOnDefaultPath().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public void LinkToALostFileInAnAncestor_Refuses()
    {
        StartFrom("opt/meridian/bin");
        var directory = Directory.CreateDirectory(Path.Combine(_artifacts.RootPath, "opt", "meridian", "config")).FullName;
        File.CreateSymbolicLink(Path.Combine(directory, "appsettings.json"), Path.Combine(directory, "mounted.json"));

        StartOnDefaultPath().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public void UnrelatedFilesInAnAncestor_AreNotEvidence()
    {
        StartFrom("home/operator/meridian");
        foreach (var file in new[]
        {
            "home/operator/data/photos/holiday.jpg", "home/operator/appsettings.Development.json", "home/operator/notes.txt",
            "home/config" /* a file, not a directory */, "home/data" /* likewise */
        })
            WriteData(_artifacts.RootPath, file);

        StartOnDefaultPath().Should().NotThrow();
        StartOnDefaultPath().Should().NotThrow("the first start left a record");
    }

    [Fact]
    public void ExplicitPath_DoesNotLookInAncestors()
    {
        StartFrom("opt/meridian/bin");
        WriteData(_artifacts.RootPath, "opt/meridian/config/appsettings.json.host-started");
        var chosen = Path.Combine(_artifacts.RootPath, "opt", "meridian", "other", "appsettings.json");

        var start = () => MissingConfigurationGuard.EnsureCanStart(chosen);

        start.Should().NotThrow("the operator named one place, and nothing was lost from it");
    }

    [Fact]
    public void AnotherConfigurationSharingTheDataRoot_DoesNotWithdrawTheRecord()
    {
        var shared = Path.Combine(_artifacts.RootPath, "mounted");
        Environment.SetEnvironmentVariable(DataRootVariable, shared);
        Start().Should().NotThrow();
        WriteData(shared, "governance/user-accounts.json");
        WriteData(shared, "demo-workspace/appsettings.demo.json");

        MissingConfigurationGuard.EnsureCanStart(Path.Combine(shared, "demo-workspace", "appsettings.demo.json"));

        Start().Should().NotThrow("running the demo does not give the ordinary host a configuration file");
    }

    [Theory]
    [InlineData("opt/meridian/bin/appsettings.json")]
    [InlineData("opt/meridian/bin/config/appsettings.json")]
    [InlineData("opt/meridian/config/appsettings.json")]
    public void TheConfigurationTheFreshStartWasMissing_WithdrawsTheRecord(string file)
    {
        var shared = Path.Combine(_artifacts.RootPath, "mounted");
        Environment.SetEnvironmentVariable(DataRootVariable, shared);
        StartFrom("opt/meridian/bin");
        StartOnDefaultPath().Should().NotThrow();
        WriteData(shared, "governance/user-accounts.json");
        WriteData(_artifacts.RootPath, file);
        StartOnDefaultPath().Should().NotThrow();

        // The whole configuration directory is lost, as when a container is created again.
        Directory.Delete(Path.Combine(_artifacts.RootPath, "opt"), recursive: true);
        StartFrom("opt/meridian/bin");

        StartOnDefaultPath().Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public void ConfigurationDirectoryLostWithItsData_Refuses()
    {
        // The data went under the configuration directory, so the environment data root holds only the record.
        var shared = Path.Combine(_artifacts.RootPath, "mounted");
        Environment.SetEnvironmentVariable(DataRootVariable, shared);
        var used = Path.Combine(_artifacts.RootPath, "app", "appsettings.json");
        WriteData(_artifacts.RootPath, "app/appsettings.json");
        MissingConfigurationGuard.EnsureCanStart(used);
        Directory.Delete(Path.Combine(_artifacts.RootPath, "app"), recursive: true);

        var start = () => MissingConfigurationGuard.EnsureCanStart(used);

        start.Should().Throw<LostConfigurationException>().Which.Message.Should().Contain(shared);
    }

    [Fact]
    public void DirectoryLostAfterAFreshStartElsewhere_Refuses_ButNotForTheFreshStart()
    {
        var shared = Path.Combine(_artifacts.RootPath, "mounted");
        Environment.SetEnvironmentVariable(DataRootVariable, shared);
        Start().Should().NotThrow();
        WriteData(shared, "governance/user-accounts.json");
        string[] used = [Path.Combine(_artifacts.RootPath, "one", "appsettings.json"), Path.Combine(_artifacts.RootPath, "two", "appsettings.json")];
        foreach (var path in used)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
            MissingConfigurationGuard.EnsureCanStart(path);
            MissingConfigurationGuard.EnsureCanStart(path);
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }

        foreach (var path in used)
        {
            var start = () => MissingConfigurationGuard.EnsureCanStart(path);
            start.Should().Throw<LostConfigurationException>("each file used with this data root is remembered");
        }

        Start().Should().NotThrow("nothing was lost from the path that never had a file");
    }

    [Fact]
    public void ConfigDirectoryLostBesideItsDataRoot_Refuses()
    {
        var used = Path.Combine(_artifacts.RootPath, "config", "appsettings.json");
        WriteData(_artifacts.RootPath, "config/appsettings.json");
        MissingConfigurationGuard.EnsureCanStart(used);
        Directory.Delete(Path.GetDirectoryName(used)!, recursive: true);

        var start = () => MissingConfigurationGuard.EnsureCanStart(used);

        start.Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public void DemoSharingTheDataRoot_DoesNotStopAFirstStart()
    {
        var shared = Path.Combine(_artifacts.RootPath, "mounted");
        Environment.SetEnvironmentVariable(DataRootVariable, shared);
        WriteData(shared, "demo-workspace/appsettings.demo.json");
        MissingConfigurationGuard.EnsureCanStart(Path.Combine(shared, "demo-workspace", "appsettings.demo.json"));

        Start().Should().NotThrow();
    }

    [Fact]
    public void Command_LeavesARecordOnlyWhenItSavedData()
    {
        var record = Path.Combine(DataRoot, MissingConfigurationGuard.StartedWithoutFileName);
        using (MissingConfigurationGuard.RecordCommand(ConfigPath))
            File.Exists(record).Should().BeTrue("an interrupted import must not leave data without a record");
        File.Exists(record).Should().BeFalse();

        using (MissingConfigurationGuard.RecordCommand(ConfigPath))
            WriteData(DataRoot, "historical/SPY.jsonl");

        Start().Should().NotThrow();
    }

    [Fact]
    public void Command_DoesNotHideALostFile()
    {
        WriteData(DataRoot, "governance/user-accounts.json");
        using (MissingConfigurationGuard.RecordCommand(ConfigPath))
            WriteData(DataRoot, "historical/SPY.jsonl");

        Start().Should().Throw<LostConfigurationException>();
    }

    private void StartFrom(string directory)
        => Environment.CurrentDirectory = Directory.CreateDirectory(Path.Combine(_artifacts.RootPath, directory)).FullName;

    private static Action StartOnDefaultPath() => () => MissingConfigurationGuard.EnsureCanStart(DefaultConfigPathResolver.Resolve());

    private Action Start() => () => MissingConfigurationGuard.EnsureCanStart(ConfigPath);

    private static void WriteData(string root, string relativePath)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
    }
}
