using System.Collections.Generic;

namespace Meridian.Contracts.Export;

/// <summary>
/// What is known about one provider's rights for the data an export would carry out of Meridian.
/// </summary>
/// <param name="SourceId">Provider or provider-instance identity recorded on the retained records.</param>
/// <param name="Outcome">
/// <c>entitled</c> (the declaration includes the intended use), <c>assumed-internal</c> (nothing is
/// declared and the use is internal), <c>not-entitled</c> (the declaration excludes the use),
/// <c>rights-not-established</c> (nothing is declared and the use is not internal) or
/// <c>unattributed</c> (records carry no provider identity).
/// </param>
/// <param name="PermittedUses">Declared uses; null when nothing is declared for the source.</param>
/// <param name="DeclarationBasis">
/// <c>source-declaration</c> (<c>Backfill.SourceDeclarations</c>), <c>declarative-connector</c>
/// (the instance's <c>permittedUses</c>), <c>undeclared</c> or <c>unattributed</c>. Every declaration is
/// operator-entered; Meridian does not verify it against the provider agreement.
/// </param>
/// <param name="FileCount">Retained files that contain records from the source.</param>
/// <param name="Blocking">Whether this source prevents the export for the intended use.</param>
/// <param name="Detail">Explanation safe to show an operator.</param>
public sealed record ExportSourceUsageRights(
    string SourceId,
    string Outcome,
    IReadOnlyList<string>? PermittedUses,
    string DeclarationBasis,
    int FileCount,
    bool Blocking,
    string Detail);

/// <summary>
/// Whether retained market data may leave Meridian for an intended use, judged per contributing source
/// before any output is written.
/// </summary>
/// <param name="IntendedUse"><c>research</c>, <c>backtest</c>, <c>display</c>, <c>redistribution</c> or <c>valuation</c>.</param>
/// <param name="Status">
/// <c>permitted</c> (every source is declared for the use), <c>permitted-with-assumptions</c> (internal use
/// relies on the internal-use default or on unattributed records) or <c>review-required</c> (at least one
/// source blocks; nothing is written).
/// </param>
/// <param name="IsPermitted">Whether the export may proceed.</param>
/// <param name="Sources">Every contributing source, blocking ones first.</param>
/// <param name="Summary">One-line outcome safe to show an operator.</param>
/// <param name="Remediation">How to resolve a blocked export; null when permitted.</param>
/// <param name="Basis">How the assessment was made and what it does not establish.</param>
public sealed record ExportUsageRightsAssessment(
    string IntendedUse,
    string Status,
    bool IsPermitted,
    IReadOnlyList<ExportSourceUsageRights> Sources,
    string Summary,
    string? Remediation,
    string Basis);
