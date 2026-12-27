using FluentAssertions;
using Meridian.Ui.Services;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Tests for the quick-check, self-test, error-code and configuration models that
/// <see cref="AdminMaintenanceServiceBase"/> returns to the desktop admin page.
/// </summary>
public sealed class AdminMaintenanceModelsTests
{
    [Fact]
    public void QuickCheckResult_ShouldHaveDefaults()
    {
        var result = new QuickCheckResult();
        result.Success.Should().BeFalse();
        result.Error.Should().BeNull();
        result.Overall.Should().BeEmpty();
        result.Checks.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void SelfTestOptions_ShouldHaveDefaults()
    {
        var opts = new SelfTestOptions();
        opts.TestStorage.Should().BeTrue();
        opts.TestProviders.Should().BeTrue();
        opts.TestConfiguration.Should().BeTrue();
        opts.TestNetwork.Should().BeTrue();
    }

    [Fact]
    public void SelfTestResult_ShouldHaveDefaults()
    {
        var result = new SelfTestResult();
        result.Success.Should().BeFalse();
        result.Tests.Should().NotBeNull().And.BeEmpty();
        result.PassedCount.Should().Be(0);
        result.FailedCount.Should().Be(0);
        result.SkippedCount.Should().Be(0);
    }

    [Fact]
    public void ErrorCodeInfo_ShouldStoreValues()
    {
        var info = new ErrorCodeInfo
        {
            Code = "ERR-001",
            Category = "Connection",
            Description = "Connection refused",
            Resolution = "Check the service URL",
            Severity = "Error"
        };

        info.Code.Should().Be("ERR-001");
        info.Category.Should().Be("Connection");
        info.Description.Should().Be("Connection refused");
        info.Resolution.Should().Be("Check the service URL");
        info.Severity.Should().Be("Error");
    }

    [Fact]
    public void QuickCheckItem_ShouldHaveDefaults()
    {
        var item = new QuickCheckItem();
        item.Name.Should().BeEmpty();
        item.Status.Should().BeEmpty();
        item.Details.Should().BeNull();
    }

    [Fact]
    public void SelfTestItem_ShouldHaveDefaults()
    {
        var item = new SelfTestItem();
        item.Name.Should().BeEmpty();
        item.Category.Should().BeEmpty();
        item.Status.Should().BeEmpty();
        item.Message.Should().BeNull();
        item.DurationMs.Should().Be(0);
    }

    [Fact]
    public void ShowConfigResult_ShouldHaveDefaults()
    {
        var result = new ShowConfigResult();
        result.Success.Should().BeFalse();
        result.Error.Should().BeNull();
        result.Sections.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void ConfigSection_ShouldContainItems()
    {
        var section = new ConfigSection
        {
            Name = "DataSource",
            Items = new List<ConfigItem>
            {
                new() { Key = "ActiveProvider", Value = "Alpaca", Source = "config file", IsSensitive = false },
                new() { Key = "ApiKey", Value = "****", Source = "env var", IsSensitive = true }
            }
        };

        section.Name.Should().Be("DataSource");
        section.Items.Should().HaveCount(2);
        section.Items[1].IsSensitive.Should().BeTrue();
    }
}
