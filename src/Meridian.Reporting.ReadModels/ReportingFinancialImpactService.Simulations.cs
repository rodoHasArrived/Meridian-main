using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>Only immutable reporting captures and current period status cross the preview boundary.</summary>
public interface IFinancialCorrectionAuthority
{
    ValueTask<FinancialCorrectionAuthorityDto> ReadAsync(
        ReportingOutputManifest manifest, ReportAccessQueryContext access, CancellationToken ct = default);
}

public sealed partial class ReportingFinancialImpactService
{
    public async Task<FinancialCorrectionSimulationDto> SimulateAsync(
        FinancialCorrectionRequestDto proposal, ReportAccessQueryContext access, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var manifest = ReportingIncomeComparisonEngine.Clone(Anchor(proposal.RunId, access));
        var authority = await ReadAuthorityAsync(manifest, access, ct).ConfigureAwait(false);
        var calculation = FinancialCorrectionSimulator.Project(manifest, proposal, authority, ct);
        var population = await FindAsync(Dependencies(proposal), access, ct: ct).ConfigureAwait(false);
        var status = State(manifest, authority, calculation);
        var simulation = new FinancialCorrectionSimulationDto("", FinancialCorrectionSimulator.MethodVersion,
            DateTimeOffset.UtcNow, access.ActorPrincipalId!, proposal, manifest.ResolvedParameters!.PresentationCurrency,
            manifest.OperationalScope!.PeriodId, manifest.CertifiedSnapshot!.SnapshotHash, population.PopulationHash,
            authority, status, calculation);
        var retained = new RetainedFinancialCorrection(simulation.MethodVersion, manifest, simulation);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(retained, ReportingIncomeComparisonJsonContext.Default.RetainedFinancialCorrection);
        var id = await evidence.StoreArtifactAsync(bytes, access, ct).ConfigureAwait(false);
        _ = await evidence.ReadArtifactAsync(id, access, ct).ConfigureAwait(false);
        return simulation with { SimulationId = id };
    }

    public async Task<FinancialCorrectionSimulationDto> GetSimulationAsync(
        string id, ReportAccessQueryContext access, CancellationToken ct = default)
    {
        var content = await evidence.ReadArtifactAsync(id, access, ct).ConfigureAwait(false);
        RetainedFinancialCorrection? record;
        try
        {
            record = JsonSerializer.Deserialize(content, ReportingIncomeComparisonJsonContext.Default.RetainedFinancialCorrection);
        }
        catch (JsonException)
        {
            throw new KeyNotFoundException("The artifact is not a retained correction preview.");
        }
        if (record?.Format != FinancialCorrectionSimulator.MethodVersion || record.Manifest is not { } manifest
            || record.Simulation is not { Proposal: { } proposal, Result: { } result, Authority: { } saved } simulation
            || simulation.MethodVersion != record.Format || simulation.SimulationId != ""
            || simulation.SnapshotHash != manifest.CertifiedSnapshot?.SnapshotHash
            || simulation.PeriodId != manifest.OperationalScope?.PeriodId
            || simulation.Currency != manifest.ResolvedParameters?.PresentationCurrency
            || !Sha256Digest.IsCanonical(simulation.PopulationHash) || manifest.RunId != proposal.RunId)
            throw new KeyNotFoundException("The artifact is not a supported correction preview.");
        ReportingIncomeComparisonService.Authorize(manifest, access);
        var replay = FinancialCorrectionSimulator.Project(manifest, proposal, saved, ct);
        var json = FinancialCorrectionJsonContext.Default.FinancialCorrectionProjectionDto;
        if (!JsonSerializer.SerializeToUtf8Bytes(result, json).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(replay, json))
            || simulation.Status != State(manifest, saved, replay))
            throw new InvalidDataException("The retained correction no longer reproduces from its certified snapshot.");

        var current = Anchor(manifest.RunId, access);
        var state = await ReadAuthorityAsync(current, access, ct).ConfigureAwait(false);
        var dependencies = await FindAsync(Dependencies(proposal), access, ct: ct).ConfigureAwait(false);
        var changed = simulation.SnapshotHash != current.CertifiedSnapshot?.SnapshotHash || saved != state
            || simulation.PopulationHash != dependencies.PopulationHash;
        return simulation with { SimulationId = id, Status = changed ? "Stale" : simulation.Status };
    }

    private ValueTask<FinancialCorrectionAuthorityDto> ReadAuthorityAsync(
        ReportingOutputManifest manifest, ReportAccessQueryContext access, CancellationToken ct)
        => correctionAuthority is null
            ? ValueTask.FromResult(new FinancialCorrectionAuthorityDto(null, null, "Unavailable"))
            : correctionAuthority.ReadAsync(manifest, access, ct);

    private static FinancialDependencyRequestDto Dependencies(FinancialCorrectionRequestDto proposal) =>
        new(proposal.RunId, new("Journal", proposal.JournalEntryId.ToString("D")));

    private static string State(ReportingOutputManifest manifest, FinancialCorrectionAuthorityDto authority,
        FinancialCorrectionProjectionDto projection)
    {
        if (projection.Effects.IsEmpty)
            return "Unmodeled";
        if (authority.CheckpointHash is null || authority.PeriodVersion is null || authority.PeriodStatus == "Unavailable")
            return "Unverified";
        return authority.CheckpointHash == manifest.AuthoritativeSource!.CheckpointHash
            && authority.PeriodVersion == ReportingLedgerPopulationSnapshot.ReadCertified(manifest).PeriodVersion
            ? "Current" : "Stale";
    }
}
