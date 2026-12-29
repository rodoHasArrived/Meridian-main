using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Platform.Results;
using Xunit;

namespace Meridian.Tests.Application.Commands;

/// <summary>
/// --recommend-providers was advertised but had no handler, so the host ignored it and continued
/// into normal startup. It now stops with guidance toward the commands that exist.
/// </summary>
public sealed class RecommendProvidersCommandTests
{
    [Fact]
    public void CanHandle_RecommendProvidersFlag_ReturnsTrue()
    {
        new RecommendProvidersCommand().CanHandle(new[] { "--RECOMMEND-PROVIDERS" }).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_StopsWithNotSupported()
    {
        var result = await new RecommendProvidersCommand().ExecuteAsync(new[] { "--recommend-providers" });

        result.ExitCode.Should().NotBe(0);
        result.Error.Should().Be(ErrorCode.NotSupported);
    }

    [Fact]
    public void Guidance_NamesCommandsThatTheHelpTextDocuments()
    {
        RecommendProvidersCommand.Guidance.Should().Contain("--detect-providers").And.Contain("--provider-capabilities");
    }
}
