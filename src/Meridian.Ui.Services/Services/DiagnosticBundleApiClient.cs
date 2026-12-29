using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Api;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Services;

/// <summary>
/// Shared desktop client for the diagnostic-bundle workflow: generate a redacted bundle on the
/// host, download the archive, and save it locally. Desktop pages call this instead of reading
/// a host-local path, so the workflow also works when the host is not the desktop machine.
/// </summary>
public sealed class DiagnosticBundleApiClient
{
    private static readonly Lazy<DiagnosticBundleApiClient> _default =
        new(() => new DiagnosticBundleApiClient(ApiClientService.Instance));

    private readonly ApiClientService _apiClient;

    public DiagnosticBundleApiClient(ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
    }

    public static DiagnosticBundleApiClient Default => _default.Value;

    /// <summary>
    /// Default local folder for saved bundles: Documents\Meridian\Diagnostic Bundles.
    /// </summary>
    public static string DefaultSaveDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Meridian",
        "Diagnostic Bundles");

    /// <summary>Asks the host to generate a bundle with the requested contents.</summary>
    public Task<ApiResponse<DiagnosticBundleReceipt>> GenerateAsync(
        DiagnosticBundleRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _apiClient.PostWithResponseAsync<DiagnosticBundleReceipt>(UiApiRoutes.DiagnosticsBundle, request, ct);
    }

    /// <summary>Lists bundles still retained on the host, newest first.</summary>
    public Task<ApiResponse<DiagnosticBundleListing>> ListAsync(CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<DiagnosticBundleListing>(UiApiRoutes.DiagnosticsBundles, ct);

    /// <summary>Downloads a retained bundle archive.</summary>
    public Task<ApiResponse<byte[]>> DownloadAsync(string bundleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleId);
        return _apiClient.GetArtifactAsync(BuildDownloadRoute(bundleId), ct);
    }

    /// <summary>
    /// Generates a bundle, downloads it, and writes it atomically into <paramref name="saveDirectory"/>.
    /// Each stage reports its own failure so the operator knows whether a bundle exists on the host
    /// even when the local save did not complete.
    /// </summary>
    public async Task<DiagnosticBundleExportOutcome> ExportAsync(
        DiagnosticBundleRequest request,
        string saveDirectory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveDirectory);

        var generated = await GenerateAsync(request, ct).ConfigureAwait(false);
        if (!generated.Success || generated.Data is not { Success: true } receipt || string.IsNullOrWhiteSpace(receipt.BundleId))
        {
            return DiagnosticBundleExportOutcome.Failed(
                DiagnosticBundleExportStage.Generate,
                DescribeFailure("The host did not generate a diagnostic bundle", generated.StatusCode, generated.ErrorMessage, generated.IsConnectionError),
                receipt: null);
        }

        var downloaded = await DownloadAsync(receipt.BundleId, ct).ConfigureAwait(false);
        if (!downloaded.Success || downloaded.Data is not { Length: > 0 } bytes)
        {
            return DiagnosticBundleExportOutcome.Failed(
                DiagnosticBundleExportStage.Download,
                DescribeFailure(
                    $"Bundle {receipt.BundleId} was generated on the host but could not be downloaded",
                    downloaded.StatusCode,
                    downloaded.ErrorMessage,
                    downloaded.IsConnectionError),
                receipt);
        }

        var fileName = SafeFileName(receipt);
        var savedPath = Path.Combine(saveDirectory, fileName);
        try
        {
            Directory.CreateDirectory(saveDirectory);
            await AtomicFileWriter.WriteAsync(savedPath, bytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DiagnosticBundleExportOutcome.Failed(
                DiagnosticBundleExportStage.Save,
                $"Bundle {receipt.BundleId} was downloaded but could not be saved to {saveDirectory}: {ex.Message}",
                receipt);
        }

        return DiagnosticBundleExportOutcome.Saved(receipt, savedPath, bytes.LongLength);
    }

    internal static string BuildDownloadRoute(string bundleId)
        => UiApiRoutes.WithParam(UiApiRoutes.DiagnosticsBundleDownload, "bundleId", bundleId);

    private static string SafeFileName(DiagnosticBundleReceipt receipt)
    {
        var candidate = Path.GetFileName(receipt.FileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(candidate) || candidate.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            candidate = $"{receipt.BundleId}.zip";
        }

        return candidate;
    }

    private static string DescribeFailure(string prefix, int statusCode, string? error, bool isConnectionError)
    {
        if (isConnectionError)
            return $"{prefix}: the Meridian host could not be reached ({error ?? "connection failed"}).";

        return statusCode switch
        {
            401 or 403 => $"{prefix}: your session does not have the View Diagnostics permission.",
            404 => $"{prefix}: the bundle is no longer retained on the host.",
            503 => $"{prefix}: the diagnostic bundle service is not available on this host.",
            _ => string.IsNullOrWhiteSpace(error)
                ? $"{prefix} (HTTP {statusCode})."
                : $"{prefix} (HTTP {statusCode}): {error}"
        };
    }
}

/// <summary>Operator-selected bundle contents. Redaction is always applied by the host.</summary>
public sealed record DiagnosticBundleRequest(
    bool IncludeLogs = true,
    bool IncludeConfiguration = true,
    bool IncludeMetrics = true,
    bool IncludeEnvironmentVariables = true,
    int LogDays = 3);

/// <summary>Host receipt for a generated bundle.</summary>
public sealed class DiagnosticBundleReceipt
{
    public bool Success { get; set; }
    public string BundleId { get; set; } = string.Empty;
    public string? FileName { get; set; }
    public long SizeBytes { get; set; }
    public DateTimeOffset? GeneratedAtUtc { get; set; }
    public List<string> FilesIncluded { get; set; } = new();
    public bool RedactionApplied { get; set; }
    public string? DownloadUrl { get; set; }
    public string? Message { get; set; }
}

/// <summary>Bundles still retained on the host.</summary>
public sealed class DiagnosticBundleListing
{
    public List<RetainedDiagnosticBundleSummary> Bundles { get; set; } = new();
}

/// <summary>One retained bundle on the host.</summary>
public sealed class RetainedDiagnosticBundleSummary
{
    public string BundleId { get; set; } = string.Empty;
    public string? FileName { get; set; }
    public long SizeBytes { get; set; }
    public DateTimeOffset GeneratedAtUtc { get; set; }
    public string? DownloadUrl { get; set; }
}

/// <summary>The workflow stage at which a bundle export stopped.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DiagnosticBundleExportStage>))]
public enum DiagnosticBundleExportStage
{
    Generate,
    Download,
    Save,
    Completed
}

/// <summary>Result of generate → download → save, including partial progress.</summary>
public sealed record DiagnosticBundleExportOutcome(
    bool Success,
    DiagnosticBundleExportStage Stage,
    string Message,
    DiagnosticBundleReceipt? Receipt,
    string? SavedPath,
    long SavedBytes)
{
    public static DiagnosticBundleExportOutcome Failed(
        DiagnosticBundleExportStage stage,
        string message,
        DiagnosticBundleReceipt? receipt)
        => new(false, stage, message, receipt, null, 0);

    public static DiagnosticBundleExportOutcome Saved(
        DiagnosticBundleReceipt receipt,
        string savedPath,
        long savedBytes)
        => new(
            true,
            DiagnosticBundleExportStage.Completed,
            $"Saved {receipt.BundleId} ({receipt.FilesIncluded.Count} file(s), {savedBytes:N0} bytes, secrets redacted) to {savedPath}.",
            receipt,
            savedPath,
            savedBytes);

    /// <summary>The files the host packed into the bundle, in the order it recorded them.</summary>
    public IReadOnlyList<string> FilesIncluded => Receipt?.FilesIncluded ?? (IReadOnlyList<string>)Array.Empty<string>();
}
