using FluentAssertions;
using Meridian.DataIntegration.Credentials;
using Xunit;

namespace Meridian.Tests.DataIntegration.Credentials;

public class OAuthTokenTests
{
    [Fact]
    public void OAuthToken_IsExpired_TrueWhenPastExpiration()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(-5)
        );

        // Assert
        token.IsExpired.Should().BeTrue();
    }

    [Fact]
    public void OAuthToken_IsExpired_FalseWhenNotExpired()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1)
        );

        // Assert
        token.IsExpired.Should().BeFalse();
    }

    [Fact]
    public void OAuthToken_IsExpiringSoon_TrueWhenWithin5Minutes()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(3)
        );

        // Assert
        token.IsExpiringSoon.Should().BeTrue();
    }

    [Fact]
    public void OAuthToken_IsExpiringSoon_FalseWhenMoreThan5Minutes()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)
        );

        // Assert
        token.IsExpiringSoon.Should().BeFalse();
    }

    [Fact]
    public void OAuthToken_CanRefresh_TrueWhenRefreshTokenPresent()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            RefreshToken: "refresh_token_value"
        );

        // Assert
        token.CanRefresh.Should().BeTrue();
    }

    [Fact]
    public void OAuthToken_CanRefresh_FalseWhenNoRefreshToken()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            RefreshToken: null
        );

        // Assert
        token.CanRefresh.Should().BeFalse();
    }

    [Fact]
    public void OAuthToken_CanRefresh_FalseWhenRefreshTokenExpired()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            RefreshToken: "refresh_token_value",
            RefreshTokenExpiresAt: DateTimeOffset.UtcNow.AddMinutes(-5)
        );

        // Assert
        token.CanRefresh.Should().BeFalse();
    }

    [Fact]
    public void OAuthToken_TimeUntilExpiration_CalculatesCorrectly()
    {
        // Arrange
        var expiresAt = DateTimeOffset.UtcNow.AddHours(2);
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: expiresAt
        );

        // Assert
        token.TimeUntilExpiration.TotalHours.Should().BeApproximately(2, 0.1);
    }

    [Fact]
    public void OAuthToken_LifetimeRemainingPercent_CalculatesCorrectly()
    {
        // Arrange
        var issuedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: expiresAt,
            IssuedAt: issuedAt
        );

        // Assert
        token.LifetimeRemainingPercent.Should().BeApproximately(50, 5);
    }

    [Fact]
    public void OAuthToken_LifetimeRemainingPercent_ZeroWhenExpired()
    {
        // Arrange
        var issuedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: expiresAt,
            IssuedAt: issuedAt
        );

        // Assert
        token.LifetimeRemainingPercent.Should().Be(0);
    }

    [Fact]
    public void OAuthToken_LifetimeRemainingPercent_100WhenNoIssuedAt()
    {
        // Arrange
        var token = new OAuthToken(
            AccessToken: "test_token",
            TokenType: "Bearer",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            IssuedAt: null
        );

        // Assert
        token.LifetimeRemainingPercent.Should().Be(100);
    }
}
