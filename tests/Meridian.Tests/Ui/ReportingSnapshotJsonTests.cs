using System.Text.Json;
using FluentAssertions;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Pins the JSON shape checks that the file-backed reporting run and schedule stores share when
/// reading snapshots and migrating unversioned v1 snapshots.
/// </summary>
public sealed class ReportingSnapshotJsonTests
{
    [Fact]
    public void EnsureNoDuplicateProperties_AcceptsDistinctNamesAtEveryDepth()
    {
        using var document = JsonDocument.Parse("""{"runs":[{"id":"a","rows":[{"x":1}]},{"id":"b"}],"schemaVersion":2}""");

        var act = () => ReportingSnapshotJson.EnsureNoDuplicateProperties(document.RootElement, "reporting run snapshot");

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("""{"runId":"a","RunId":"b"}""", "RunId")]
    [InlineData("""{"runs":[{"id":"a","rows":[{"x":1,"X":2}]}]}""", "X")]
    public void EnsureNoDuplicateProperties_RefusesANameRepeatedWithoutRegardToCase(string json, string duplicate)
    {
        using var document = JsonDocument.Parse(json);

        var act = () => ReportingSnapshotJson.EnsureNoDuplicateProperties(document.RootElement, "legacy reporting run");

        act.Should().Throw<InvalidDataException>()
            .WithMessage($"legacy reporting run contains duplicate JSON property '{duplicate}'.");
    }

    [Theory]
    [InlineData("""{"runs":[]}""", "runs")]
    [InlineData("""{"Schedules":[]}""", "schedules")]
    public void EnsureLegacyRootShape_AcceptsARootWhoseOnlyPropertyIsTheCollection(string json, string collection)
    {
        using var document = JsonDocument.Parse(json);

        var act = () => ReportingSnapshotJson.EnsureLegacyRootShape(document.RootElement, collection, "reporting snapshot");

        act.Should().NotThrow();
    }

    [Fact]
    public void EnsureLegacyRootShape_RefusesARootThatIsNotAnObject()
    {
        using var document = JsonDocument.Parse("[]");

        var act = () => ReportingSnapshotJson.EnsureLegacyRootShape(document.RootElement, "runs", "reporting run snapshot");

        act.Should().Throw<InvalidDataException>().WithMessage("Legacy reporting run snapshot root is not an object.");
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"schedules":[]}""")]
    [InlineData("""{"runs":[],"extra":1}""")]
    public void EnsureLegacyRootShape_RefusesAnyOtherRootShape(string json)
    {
        using var document = JsonDocument.Parse(json);

        var act = () => ReportingSnapshotJson.EnsureLegacyRootShape(document.RootElement, "runs", "reporting run snapshot");

        act.Should().Throw<InvalidDataException>()
            .WithMessage("Unversioned reporting run snapshot does not match the committed v1 root shape.");
    }

    [Fact]
    public void TryGetPropertyIgnoreCase_ReturnsTheFirstMatchIgnoringCase()
    {
        using var document = JsonDocument.Parse("""{"SchemaVersion":2,"runs":[]}""");

        ReportingSnapshotJson.TryGetPropertyIgnoreCase(document.RootElement, "schemaVersion", out var value).Should().BeTrue();
        value.GetInt32().Should().Be(2);
        ReportingSnapshotJson.TryGetPropertyIgnoreCase(document.RootElement, "schedules", out _).Should().BeFalse();
    }
}
