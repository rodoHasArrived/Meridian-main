using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Models;

/// <summary>One training/test pair of retained backtests that a walk-forward report was derived from.</summary>
public sealed record RetainedWalkForwardWindow(
    string TrainingRunId,
    string TrainingInputHashSha256,
    DateOnly TrainFrom,
    DateOnly TrainTo,
    double TrainSharpeRatio,
    string TestRunId,
    string TestInputHashSha256,
    DateOnly TestFrom,
    DateOnly TestTo,
    double TestSharpeRatio);

/// <summary>
/// A walk-forward report the server derived from retained backtests of one strategy artifact. It is
/// bound to the run it supports by run id, artifact id and input hash, and its id is the digest of
/// its own content, so a report edited in storage no longer resolves.
/// </summary>
public sealed record RetainedWalkForwardReport(
    string ReportId,
    string RunId,
    string StrategyArtifactId,
    string InputHashSha256,
    string? TenantId,
    string? CompanyId,
    IReadOnlyList<RetainedWalkForwardWindow> Windows,
    double OutOfSampleSharpeRatio,
    decimal OutOfSampleMaxDrawdownPercent,
    double DegradationRatio,
    int OutOfSampleDays,
    IReadOnlyList<string> Disclosures,
    string RecordedBy,
    DateTimeOffset RecordedAt)
{
    public const string IdPrefix = "wf1-";

    /// <summary>Returns this report carrying the id its content determines.</summary>
    public RetainedWalkForwardReport Seal() => this with { ReportId = ComputeId() };

    /// <summary>True when the id still matches the content.</summary>
    public bool IsIntact() => string.Equals(ReportId, ComputeId(), StringComparison.Ordinal);

    /// <summary>The evidence figures the promotion policy judges.</summary>
    public StrategyRunWalkForwardEvidence ToEvidence() => new(
        OutOfSampleSharpeRatio,
        OutOfSampleMaxDrawdownPercent,
        DegradationRatio,
        Windows.Count,
        RecordedAt,
        SourceReference: ReportId)
    {
        ReportId = ReportId
    };

    private string ComputeId() => IdPrefix + Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(
        this with { ReportId = string.Empty }, WalkForwardReportJsonContext.Default.RetainedWalkForwardReport));
}
