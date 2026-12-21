using FluentAssertions;
using Meridian.Storage;

namespace Meridian.Tests.Storage;

/// <summary>
/// Pins the one rule for schema, table, and column names interpolated into PostgreSQL text.
/// </summary>
public sealed class PostgresIdentifierTests
{
    [Theory]
    [InlineData("meridian")]
    [InlineData("Meridian_Ledger")]
    [InlineData("_private")]
    [InlineData("schema_2026")]
    [InlineData("a")]
    public void IsValid_AcceptsAsciiLettersDigitsAndUnderscores(string value)
    {
        PostgresIdentifier.IsValid(value).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1_starts_with_digit")]
    [InlineData("bad-schema")]
    [InlineData("bad schema")]
    [InlineData("schema.table")]
    [InlineData("schema\"")]
    [InlineData("schema'")]
    [InlineData("schema;drop schema public")]
    [InlineData("schéma")]
    [InlineData("схема")]
    [InlineData("meridian ")]
    [InlineData(" meridian")]
    public void IsValid_RejectsAnythingThatCouldLeaveTheIdentifier(string? value)
    {
        PostgresIdentifier.IsValid(value).Should().BeFalse();
    }

    [Theory]
    [InlineData("meridian\n")]
    [InlineData("meridian\r\n")]
    [InlineData("meridian\t")]
    [InlineData("meridian\0")]
    public void IsValid_RejectsTrailingControlCharacters(string value)
    {
        // A "^...$" regular expression accepts a trailing line break; this rule does not.
        PostgresIdentifier.IsValid(value).Should().BeFalse();
    }

    [Fact]
    public void Require_ReturnsForAValidIdentifier()
    {
        var act = () => PostgresIdentifier.Require("meridian_reporting", "schema");

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("reporting;--")]
    public void Require_ThrowsArgumentExceptionNamingTheParameter(string? value)
    {
        var act = () => PostgresIdentifier.Require(value, "schema");

        act.Should().Throw<ArgumentException>()
            .WithParameterName("schema")
            .WithMessage("*PostgreSQL identifier*is not supported*");
    }
}
