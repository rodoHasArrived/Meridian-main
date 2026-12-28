using FluentAssertions;
using Meridian.Contracts.Etl;
using Meridian.Infrastructure.Etl;
using Meridian.Infrastructure.Etl.Sftp;
using Meridian.Storage.Etl;
using System.Text;

namespace Meridian.Tests.Infrastructure.Etl;

public sealed class SftpInfrastructureTests : IDisposable
{
    private const string Fingerprint = "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF";
    private const string OpenSshFingerprint = "SHA256:ABEiM0RVZneImaq7zN3u/wARIjNEVWZ3iJmqu8zd7v8";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-sftp-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void NormalizeSha256Fingerprint_WithOpenSshBase64_ShouldReturnHexFingerprint()
    {
        var normalized = SftpConnectionOptions.NormalizeSha256Fingerprint(OpenSshFingerprint);

        normalized.Should().Be(Fingerprint);
    }

    [Fact]
    public async Task StageFileAsync_AbortsIfTheRemoteFileGrewAfterListing()
    {
        var client = new RecordingSftpClient { DownloadPayload = "0123456789" };
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), new RecordingSftpClientFactory(client),
            new EnvironmentSftpCredentialResolver(), ReadySftp);
        var file = new EtlRemoteFile
        {
            Name = "transfer.tmp",
            Path = "/inbound/positions.csv",
            SizeBytes = 6,
            ByteLimit = 6,
            LastModifiedUtc = DateTimeOffset.UtcNow
        };
        var download = () => reader.StageFileAsync("inbox", CreateSource(), file);
        await download.Should().ThrowAsync<InvalidDataException>();
        client.DisconnectCalls.Should().Be(1);
        client.DeletedPaths.Should().BeEmpty();
        client.RenameCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task ListFilesAsync_WithoutPinnedHostKey_ShouldFailClosedBeforeConnecting()
    {
        var factory = new RecordingSftpClientFactory(new RecordingSftpClient());
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), factory, new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(hostKeyFingerprint: null);

        var act = () => reader.ListFilesAsync(source);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*hostKeySha256Fingerprint is required*");
        factory.CreateCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("ftp://custodian.example.com/inbound", "*sftp:// scheme*")]
    [InlineData("sftp://ops@custodian.example.com/inbound", "*must not include user info*")]
    [InlineData("sftp://custodian.example.com", "*must include an absolute remote path*")]
    [InlineData("sftp://custodian.example.com/", "*must include an absolute remote path*")]
    [InlineData("sftp://custodian.example.com/inbound?x=1", "*must not include query or fragment*")]
    [InlineData("sftp://custodian.example.com/inbound#files", "*must not include query or fragment*")]
    public async Task ListFilesAsync_WithInvalidUri_ShouldFailClosedBeforeConnecting(string location, string message)
    {
        var factory = new RecordingSftpClientFactory(new RecordingSftpClient());
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), factory, new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(location: location);

        var act = () => reader.ListFilesAsync(source);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        factory.CreateCalls.Should().Be(0);
    }

    [Fact]
    public async Task ListFilesAsync_WithPinnedHostKey_ShouldPassNormalizedConnectionOptionsAndDisconnect()
    {
        var client = new RecordingSftpClient
        {
            Entries =
            [
                new RecordingSftpFileEntry("positions.csv", "/inbound/positions.csv", 42),
                new RecordingSftpFileEntry("readme.txt", "/inbound/readme.txt", 8),
                new RecordingSftpFileEntry("archive", "/inbound/archive", 0, IsDirectory: true)
            ]
        };
        var factory = new RecordingSftpClientFactory(client);
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), factory, new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(
            location: "sftp://custodian.example.com:2222/inbound",
            hostKeyFingerprint: "SHA256:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF");

        var files = await reader.ListFilesAsync(source);

        files.Should().ContainSingle().Which.Path.Should().Be("/inbound/positions.csv");
        factory.Options.Should().NotBeNull();
        factory.Options!.Host.Should().Be("custodian.example.com");
        factory.Options.Port.Should().Be(2222);
        factory.Options.HostKeySha256Fingerprint.Should().Be(Fingerprint);
        client.ListPaths.Should().Equal("/inbound");
        client.ConnectCalls.Should().Be(1);
        client.DisconnectCalls.Should().Be(1);
    }

    [Theory]
    [InlineData("*", new[] { "old_trades.csv", "positions.csv", "trades.csv", "trades_2026.csv", "trades_2026.xlsx" })]
    [InlineData("trades_*.csv", new[] { "trades_2026.csv" })]
    [InlineData("trades.csv", new[] { "trades.csv" })]
    [InlineData("TRADES.CSV", new[] { "trades.csv" })]
    [InlineData("trades_????.*", new[] { "trades_2026.csv", "trades_2026.xlsx" })]
    [InlineData("*.xlsx; positions.csv", new[] { "positions.csv", "trades_2026.xlsx" })]
    public async Task ListFilesAsync_MatchesPatternsLikeTheLocalReader(string pattern, string[] expected)
    {
        // The local reader lists through Directory.EnumerateFiles: wildcards over the whole name.
        // The SFTP reader used to honour only "*.ext" and treat anything else as a substring, so
        // "*" and "trades_*.csv" matched nothing and "trades.csv" also matched "old_trades.csv".
        var client = new RecordingSftpClient
        {
            Entries =
            [
                new RecordingSftpFileEntry("trades.csv", "/inbound/trades.csv", 1),
                new RecordingSftpFileEntry("old_trades.csv", "/inbound/old_trades.csv", 1),
                new RecordingSftpFileEntry("trades_2026.csv", "/inbound/trades_2026.csv", 1),
                new RecordingSftpFileEntry("trades_2026.xlsx", "/inbound/trades_2026.xlsx", 1),
                new RecordingSftpFileEntry("positions.csv", "/inbound/positions.csv", 1)
            ]
        };
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), new RecordingSftpClientFactory(client), new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(filePattern: pattern);

        var files = await reader.ListFilesAsync(source);

        files.Select(f => f.Name).Should().Equal(expected);
    }

    [Fact]
    public async Task StageFileAsync_WithRemoteFileOutsideSourceRoot_ShouldFailClosedBeforeConnecting()
    {
        var factory = new RecordingSftpClientFactory(new RecordingSftpClient());
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), factory, new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(location: "sftp://custodian.example.com/inbound");
        var file = new EtlRemoteFile
        {
            Path = "/archive/positions.csv",
            Name = "positions.csv"
        };

        var act = () => reader.StageFileAsync("job-1", source, file);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*under the configured source path*");
        factory.CreateCalls.Should().Be(0);
    }

    [Fact]
    public async Task StageFileAsync_WithTraversalFileName_ShouldFailClosedAtStagingBoundary()
    {
        var client = new RecordingSftpClient { DownloadPayload = "id,value" };
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), new RecordingSftpClientFactory(client), new EnvironmentSftpCredentialResolver(), ReadySftp);
        var file = new EtlRemoteFile
        {
            Path = "/inbound/evil.csv",
            Name = "../evil.csv"
        };

        var act = () => reader.StageFileAsync("job-1", CreateSource(), file);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*must not contain path segments*");
        client.ConnectCalls.Should().Be(1);
        client.DownloadPaths.Should().Equal("/inbound/evil.csv");
        client.DisconnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task ListFilesAsync_WhenCancellationAlreadyRequested_ShouldFailBeforeCreatingClient()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var factory = new RecordingSftpClientFactory(new RecordingSftpClient());
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), factory, new EnvironmentSftpCredentialResolver(), ReadySftp);

        var act = () => reader.ListFilesAsync(CreateSource(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        factory.CreateCalls.Should().Be(0);
    }

    [Fact]
    public async Task PublishAsync_WhenCancellationAlreadyRequested_ShouldFailBeforeCreatingClient()
    {
        var localPath = await CreateLocalFileAsync("extract.csv");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var factory = new RecordingSftpClientFactory(new RecordingSftpClient());
        var publisher = CreatePublisher(factory);

        var act = () => publisher.PublishAsync(CreateDestination(), localPath, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        factory.CreateCalls.Should().Be(0);
    }

    [Fact]
    public async Task PublishAsync_WhenUploadFails_ShouldDisconnectSession()
    {
        var localPath = await CreateLocalFileAsync("extract.csv");
        var client = new RecordingSftpClient { ThrowOnUpload = true };
        var factory = new RecordingSftpClientFactory(client);
        var publisher = CreatePublisher(factory);

        var act = () => publisher.PublishAsync(CreateDestination(), localPath);

        await act.Should().ThrowAsync<IOException>();
        client.ConnectCalls.Should().Be(1);
        client.RenameCalls.Should().BeEmpty();
        client.DisconnectCalls.Should().Be(1);
        client.DeletedPaths.Should().BeEmpty("the failed upload never created a remote temp file");
    }

    [Fact]
    public async Task PublishAsync_ForSingleFile_ShouldUploadTemporaryFileThenRenameWithOverwriteSetting()
    {
        var localPath = await CreateLocalFileAsync("extract.csv");
        var client = new RecordingSftpClient();
        var publisher = CreatePublisher(new RecordingSftpClientFactory(client));
        var destination = CreateDestination(overwriteIfExists: false);

        await publisher.PublishAsync(destination, localPath);

        client.UploadedPaths.Should().ContainSingle(path => path.StartsWith("/drop/extract.csv.meridian-upload-", StringComparison.Ordinal));
        client.RenameCalls.Should().ContainSingle();
        var rename = client.RenameCalls.Single();
        rename.OldPath.Should().Be(client.UploadedPaths.Single());
        rename.NewPath.Should().Be("/drop/extract.csv");
        rename.CanOverwrite.Should().BeFalse();
        client.DeletedPaths.Should().BeEmpty();
        client.DisconnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task PublishAsync_ForDirectory_ShouldUploadEachFileAtomicallyWithOverwriteEnabled()
    {
        var outbound = Path.Combine(_root, "outbound");
        Directory.CreateDirectory(Path.Combine(outbound, "nested"));
        await File.WriteAllTextAsync(Path.Combine(outbound, "root.csv"), "root");
        await File.WriteAllTextAsync(Path.Combine(outbound, "nested", "child.csv"), "child");
        var client = new RecordingSftpClient();
        var publisher = CreatePublisher(new RecordingSftpClientFactory(client));

        await publisher.PublishAsync(CreateDestination(), outbound);

        client.UploadedPaths.Should().HaveCount(2);
        client.RenameCalls.Select(call => call.NewPath).Should().BeEquivalentTo(
            "/drop/root.csv",
            "/drop/nested/child.csv");
        client.RenameCalls.Should().OnlyContain(call => call.CanOverwrite);
    }

    [Fact]
    public async Task PublishAsync_ForDirectory_ShouldHonourOverwriteIfExistsFalse()
    {
        var outbound = Path.Combine(_root, "outbound-no-overwrite");
        Directory.CreateDirectory(outbound);
        await File.WriteAllTextAsync(Path.Combine(outbound, "root.csv"), "root");
        var client = new RecordingSftpClient();
        var publisher = CreatePublisher(new RecordingSftpClientFactory(client));

        await publisher.PublishAsync(CreateDestination(overwriteIfExists: false), outbound);

        client.RenameCalls.Should().ContainSingle();
        client.RenameCalls.Single().CanOverwrite.Should().BeFalse();
    }

    [Fact]
    public async Task PublishAsync_WhenRenameFails_ShouldDeleteTemporaryRemoteFileAndDisconnect()
    {
        var localPath = await CreateLocalFileAsync("extract.csv");
        var client = new RecordingSftpClient { ThrowOnRename = true };
        var publisher = CreatePublisher(new RecordingSftpClientFactory(client));

        var act = () => publisher.PublishAsync(CreateDestination(), localPath);

        await act.Should().ThrowAsync<IOException>();
        client.UploadedPaths.Should().ContainSingle();
        client.DeletedPaths.Should().Equal(client.UploadedPaths);
        client.DisconnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task PostProcessFileAsync_ForNestedArchivePath_CreatesRemoteParentsBeforeRename()
    {
        var client = new RecordingSftpClient();
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), new RecordingSftpClientFactory(client), new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(
            postProcessingAction: EtlSourcePostProcessingAction.MoveToArchive,
            archiveLocation: "/archive/2026/06");
        var file = new EtlRemoteFile
        {
            Path = "/inbound/positions.csv",
            Name = "positions.csv"
        };

        await reader.PostProcessFileAsync(source, file, succeeded: true);

        client.CreatedDirectories.Should().Equal("/archive", "/archive/2026", "/archive/2026/06");
        client.RenameCalls.Should().ContainSingle(call =>
            call.OldPath == "/inbound/positions.csv" &&
            call.NewPath == "/archive/2026/06/positions.csv" &&
            !call.CanOverwrite);
        client.DisconnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task PostProcessFileAsync_WhenArchiveNameHoldsDifferentContent_RetainsBothRemoteSources()
    {
        var client = new RecordingSftpClient { DownloadPayload = "symbol,qty\nMSFT,250\n" };
        client.SeedRemoteFile("/archive/positions.csv", "symbol,qty\nAAPL,100\n");
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), new RecordingSftpClientFactory(client), new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(
            postProcessingAction: EtlSourcePostProcessingAction.MoveToArchive,
            archiveLocation: "/archive");
        var file = new EtlRemoteFile { Path = "/inbound/positions.csv", Name = "positions.csv" };

        await reader.PostProcessFileAsync(source, file, succeeded: true);

        // The occupied name is never renamed over, and the source is not deleted: it is renamed
        // to a deterministic content-addressed sibling so both remote sources survive.
        client.RenameCalls.Should().ContainSingle(call =>
            call.OldPath == "/inbound/positions.csv" &&
            call.NewPath.StartsWith("/archive/positions.sha256-", StringComparison.Ordinal) &&
            call.NewPath.EndsWith(".csv", StringComparison.Ordinal) &&
            !call.CanOverwrite);
        client.DeletedPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task PostProcessFileAsync_WhenArchiveNameHoldsIdenticalContent_IsAnIdempotentReplay()
    {
        var client = new RecordingSftpClient { DownloadPayload = "symbol,qty\nMSFT,250\n" };
        client.SeedRemoteFile("/archive/positions.csv", "symbol,qty\nMSFT,250\n");
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), new RecordingSftpClientFactory(client), new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(
            postProcessingAction: EtlSourcePostProcessingAction.MoveToArchive,
            archiveLocation: "/archive");
        var file = new EtlRemoteFile { Path = "/inbound/positions.csv", Name = "positions.csv" };

        await reader.PostProcessFileAsync(source, file, succeeded: true);

        // The move already happened; finishing it means consuming the source, not renaming again.
        client.RenameCalls.Should().BeEmpty();
        client.DeletedPaths.Should().Equal("/inbound/positions.csv");
    }

    [Fact]
    public async Task PostProcessFileAsync_ForErrorAction_MovesOnlyFailedFiles()
    {
        var client = new RecordingSftpClient();
        var reader = new SftpFileSourceReader(new EtlStagingStore(_root), new RecordingSftpClientFactory(client), new EnvironmentSftpCredentialResolver(), ReadySftp);
        var source = CreateSource(
            postProcessingAction: EtlSourcePostProcessingAction.MoveToError,
            errorLocation: "/error");
        var file = new EtlRemoteFile
        {
            Path = "/inbound/positions.csv",
            Name = "positions.csv"
        };

        await reader.PostProcessFileAsync(source, file, succeeded: true);
        await reader.PostProcessFileAsync(source, file, succeeded: false);

        client.RenameCalls.Should().ContainSingle(call =>
            call.OldPath == "/inbound/positions.csv" &&
            call.NewPath == "/error/positions.csv" &&
            !call.CanOverwrite);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private async Task<string> CreateLocalFileAsync(string name)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);
        await File.WriteAllTextAsync(path, "id,value");
        return path;
    }

    private static EtlSourceDefinition CreateSource(
        string location = "sftp://custodian.example.com/inbound",
        string? hostKeyFingerprint = Fingerprint,
        EtlSourcePostProcessingAction postProcessingAction = EtlSourcePostProcessingAction.LeaveInPlace,
        string? archiveLocation = null,
        string? errorLocation = null,
        string filePattern = "*.csv")
        => new()
        {
            Kind = EtlSourceKind.Sftp,
            Location = location,
            FilePattern = filePattern,
            Username = "ops",
            SecretRef = "password",
            HostKeySha256Fingerprint = hostKeyFingerprint,
            PostProcessingAction = postProcessingAction,
            ArchiveLocation = archiveLocation,
            ErrorLocation = errorLocation
        };

    // These tests exercise transport mechanics against an injected client, so the capability
    // gate is satisfied by construction; the build-time SFTP flag is covered separately in
    // SftpCapabilityServiceTests.
    private static SftpFilePublisher CreatePublisher(ISftpClientFactory factory)
        => new(factory, new EnvironmentSftpCredentialResolver(), new ReadySftpCapabilityService());

    private sealed class ReadySftpCapabilityService : ISftpCapabilityService
    {
        public bool RealSftpEnabled => true;

        public SftpCapabilityStatus Evaluate(EtlSourceDefinition source) => Ready();

        public SftpCapabilityStatus Evaluate(EtlDestinationDefinition destination) => Ready();

        private static SftpCapabilityStatus Ready()
            => new(true, true, true, true, true, true, true, []);
    }

    private static EtlDestinationDefinition CreateDestination(bool overwriteIfExists = true)
        => new()
        {
            Kind = EtlDestinationKind.Sftp,
            Location = "sftp://partner.example.com/drop",
            Username = "ops",
            SecretRef = "password",
            HostKeySha256Fingerprint = Fingerprint,
            OverwriteIfExists = overwriteIfExists
        };

    // These tests inject their own client to exercise transport mechanics, so the build-time
    // capability gate is not what they are covering. A default EnableSftp=false build would
    // otherwise fail them all at the gate before any transport ran.
    private static readonly ISftpCapabilityService ReadySftp = new AlwaysReadySftpCapabilityService();

    private sealed class AlwaysReadySftpCapabilityService : ISftpCapabilityService
    {
        public bool RealSftpEnabled => true;

        public SftpCapabilityStatus Evaluate(EtlSourceDefinition source) => Status();

        public SftpCapabilityStatus Evaluate(EtlDestinationDefinition destination) => Status();

        private static SftpCapabilityStatus Status() =>
            new(true, true, true, true, true, true, true, Array.Empty<string>());
    }

    private sealed class RecordingSftpClientFactory(RecordingSftpClient client) : ISftpClientFactory
    {
        public int CreateCalls { get; private set; }
        public SftpConnectionOptions? Options { get; private set; }

        public ISftpClient Create(SftpConnectionOptions options)
        {
            CreateCalls++;
            Options = options;
            return client;
        }
    }

    private sealed class RecordingSftpClient : ISftpClient
    {
        private readonly HashSet<string> _remoteFiles = new(StringComparer.Ordinal);

        public IReadOnlyList<ISftpFileEntry> Entries { get; init; } = [];
        public string DownloadPayload { get; init; } = string.Empty;
        public Dictionary<string, string> PayloadsByPath { get; } = new(StringComparer.Ordinal);
        public bool ThrowOnUpload { get; init; }
        public bool ThrowOnRename { get; init; }
        public int ConnectCalls { get; private set; }
        public int DisconnectCalls { get; private set; }
        public List<string> ListPaths { get; } = [];
        public List<string> DownloadPaths { get; } = [];
        public List<string> UploadedPaths { get; } = [];
        public List<(string OldPath, string NewPath, bool CanOverwrite)> RenameCalls { get; } = [];
        public List<string> DeletedPaths { get; } = [];
        public List<string> CreatedDirectories { get; } = [];

        public void Connect() => ConnectCalls++;
        public void Disconnect() => DisconnectCalls++;

        public IEnumerable<ISftpFileEntry> ListDirectory(string path)
        {
            ListPaths.Add(path);
            return Entries;
        }

        public void DownloadFile(string path, Stream output)
        {
            DownloadPaths.Add(path);
            var payload = PayloadsByPath.TryGetValue(path, out var scoped) ? scoped : DownloadPayload;
            var bytes = Encoding.UTF8.GetBytes(payload);
            output.Write(bytes);
        }

        public void SeedRemoteFile(string path, string payload)
        {
            _remoteFiles.Add(path);
            PayloadsByPath[path] = payload;
        }

        public void UploadFile(Stream input, string path, bool canOverwrite)
        {
            if (ThrowOnUpload)
                throw new IOException("simulated upload failure");

            UploadedPaths.Add(path);
            _remoteFiles.Add(path);
        }

        public void RenameFile(string oldPath, string newPath, bool canOverwrite)
        {
            RenameCalls.Add((oldPath, newPath, canOverwrite));
            if (ThrowOnRename)
                throw new IOException("simulated rename failure");

            _remoteFiles.Remove(oldPath);
            _remoteFiles.Add(newPath);
        }

        public void DeleteFile(string path)
        {
            DeletedPaths.Add(path);
            _remoteFiles.Remove(path);
        }

        public bool Exists(string path) => _remoteFiles.Contains(path);
        public void CreateDirectory(string path)
        {
            CreatedDirectories.Add(path);
            _remoteFiles.Add(path);
        }
        public void Dispose() { }
    }

    private sealed record RecordingSftpFileEntry(
        string Name,
        string FullName,
        long Length,
        bool IsDirectory = false,
        bool IsSymbolicLink = false) : ISftpFileEntry
    {
        public DateTime LastWriteTimeUtc { get; init; } = DateTime.UtcNow;
    }
}
