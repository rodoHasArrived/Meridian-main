namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// A private bridge into the existing retained-evidence workflow. A worker can reserve a record
/// name and inspect the actual native replay, but cannot supply a result to the evidence writer.
/// </summary>
internal sealed class ResearchCapture(string recordId, ResearchExperiment experiment)
{
    public string RecordId { get; } = recordId;
    public StrategyBuilderBacktestResponse? Response { get; private set; }

    public void Verify(StrategyBuilderEvidenceRecord record) => ResearchProjectService.VerifyEvidence(experiment, record);

    public void Observe(StrategyBuilderBacktestResponse response)
    {
        if (response.Summary is not null && experiment.Dataset.DatasetIdentity is { } expected
            && response.WorkingSet?.DatasetIdentity != expected)
            throw new ResearchException(ResearchErrorCode.IntegrityFailure, "The engine did not read the selected dataset.");
        Response = response;
    }
}
