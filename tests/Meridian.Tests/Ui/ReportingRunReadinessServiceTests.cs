using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class ReportingRunReadinessServiceTests
{
    [Fact]
    public async Task AssessAsync_DraftIgnoresFinalOnlyBlockerButPreservesFinalCapabilityFlag()
    {
        var service = new ReportingRunReadinessService(
            new DefaultReportingTemplateCatalog(),
            dependencyEvaluator: new FinalOnlyBlockingEvaluator(),
            utcNow: () => new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero));
        var parameters = new ReportingRunParametersDto(
            new ReportingRunScopeDto("fund-a"),
            "2026-06",
            new DateOnly(2026, 6, 30),
            new ReportingLedgerBookSelectionDto(Guid.Parse("11111111-1111-1111-1111-111111111111")),
            ReportingAccountingBasisDto.Gaap,
            "USD",
            ReportingConsolidationLevelDto.Fund,
            ReportingOutputFormatDto.Pdf,
            ReportingFinalityDto.Draft,
            IncludeSupportingSchedules: true,
            IncludeEvidenceAppendix: false);

        var result = await service.AssessAsync(new ReportingRunRequestDto(
            "investor-monthly-statement",
            AsOfDate: parameters.AsOfDate,
            Parameters: parameters));

        result.Status.Should().Be(ReportingRunReadinessStatusDto.Ready);
        result.CanGenerateDraft.Should().BeTrue();
        result.CanGenerateFinal.Should().BeFalse();
        result.BlockingReasons.Should().BeEmpty();
        result.Checks.Single(check => check.CheckId == "final-only").Status
            .Should().Be(ReportingRunReadinessStatusDto.Blocked);
    }

    [Theory]
    [InlineData(false, ReportingRunReadinessStatusDto.Ready)]
    [InlineData(true, ReportingRunReadinessStatusDto.Unavailable)]
    public async Task AssessAsync_JournalCheckDistinguishesScopedEmptyFromFailedRead(
        bool failed,
        ReportingRunReadinessStatusDto expected)
    {
        var bookId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var parameters = new ReportingRunParametersDto(
            new ReportingRunScopeDto("fund-a"),
            "2026-06",
            new DateOnly(2026, 6, 30),
            new ReportingLedgerBookSelectionDto(bookId),
            ReportingAccountingBasisDto.Gaap,
            "USD",
            ReportingConsolidationLevelDto.Fund,
            ReportingOutputFormatDto.Pdf,
            ReportingFinalityDto.Final,
            IncludeSupportingSchedules: true,
            IncludeEvidenceAppendix: true);
        var journals = Substitute.For<IManualJournalEntryWorkbenchService>();
        var empty = new ManualJournalEntryWorkbenchDto(
            "fund-a", bookId, new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero), [], [], [], []);
        journals.GetWorkbenchAsync("fund-a", bookId, Arg.Any<CancellationToken>(), "tenant-a", "company-a")
            .Returns(failed
                ? Task.FromException<ManualJournalEntryWorkbenchDto>(new TimeoutException())
                : Task.FromResult(empty));
        using var services = new ServiceCollection().AddSingleton(journals).BuildServiceProvider();
        var service = new ReportingRunReadinessService(
            new DefaultReportingTemplateCatalog(),
            dependencyEvaluator: new ReportingRunReadinessDependencyEvaluator(services));

        var result = await service.AssessAsync(
            new ReportingRunRequestDto("investor-monthly-statement", Parameters: parameters),
            new ReportAccessQueryContext(
                ActorPrincipalId: "reporter",
                TenantId: "tenant-a",
                CompanyId: "company-a",
                RequireBoundScope: true));

        await journals.Received(1).GetWorkbenchAsync(
            "fund-a", bookId, Arg.Any<CancellationToken>(), "tenant-a", "company-a");
        var check = result.Checks.Single(item => item.CheckId == "manual-journals");
        check.Status.Should().Be(expected);
        if (failed)
        {
            check.BlocksDraft.Should().BeTrue();
            check.BlocksFinal.Should().BeTrue();
            result.BlockingReasons.Should().Contain(check.Summary);
        }
    }

    [Fact]
    public async Task AssessAsync_UnknownTemplateCannotFallBackToAnAvailableTemplate()
    {
        var service = new ReportingRunReadinessService(new DefaultReportingTemplateCatalog());

        Func<Task> assess = () => service.AssessAsync(new ReportingRunRequestDto("removed-template"));

        await assess.Should().ThrowAsync<KeyNotFoundException>().WithMessage("*removed-template*");
    }

    [Fact]
    public async Task AssessAsync_MalformedFinalityEnumFailsPreflightForDraftAndFinalCapabilities()
    {
        var service = new ReportingRunReadinessService(
            new DefaultReportingTemplateCatalog(),
            dependencyEvaluator: new FinalOnlyBlockingEvaluator());
        var parameters = new ReportingRunParametersDto(
            new ReportingRunScopeDto("fund-a"),
            "2026-06",
            new DateOnly(2026, 6, 30),
            new ReportingLedgerBookSelectionDto(Guid.Parse("11111111-1111-1111-1111-111111111111")),
            ReportingAccountingBasisDto.Gaap,
            "USD",
            ReportingConsolidationLevelDto.Fund,
            ReportingOutputFormatDto.Pdf,
            (ReportingFinalityDto)999,
            IncludeSupportingSchedules: true,
            IncludeEvidenceAppendix: true);

        var result = await service.AssessAsync(new ReportingRunRequestDto(
            "investor-monthly-statement",
            AsOfDate: parameters.AsOfDate,
            Parameters: parameters));

        result.Status.Should().Be(ReportingRunReadinessStatusDto.Blocked);
        result.CanGenerateDraft.Should().BeFalse();
        result.CanGenerateFinal.Should().BeFalse();
        result.Checks.Single(check => check.CheckId == "parameter-enums").Summary
            .Should().Contain(nameof(ReportingRunParametersDto.Finality));
    }

    private sealed class FinalOnlyBlockingEvaluator : IReportingRunReadinessDependencyEvaluator
    {
        public Task<IReadOnlyList<ReportingRunReadinessCheckDto>> EvaluateAsync(
            ReportingRunRequestDto request,
            ReportingTemplateMetadata template,
            ReportingRunParametersDto parameters,
            ReportAccessQueryContext? accessContext,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ReportingRunReadinessCheckDto>>(
            [
                new ReportingRunReadinessCheckDto(
                    "final-only",
                    "Final-only gate",
                    ReportingRunReadinessStatusDto.Blocked,
                    "Final output is awaiting close evidence.",
                    1,
                    BlocksDraft: false,
                    BlocksFinal: true)
            ]);
    }
}
