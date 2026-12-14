using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The owner's 2026-11-29 decisions on rate sign and principal protection. Negative Deposit, Repo and
/// CashSweep rates are legal and raise only a Warning. A StructuredNote principal protection above 1
/// (100%) is legal and raises only a Warning; a negative one is still an Error.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RateSignAndProtectionPolicyTests
{
    private static readonly AssetClassValidatorRegistry Registry = AssetClassValidatorRegistry.CreateDefault();
    private static readonly DateTimeOffset EvaluatedAt = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("Deposit", "interestRate", "SM_DEPOSIT_INTEREST_RATE_NEGATIVE")]
    [InlineData("Repo", "repoRate", "SM_REPO_RATE_NEGATIVE")]
    [InlineData("CashSweep", "yieldRate", "SM_CASH_SWEEP_YIELD_RATE_NEGATIVE")]
    public void NegativeRate_IsAWarningNotAnError(string assetClass, string field, string code)
    {
        var issues = RateIssues(assetClass, field, -0.0025m);

        var issue = issues.Should().ContainSingle().Subject;
        issue.Code.Should().Be(code);
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Warning);
        issue.AffectedFields.Should().ContainSingle().Which.Should().Be($"assetSpecificTerms.{field}");
    }

    [Theory]
    [InlineData("Deposit", "interestRate")]
    [InlineData("Repo", "repoRate")]
    [InlineData("CashSweep", "yieldRate")]
    public void ZeroOrPositiveRate_RaisesNoSignIssue(string assetClass, string field)
    {
        RateIssues(assetClass, field, 0m).Should().BeEmpty();
        RateIssues(assetClass, field, 0.0425m).Should().BeEmpty();
    }

    [Fact]
    public void ProtectionAboveFull_IsAWarningNotAnError()
    {
        var issue = ProtectionIssues(1.05m).Should().ContainSingle().Subject;

        issue.Code.Should().Be("SM_STRUCTURED_NOTE_PROTECTION_ABOVE_FULL");
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Warning);
    }

    [Fact]
    public void NegativeProtection_IsStillAnError()
    {
        var issue = ProtectionIssues(-0.1m).Should().ContainSingle().Subject;

        issue.Code.Should().Be("SM_STRUCTURED_NOTE_PROTECTION_INVALID");
        issue.Severity.Should().Be(SecurityValidationSeverityDto.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.9)]
    [InlineData(1)]
    public void ProtectionWithinFull_RaisesNoIssue(double protection)
        => ProtectionIssues((decimal)protection).Should().BeEmpty();

    private static IReadOnlyList<SecurityValidationIssueDto> RateIssues(string assetClass, string field, decimal rate)
        => Issues(assetClass, new Dictionary<string, object?> { [field] = rate })
            .Where(issue => issue.AffectedFields.Contains($"assetSpecificTerms.{field}", StringComparer.OrdinalIgnoreCase))
            .ToArray();

    private static IReadOnlyList<SecurityValidationIssueDto> ProtectionIssues(decimal protection)
        => Issues("StructuredNote", new Dictionary<string, object?> { ["principalProtectionPct"] = protection })
            .Where(static issue => issue.AffectedFields.Contains("assetSpecificTerms.principalProtectionPct", StringComparer.OrdinalIgnoreCase))
            .ToArray();

    private static IReadOnlyList<SecurityValidationIssueDto> Issues(string assetClass, Dictionary<string, object?> terms)
    {
        Registry.TryGetValidator(assetClass, out var validator).Should().BeTrue();
        return validator.Validate(new SecurityValidationContext(Record(assetClass, JsonSerializer.SerializeToElement(terms)), EvaluatedAt));
    }

    private static SecurityProjectionRecord Record(string assetClass, JsonElement terms)
        => new(
            Guid.NewGuid(),
            assetClass,
            SecurityStatusDto.Active,
            "Test security",
            "USD",
            "Internal",
            "TEST",
            JsonSerializer.SerializeToElement(new { }),
            terms,
            JsonSerializer.SerializeToElement(new { }),
            1,
            EvaluatedAt.AddYears(-1),
            null,
            [],
            []);
}
