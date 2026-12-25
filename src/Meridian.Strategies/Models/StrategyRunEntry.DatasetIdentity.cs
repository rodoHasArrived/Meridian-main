using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Live.Designer;

namespace Meridian.Strategies.Models;

public sealed partial record StrategyRunEntry
{
    /// <summary>
    /// SHA-256 identity of the sealed research working set this run reads its market data from, or
    /// null when it reads the live data root. Part of <see cref="InputHashSha256"/> when present.
    /// </summary>
    /// <remarks>
    /// Until the run completes this is the identity the run was started against. The engine
    /// re-verifies the sealed files before it reads them, so only a completed run attests to them.
    /// It covers market-data partitions only: Security Master and corporate-action inputs are bound
    /// separately by <see cref="Meridian.Backtesting.Sdk.ExecutionRealismDescriptor.SecurityInputsHash"/>.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DatasetIdentity { get; init; }

    /// <summary>Binds a sealed dataset to this run and recomputes its input hash.</summary>
    public StrategyRunEntry WithDatasetIdentity(string datasetIdentity)
    {
        var bound = this with { DatasetIdentity = datasetIdentity };
        return bound with { InputHashSha256 = ComputeBoundInputHash(bound) };
    }

    /// <summary>
    /// The most specific input hash the entry's own bindings call for: v7 for a sealed dataset, v6
    /// for a strategy artifact, v5 for a fund account, otherwise v4 (execution realism). A run
    /// budget is added on top, so a retained run cannot have its budget changed unnoticed.
    /// </summary>
    public static string ComputeBoundInputHash(StrategyRunEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Budget is not { } budget)
            return ComputeUnbudgetedInputHash(entry);

        return Sha256Digest.ComputeUtf8(string.Create(CultureInfo.InvariantCulture,
            $"meridian.strategy-run-budget.v1|{ComputeUnbudgetedInputHash(entry)}|{budget.MaxGrossNotional:G29}|{budget.MaxLoss:G29}|{budget.MaxCumulativeNotional:G29}"));
    }

    private static string ComputeUnbudgetedInputHash(StrategyRunEntry entry)
    {
        if (entry.DatasetIdentity is not null)
            return ComputeDatasetBoundInputHash(entry);
        if (entry.StrategyArtifactId is not null)
            return ComputeArtifactBoundInputHash(entry);
        return entry.FundAccountId.HasValue
            ? ComputeAccountBoundInputHash(entry)
            : ComputeRealismBoundInputHash(entry);
    }

    /// <summary>
    /// Computes the v7 digest, which adds the sealed dataset's identity to every earlier binding.
    /// Runs without a sealed dataset keep their existing v2-v6 digests.
    /// </summary>
    public static string ComputeDatasetBoundInputHash(StrategyRunEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Sha256Digest.IsCanonical(entry.DatasetIdentity))
            throw new ArgumentException("The run references an invalid sealed dataset identity.", nameof(entry));

        var builder = new StringBuilder();
        AppendCanonical(builder, "meridian.strategy-run-input.v7");
        AppendCanonical(builder, entry.StrategyArtifactId is null
            ? ComputeAccountBoundInputHash(entry)
            : ComputeArtifactBoundInputHash(entry));
        AppendCanonical(builder, entry.DatasetIdentity);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    /// <summary>
    /// Whether the input hash fixes the market data a backtest read: a sealed working set, or the
    /// content-hashed snapshot a Strategy Designer replay retains. Null for paper and live runs,
    /// which read a feed. See <see cref="StrategyRunReproducibility"/>.
    /// </summary>
    public string? DescribeReproducibility()
    {
        if (RunType != RunType.Backtest)
            return null;

        var hasDesignerSnapshot = DesignerStrategyVersion.HasRetainedProvenance(this) &&
            Sha256Digest.IsCanonical(ParameterSet?.GetValueOrDefault(DesignerStrategyVersion.DataSnapshotKey));
        return DatasetIdentity is not null || hasDesignerSnapshot
            ? StrategyRunReproducibility.Sealed
            : StrategyRunReproducibility.Mutable;
    }
}
