using FluentAssertions;
using Meridian.DataIntegration.Credentials;
using Xunit;

namespace Meridian.Tests.Application.Config;

/// <summary>
/// A provider can invalidate the previous refresh token as soon as it rotates, so an acknowledged
/// provider-wide token save must be recoverable from either vault generation.
/// </summary>
public sealed class OAuthRotationRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-oauth-rotation", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("corrupt-primary")]
    [InlineData(null)]
    public async Task SavedRotation_RestartRecoversTheReplacementRefreshToken(string? corruption)
    {
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveOAuthTokenAsync("other-provider", Token("other"));
        await vault.SaveOAuthTokenAsync("provider", Token("original"));
        await vault.SaveOAuthTokenAsync("provider", Token("replacement"));
        if (corruption is null)
            File.Delete(vault.VaultPath);
        else
            await File.WriteAllTextAsync(vault.VaultPath, corruption);

        var recovered = await new FileProviderCredentialStore(_root).ReadOAuthTokensAsync();

        recovered["provider"].AccessToken.Should().Be("replacement-access");
        recovered["provider"].RefreshToken.Should().Be("replacement-refresh",
            "the provider invalidated the original refresh token when rotation succeeded");
        recovered["other-provider"].RefreshToken.Should().Be("other-refresh");
    }

    [Fact]
    public async Task RotationBackupFailure_IsNotAcknowledgedAndCanRetry()
    {
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveOAuthTokenAsync("provider", Token("original"));
        var backup = vault.VaultPath + ".bak";
        File.Delete(backup);
        Directory.CreateDirectory(backup);

        var failure = await Record.ExceptionAsync(() => vault.SaveOAuthTokenAsync("provider", Token("replacement")));

        (failure is IOException or UnauthorizedAccessException).Should().BeTrue("one generation still lacks the replacement");
        (await vault.ReadOAuthTokensAsync())["provider"].RefreshToken.Should().Be("replacement-refresh");
        Directory.Delete(backup);
        await vault.SaveOAuthTokenAsync("provider", Token("replacement"));
        await File.WriteAllTextAsync(vault.VaultPath, "corrupt-primary");
        (await new FileProviderCredentialStore(_root).ReadOAuthTokensAsync())["provider"]
            .RefreshToken.Should().Be("replacement-refresh");
    }

    private static OAuthToken Token(string value) => new(value + "-access", "Bearer",
        DateTimeOffset.UtcNow.AddHours(1), value + "-refresh");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
