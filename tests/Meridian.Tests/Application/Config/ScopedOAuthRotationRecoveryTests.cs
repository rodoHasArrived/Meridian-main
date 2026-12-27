using FluentAssertions;
using Meridian.DataIntegration.Credentials;
using Xunit;

namespace Meridian.Tests.Application.Config;

/// <summary>Owned token rotations recover from either vault generation without touching other owners.</summary>
public sealed class ScopedOAuthRotationRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-scoped-oauth-rotation", Guid.NewGuid().ToString("N"));
    private static readonly ProviderCredentialScope Owner = new("tenant-a", "connection-a", "account-a", "paper");
    private static readonly ProviderCredentialScope Other = new("tenant-b", "connection-a", "account-a", "paper");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("corrupt-primary")]
    [InlineData(null)]
    public async Task SavedRotation_RestartRecoversOnlyTheOwnersReplacementToken(string? corruption)
    {
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveOAuthTokenAsync("provider", Token("unassigned"));
        await vault.SaveScopedOAuthTokenAsync("provider", Token("foreign"), Other);
        await vault.SaveScopedOAuthTokenAsync("provider", Token("original"), Owner);
        await vault.SaveScopedOAuthTokenAsync("provider", Token("replacement"), Owner);
        if (corruption is null)
            File.Delete(vault.VaultPath);
        else
            await File.WriteAllTextAsync(vault.VaultPath, corruption);

        var restarted = new FileProviderCredentialStore(_root);

        var owned = (await restarted.ReadScopedOAuthTokensAsync(Owner))["provider"];
        owned.AccessToken.Should().Be("replacement-access");
        owned.RefreshToken.Should().Be("replacement-refresh",
            "the provider invalidated this owner's original refresh token when rotation succeeded");
        (await restarted.ReadScopedOAuthTokensAsync(Other))["provider"].RefreshToken.Should().Be("foreign-refresh");
        (await restarted.ReadOAuthTokensAsync())["provider"].RefreshToken.Should().Be("unassigned-refresh");
    }

    [Fact]
    public async Task RotationBackupFailure_IsNotAcknowledgedAndCanRetryForTheSameOwner()
    {
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveScopedOAuthTokenAsync("provider", Token("foreign"), Other);
        await vault.SaveScopedOAuthTokenAsync("provider", Token("original"), Owner);
        var backup = vault.VaultPath + ".bak";
        File.Delete(backup);
        Directory.CreateDirectory(backup);

        var failure = await Record.ExceptionAsync(() => vault.SaveScopedOAuthTokenAsync("provider", Token("replacement"), Owner));

        (failure is IOException or UnauthorizedAccessException).Should().BeTrue("one generation still lacks the replacement");
        (await vault.ReadScopedOAuthTokensAsync(Owner))["provider"].RefreshToken.Should().Be("replacement-refresh");
        Directory.Delete(backup);
        await vault.SaveScopedOAuthTokenAsync("provider", Token("replacement"), Owner);
        await File.WriteAllTextAsync(vault.VaultPath, "corrupt-primary");
        var restarted = new FileProviderCredentialStore(_root);
        (await restarted.ReadScopedOAuthTokensAsync(Owner))["provider"].RefreshToken.Should().Be("replacement-refresh");
        (await restarted.ReadScopedOAuthTokensAsync(Other))["provider"].RefreshToken.Should().Be("foreign-refresh");
    }

    private static OAuthToken Token(string value) => new(value + "-access", "Bearer",
        DateTimeOffset.UtcNow.AddHours(1), value + "-refresh");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
