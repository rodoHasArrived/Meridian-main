using System.Net.Http;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class EffectiveConfigurationViewModelTests
{
    private static readonly EffectiveConfigurationResponseDto Response = new(
        DateTimeOffset.Parse("2026-11-30T05:00:00Z"),
        null,
        [
            new("alpaca.feed", "sip", "env:MDC_ALPACA_FEED", ConfigurationChangeImpact.ReconnectProvider, "iex"),
            new("storage.namingConvention", "BySymbol", "default", ConfigurationChangeImpact.RestartHost)
        ],
        []);

    private static Func<CancellationToken, Task<ApiResponse<EffectiveConfigurationResponseDto>>> Returns(
        ApiResponse<EffectiveConfigurationResponseDto> response) => _ => Task.FromResult(response);

    private static Func<CancellationToken, Task<ConfigurationChangeStatus?>> Pending(params string[] paths)
        => _ => Task.FromResult<ConfigurationChangeStatus?>(new ConfigurationChangeStatus(
            ConfigurationChangeImpact.ReconnectProvider,
            [],
            paths.Select(path => new ConfigurationFieldChange(path, ConfigurationChangeImpact.ReconnectProvider)).ToArray(),
            DateTimeOffset.UtcNow));

    [Fact]
    public async Task Refresh_ShowsResolvedRowsWithSourceReplacedValueAndPendingState()
    {
        var model = new EffectiveConfigurationViewModel(
            Returns(new ApiResponse<EffectiveConfigurationResponseDto> { Success = true, StatusCode = 200, Data = Response }),
            Pending("alpaca"));

        await model.RefreshAsync();

        model.HasRows.Should().BeTrue();
        model.StatusText.Should().BeEmpty();
        model.SummaryText.Should().Be("2 of 2 settings · 1 overridden outside the saved file");
        var feed = model.Rows.Single(row => row.Key == "alpaca.feed");
        feed.Value.Should().Be("sip");
        feed.ReplacedText.Should().Be("Replaces iex");
        feed.SourceOrigin.Should().Be("MDC_ALPACA_FEED");
        feed.IsPending.Should().BeTrue();
        model.Rows.Single(row => row.Key == "storage.namingConvention").IsPending.Should().BeFalse();
    }

    [Fact]
    public async Task SearchText_FiltersRowsAndReportsNoMatch()
    {
        var model = new EffectiveConfigurationViewModel(
            Returns(new ApiResponse<EffectiveConfigurationResponseDto> { Success = true, StatusCode = 200, Data = Response }),
            Pending());
        await model.RefreshAsync();

        model.SearchText = "storage";
        model.Rows.Select(row => row.Key).Should().Equal("storage.namingConvention");

        model.SearchText = "no-such-setting";
        model.HasRows.Should().BeFalse();
        model.StatusText.Should().Be("No settings match “no-such-setting”.");
    }

    [Fact]
    public async Task PermissionDenial_ExplainsTheRequiredPermissionWithoutRetry()
    {
        var model = new EffectiveConfigurationViewModel(
            Returns(new ApiResponse<EffectiveConfigurationResponseDto> { Success = false, StatusCode = 403 }),
            Pending());

        await model.RefreshAsync();

        model.StatusText.Should().Be(EffectiveConfigurationViewModel.DeniedText);
        model.CanRetry.Should().BeFalse();
        model.HasRows.Should().BeFalse();
    }

    [Fact]
    public async Task EndpointFailure_OffersRetryAndClearsStaleRows()
    {
        var calls = 0;
        var model = new EffectiveConfigurationViewModel(
            _ => Task.FromResult(++calls == 1
                ? new ApiResponse<EffectiveConfigurationResponseDto> { Success = true, StatusCode = 200, Data = Response }
                : new ApiResponse<EffectiveConfigurationResponseDto> { Success = false, StatusCode = 503 }),
            Pending());
        await model.RefreshAsync();

        await model.RefreshAsync();

        model.StatusText.Should().Be(EffectiveConfigurationViewModel.UnavailableText);
        model.CanRetry.Should().BeTrue();
        model.Rows.Should().BeEmpty("values the host can no longer confirm are not left on screen");
    }

    [Fact]
    public async Task UnreadablePendingStatus_StillShowsResolvedValues()
    {
        var model = new EffectiveConfigurationViewModel(
            Returns(new ApiResponse<EffectiveConfigurationResponseDto> { Success = true, StatusCode = 200, Data = Response }),
            _ => throw new HttpRequestException("changes unavailable"));

        await model.RefreshAsync();

        model.HasRows.Should().BeTrue();
        model.Rows.Should().OnlyContain(row => !row.IsPending);
    }
}
