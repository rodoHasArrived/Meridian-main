using FluentAssertions;
using Meridian.Application.Config.Credentials;
using Meridian.DataIntegration.Credentials;
using System.Text.Json;
using Xunit;

namespace Meridian.Tests.Application.Config;

/// <summary>OAuth secrets persist in the shared encrypted vault without plaintext rewrites.</summary>
public sealed class OAuthTokenPersistencePermissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-oauth-vault", Guid.NewGuid().ToString("N"));
    private string TokenPath => Path.Combine(_root, ".mdc", "oauth_tokens.json");
    private static OAuthToken SampleToken(string secret = "access-secret") => new(secret, "Bearer",
        DateTimeOffset.UtcNow.AddHours(1), "refresh-secret");

    [Fact]
    public async Task StoreToken_RestartsFromEncryptedVaultWithoutPlaintextFiles()
    {
        await new FileProviderCredentialStore(_root).SaveOAuthTokenAsync("custom-provider", SampleToken());
        var reopened = (await new FileProviderCredentialStore(_root).ReadOAuthTokensAsync())["custom-provider"];
        reopened.AccessToken.Should().Be("access-secret");
        reopened.RefreshToken.Should().Be("refresh-secret");
        File.Exists(TokenPath).Should().BeFalse();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            (await File.ReadAllTextAsync(file)).Should().NotContain("access-secret").And.NotContain("refresh-secret");
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("connection")]
    [InlineData("account")]
    [InlineData("environment")]
    public async Task ScopedTokens_RestartRotationAndDeletionPreserveOtherOwners(string dimension)
    {
        var first = new ProviderCredentialScope("tenant-a", "connection-a", "account-a", "paper");
        var second = new ProviderCredentialScope(
            dimension == "tenant" ? "tenant-b" : "tenant-a",
            dimension == "connection" ? "connection-b" : "connection-a",
            dimension == "account" ? "account-b" : "account-a",
            dimension == "environment" ? "live" : "paper");
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveOAuthTokenAsync("provider", SampleToken("legacy-access"));
        (await vault.ReadScopedOAuthTokensAsync(first)).Should().BeEmpty();
        (await vault.ReadScopedOAuthTokensAsync(second)).Should().BeEmpty();
        await Task.WhenAll(
            new FileProviderCredentialStore(_root).SaveScopedOAuthTokenAsync("provider", SampleToken("first-access"), first),
            new FileProviderCredentialStore(_root).SaveScopedOAuthTokenAsync("provider", SampleToken("second-access"), second));
        var reopened = new FileProviderCredentialStore(_root);
        (await reopened.ReadScopedOAuthTokensAsync(first))["provider"].AccessToken.Should().Be("first-access");
        (await reopened.ReadScopedOAuthTokensAsync(second))["provider"].AccessToken.Should().Be("second-access");
        await reopened.SaveScopedOAuthTokenAsync("provider", SampleToken("rotated-access"), first);
        (await vault.ReadScopedOAuthTokensAsync(first))["provider"].AccessToken.Should().Be("rotated-access");
        await reopened.SaveScopedOAuthTokenAsync("provider", null, first);
        await File.WriteAllTextAsync(vault.VaultPath, "corrupt-primary-after-scoped-deletion");
        (await vault.ReadScopedOAuthTokensAsync(first)).Should().BeEmpty();
        (await vault.ReadScopedOAuthTokensAsync(second))["provider"].AccessToken.Should().Be("second-access");
        (await vault.ReadOAuthTokensAsync()).Should().ContainSingle().Which.Value.AccessToken.Should().Be("legacy-access");
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            (await File.ReadAllTextAsync(file)).Should().NotContain("first-access").And.NotContain("second-access")
                .And.NotContain("rotated-access").And.NotContain("refresh-secret");
    }

    [Fact]
    public async Task Vault_NeitherImportsNorErasesRetainedPlaintextTokens()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
        var legacy = JsonSerializer.Serialize(new Dictionary<string, OAuthToken> { ["provider"] = SampleToken() });
        await File.WriteAllTextAsync(TokenPath, legacy);
        await File.WriteAllTextAsync(TokenPath + ".migrated", "interrupted-import-secret");
        var scope = new ProviderCredentialScope("tenant", "connection", "account", "paper");
        var vault = new FileProviderCredentialStore(_root);

        (await vault.ReadOAuthTokensAsync()).Should().BeEmpty();
        (await vault.ReadScopedOAuthTokensAsync(scope)).Should().BeEmpty();
        await vault.SaveScopedOAuthTokenAsync("provider", SampleToken("owned-access"), scope);

        (await vault.ReadOAuthTokensAsync()).Should().BeEmpty("owned tokens never claim unassigned ones");
        (await File.ReadAllTextAsync(TokenPath)).Should().Be(legacy);
        (await File.ReadAllTextAsync(TokenPath + ".migrated")).Should().Be("interrupted-import-secret");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestrictAccess_MakesRetainedFilesOwnerOnlyWithoutChangingThem(bool retainOriginal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
        await File.WriteAllTextAsync(TokenPath + ".migrated", "interrupted-import-secret");
        if (retainOriginal)
            await File.WriteAllTextAsync(TokenPath, "original-secret");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(TokenPath + ".migrated", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            if (retainOriginal)
                File.SetUnixFileMode(TokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }

        RetainedCredentialFileAccess.RestrictAccess(TokenPath);

        (await File.ReadAllTextAsync(TokenPath + ".migrated")).Should().Be("interrupted-import-secret");
        File.Exists(TokenPath).Should().Be(retainOriginal);
        if (retainOriginal)
            (await File.ReadAllTextAsync(TokenPath)).Should().Be("original-secret");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(TokenPath + ".migrated").Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (retainOriginal)
                File.GetUnixFileMode(TokenPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void ScopedRestriction_PropagatesPermissionWriteFailure()
    {
        var failure = new UnauthorizedAccessException("permission change refused");
        var restrict = () => RetainedCredentialFileAccess.RestrictOwnerOnly(TokenPath,
            _ => UnixFileMode.UserRead | UnixFileMode.OtherRead, (_, _) => throw failure);
        restrict.Should().Throw<UnauthorizedAccessException>().Which.Should().BeSameAs(failure);
    }

    [Fact]
    public void ScopedRestriction_RefusesUnverifiedPermissionChange()
    {
        var restrict = () => RetainedCredentialFileAccess.RestrictOwnerOnly(TokenPath,
            _ => UnixFileMode.UserRead | UnixFileMode.OtherRead, (_, _) => { });
        restrict.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task SeparateStores_PreserveOtherProvidersAndDoNotResurrectDeletedTokens()
    {
        var first = new FileProviderCredentialStore(_root);
        var second = new FileProviderCredentialStore(_root);
        await first.SaveOAuthTokenAsync("first", SampleToken());
        await second.SaveOAuthTokenAsync("second", SampleToken());
        await second.SaveOAuthTokenAsync("first", null);
        await first.SaveOAuthTokenAsync("third", SampleToken());

        var reopened = await new FileProviderCredentialStore(_root).ReadOAuthTokensAsync();
        reopened.Keys.Should().BeEquivalentTo("second", "third");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuditFailures_ReportCommittedSaveAndDeleteAndPreserveOtherOwners(bool scoped)
    {
        var scope = new ProviderCredentialScope("tenant", "connection", "account", "paper");
        var other = new ProviderCredentialScope("other-tenant", "connection", "account", "paper");
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveOAuthTokenAsync(scoped ? "provider" : "unrelated", SampleToken("unassigned-access"));
        await vault.SaveScopedOAuthTokenAsync("provider", SampleToken("other-tenant-access"), other);
        var auditPath = Path.Combine(_root, ".mdc", "provider-credentials.audit.jsonl");
        File.Delete(auditPath);
        Directory.CreateDirectory(auditPath);
        Task Save(OAuthToken? token) => scoped
            ? vault.SaveScopedOAuthTokenAsync("provider", token, scope)
            : vault.SaveOAuthTokenAsync("provider", token);
        Task<IReadOnlyDictionary<string, OAuthToken>> Read() => scoped
            ? vault.ReadScopedOAuthTokensAsync(scope)
            : vault.ReadOAuthTokensAsync();

        var save = () => Save(SampleToken("owned-access"));
        (await save.Should().ThrowAsync<ProviderCredentialAuditDeferredException>()).Which.VaultCommitted.Should().BeTrue();
        (await Read())["provider"].AccessToken.Should().Be("owned-access");

        var delete = () => Save(null);
        (await delete.Should().ThrowAsync<ProviderCredentialAuditDeferredException>()).Which.VaultCommitted.Should().BeTrue();
        (await Read()).Should().NotContainKey("provider");
        // The recovery generation must also respect the committed deletion.
        await File.WriteAllTextAsync(vault.VaultPath, "corrupt-primary");
        (await Read()).Should().NotContainKey("provider");
        (await vault.ReadScopedOAuthTokensAsync(other))["provider"].AccessToken.Should().Be("other-tenant-access");
        (await vault.ReadOAuthTokensAsync())[scoped ? "provider" : "unrelated"].AccessToken.Should().Be("unassigned-access");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TruncatedPrimary_RecoversTokensWithoutOverwritingUsableBackup(string truncated)
    {
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveOAuthTokenAsync("retained", SampleToken());
        await vault.SaveOAuthTokenAsync("later", SampleToken("later-access"));
        await File.WriteAllTextAsync(vault.VaultPath, truncated);

        var reopened = new FileProviderCredentialStore(_root);
        (await reopened.ReadOAuthTokensAsync())["retained"].AccessToken.Should().Be("access-secret");
        await reopened.SaveOAuthTokenAsync("new", SampleToken("new-access"));
        await File.WriteAllTextAsync(vault.VaultPath, "corrupt-again");

        (await vault.ReadOAuthTokensAsync())["retained"].AccessToken.Should().Be("access-secret");
    }

    [Fact]
    public async Task ProviderCredentialMutationsAndOAuthMutationsPreserveEachOther()
    {
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveOAuthTokenAsync("custom-provider", SampleToken());
        await vault.SaveAsync(new ProviderCredentialSaveRequest("alpaca", new Dictionary<string, string?>
        {
            ["KeyId"] = "provider-key",
            ["SecretKey"] = "provider-secret"
        }));
        await vault.SaveOAuthTokenAsync("other-provider", SampleToken("other-access"));
        await vault.DeleteAsync("alpaca");
        var reopened = new FileProviderCredentialStore(_root);
        var tokens = await reopened.ReadOAuthTokensAsync();
        tokens["custom-provider"].AccessToken.Should().Be("access-secret");
        tokens["other-provider"].AccessToken.Should().Be("other-access");
        await reopened.SaveAsync(new ProviderCredentialSaveRequest("polygon", new Dictionary<string, string?> { ["apiKey"] = "retained-key" }));
        await reopened.SaveOAuthTokenAsync("custom-provider", null);
        (await reopened.ReadForProviderAsync("polygon"))!.Get("apiKey").Should().Be("retained-key");
        (await reopened.ReadOAuthTokensAsync()).Should().NotContainKey("custom-provider");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
