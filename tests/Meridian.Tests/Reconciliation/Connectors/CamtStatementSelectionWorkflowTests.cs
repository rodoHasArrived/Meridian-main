using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed class CamtStatementSelectionWorkflowTests
{
    [Fact]
    public async Task TwoMonthBankDelivery_ReconcilesSelectedClosingsAndKeepsFebruaryDiscrepancyOpenAfterRestart()
    {
        var root = StatementConnectorTestData.CreateTempRoot("camt-period-close");
        const string fixture = "camt053-two-periods.xml";
        var delivery = new StatementSourceDocument(fixture, StatementConnectorTestData.ReadFixture(fixture), ExternalAccountId: "BANK-EUR");
        try
        {
            StatementImportCommitRequest februaryRequest;
            string februaryRunId;
            using (var firstSession = OpenSession(root))
            {
                var service = firstSession.GetRequiredService<StatementImportService>();
                var preview = await service.PreviewAsync(delivery, "camt053");
                preview.RecordCount.Should().Be(0);
                preview.StatementChoices.Select(choice => choice.StatementId).Should().Equal("January", "February");

                var january = preview.StatementChoices.Single(choice => choice.StatementId == "January");
                var february = preview.StatementChoices.Single(choice => choice.StatementId == "February");
                var januaryRequest = new StatementImportCommitRequest(
                    delivery with { StatementSelector = january.Selector }, "camt053", "custodian", "Synthetic Bank",
                    "FUND", "BANK-EUR", new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), null, "test");
                februaryRequest = januaryRequest with
                {
                    Document = delivery with { StatementSelector = february.Selector },
                    PeriodStart = new DateOnly(2026, 2, 1),
                    PeriodEnd = new DateOnly(2026, 2, 28)
                };

                var jan = await service.CommitAsync(januaryRequest);
                var feb = await service.CommitAsync(februaryRequest);
                jan.RecordCount.Should().Be(2);
                feb.RecordCount.Should().Be(2);
                feb.RunId.Should().NotBe(jan.RunId);
                februaryRunId = feb.RunId;
                (await File.ReadAllBytesAsync(Path.Combine(root, feb.RetainedSourcePath))).Should().Equal(delivery.Content.ToArray());
                var artifacts = await firstSession.GetRequiredService<StatementCanonicalEvidenceReader>().ListAsync();
                artifacts.Should().HaveCount(2);
                var janRows = artifacts.Single(item => item.Artifact.SelectedStatement == january).Artifact.Records;
                janRows.Single(row => row.Kind == StatementRecordKind.CashBalance).CashAmount.Should().Be(1125m);
                janRows.Single(row => row.Kind == StatementRecordKind.Transaction).CashAmount.Should().Be(125m);
                var febRows = artifacts.Single(item => item.Artifact.SelectedStatement == february).Artifact.Records;
                febRows.Single(row => row.Kind == StatementRecordKind.CashBalance).CashAmount.Should().Be(1085m);
                febRows.Single(row => row.Kind == StatementRecordKind.Transaction).CashAmount.Should().Be(-40m);
                febRows.Should().OnlyContain(row => row.Currency == "EUR" && row.Account == "BANK-EUR");
                var januaryRun = await firstSession.GetRequiredService<IStatementRunWorkflowService>().GetAsync(jan.RunId);
                januaryRun!.Breaks.Should().NotContain(item => item.BreakCode.StartsWith("CASH", StringComparison.Ordinal));
            }

            using var secondSession = OpenSession(root);
            var retry = await secondSession.GetRequiredService<StatementImportService>().CommitAsync(februaryRequest);
            retry.Duplicate.Should().BeTrue();
            retry.RunId.Should().Be(februaryRunId);
            var workflow = secondSession.GetRequiredService<IStatementRunWorkflowService>();
            (await workflow.ListImportsAsync()).Should().HaveCount(2);
            var retained = await workflow.GetAsync(februaryRunId);
            var cashDifference = retained!.Breaks.Single(item => item.BreakCode == "CASH_CANDIDATE");
            cashDifference.Delta.Should().Be(5m);
            cashDifference.Status.Should().Be("Open");
            cashDifference.ToleranceBreached.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ServiceProvider OpenSession(string root)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IInternalReconciliationPopulationProvider>(new MonthEndCashBook());
        // The matcher reports in USD. Synthetic parity makes its USD variance numerically
        // equal to the independently known EUR 5 difference without an implicit FX assumption.
        services.AddSingleton<IReconciliationFxRateProvider>(new TableReconciliationFxRateProvider(
            [new ReconciliationFxQuote("EUR", "USD", 1m, new DateOnly(2026, 1, 1))]));
        services.AddStatementReconciliationServices(root);
        return services.BuildServiceProvider();
    }

    private sealed class MonthEndCashBook : IInternalReconciliationPopulationProvider
    {
        public Task<InternalReconciliationPopulations> GetPopulationsAsync(
            InternalReconciliationPopulationContext context, CancellationToken ct = default)
        {
            var date = context.StatementPeriodEnd;
            var balance = date == new DateOnly(2026, 1, 31) ? 1125m : 1080m;
            return Task.FromResult(new InternalReconciliationPopulations(
                [], [new InternalCashBalance("book-cash", "BANK-EUR", "EUR", balance, "book:cash", date)], []));
        }
    }
}
