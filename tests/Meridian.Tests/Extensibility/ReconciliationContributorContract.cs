using FluentAssertions;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Extensibility;

/// <summary>Contract for a contributor that adds checks without claiming a built-in ID.</summary>
internal static class ReconciliationContributorContract
{
    public static void Verify(IReconciliationCheckContributor extension, ReconciliationNormalizedInputs inputs,
        string checkId, ReconciliationCheckScope scope)
    {
        var builtIns = ReconciliationProjectionService.BuiltIns;
        var original = new ReconciliationProjectionService().Project(inputs);
        var combined = new ReconciliationProjectionService([.. builtIns, extension]);
        var reversed = new ReconciliationProjectionService([extension, .. builtIns.Reverse()]);
        var projected = combined.Project(inputs);
        reversed.Project(inputs).Should().BeEquivalentTo(projected, options => options.WithStrictOrdering());
        projected.Should().ContainSingle(check => check.Input.CheckId == checkId)
            .Which.Metadata.Scope.Should().Be(scope);
        var mandatory = original.Select(check => check.Input.CheckId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        projected.Where(check => mandatory.Contains(check.Input.CheckId))
            .Should().BeEquivalentTo(original, options => options.WithStrictOrdering());
        var duplicate = () => new ReconciliationProjectionService([.. builtIns, extension, extension]);
        duplicate.Should().Throw<InvalidOperationException>().WithMessage($"*{extension.ContributorId}*");
        var missing = () => new ReconciliationProjectionService([extension, .. builtIns.Skip(1)]);
        missing.Should().Throw<InvalidOperationException>().WithMessage($"*{builtIns[0].ContributorId}*");
    }
}
