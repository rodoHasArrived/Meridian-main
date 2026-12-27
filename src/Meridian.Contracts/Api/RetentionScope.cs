namespace Meridian.Contracts.Api;

/// <summary>One reviewed physical representation under the host's configured storage root.</summary>
public sealed record RetentionScopeFile(string RelativePath, long SizeBytes, string Sha256, string Symbol, string DataType);

/// <summary>The client root is a constraint. Only the configured host root can supply paths.</summary>
public sealed record RetentionScopeRequest(
    string RootPath, IReadOnlyList<RetentionScopeFile> Files, string? PreviewToken = null);

public sealed record RetentionScopeOutcome(string RelativePath, string Outcome, string? Reason);

/// <summary>Only an entirely eligible preview returns a time-limited token. Execution always rechecks it.</summary>
public sealed record RetentionScopeResponse(
    string? PreviewToken, string? ReceiptId, IReadOnlyList<RetentionScopeOutcome> Files, string? Warning = null);
