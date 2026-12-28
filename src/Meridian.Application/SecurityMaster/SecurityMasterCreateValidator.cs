using System.Text.RegularExpressions;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Validates a create without writing it (Security Master review Priority 3): every refusal the create
/// itself would raise, then the full record rule set on the projection it would write.
/// </summary>
public interface ISecurityMasterCreateValidator
{
    /// <summary>
    /// The issues a create of <paramref name="request"/> would meet. Any Error or Critical issue means
    /// the create would be refused; Warning and Info issues let it through.
    /// </summary>
    Task<IReadOnlyList<SecurityValidationIssueDto>> ValidateAsync(CreateSecurityRequest request, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed partial class SecurityMasterCreateValidator : ISecurityMasterCreateValidator
{
    /// <summary>The code for a create refusal whose message names no code of its own.</summary>
    public const string UncodedRefusal = "SM_CREATE_REFUSED";

    private readonly SecurityMasterService _service;
    private readonly ISecurityValidationService? _validation;

    public SecurityMasterCreateValidator(SecurityMasterService service, ISecurityValidationService? validation = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _validation = validation;
    }

    public async Task<IReadOnlyList<SecurityValidationIssueDto>> ValidateAsync(CreateSecurityRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dryRun = await _service.DryRunCreateAsync(request, ct).ConfigureAwait(false);
        if (dryRun.Refusal is not null)
        {
            return dryRun.RefusalCode is { } code
                ? [Issue(code, dryRun.Refusal, request.AssetClass, dryRun.RefusedFields)]
                : RefusalIssues(dryRun.Refusal, request.AssetClass);
        }

        if (_validation is null || dryRun.Projection is null)
        {
            return [];
        }

        // The universe is left empty: duplicates against mastered records are the planner's identity
        // match, and a create draft is checked again on publish.
        return _validation.ValidateRecord(dryRun.Projection, [], DateTimeOffset.UtcNow).Issues;
    }

    /// <summary>Splits a refusal message (<c>[code] message; [code] message</c>) into Error issues naming the fields each part mentions.</summary>
    internal static IReadOnlyList<SecurityValidationIssueDto> RefusalIssues(string refusal, string? assetClass = null)
    {
        var matches = CodedPart().Matches(refusal);
        if (matches.Count == 0)
        {
            return [Issue(UncodedRefusal, refusal.Trim(), assetClass)];
        }

        return matches.Select(match => Issue(match.Groups["code"].Value, match.Groups["message"].Value.Trim().TrimEnd(';').Trim(), assetClass)).ToArray();
    }

    /// <summary>Uses the fields a refusal names itself; otherwise finds declared term names in its text.</summary>
    private static SecurityValidationIssueDto Issue(string code, string message, string? assetClass, IReadOnlyList<string>? refusedFields = null)
        => new(SecurityValidationSeverityDto.Error, code, "Create refused", message,
            refusedFields is { Count: > 0 } ? refusedFields : SecurityCreationRefusedException.FieldsNamedIn(message, assetClass),
            "Correct the named value and try again.", []);

    [GeneratedRegex(@"\[(?<code>[^\]\s]+)\]\s*(?<message>[^\[]*)", RegexOptions.CultureInvariant)]
    private static partial Regex CodedPart();
}
