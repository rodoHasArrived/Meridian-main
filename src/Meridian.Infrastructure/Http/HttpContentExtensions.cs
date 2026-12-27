using Meridian.Core.Diagnostics;

namespace Meridian.Infrastructure.Http;

internal static class HttpContentExtensions
{
    /// <summary>Redact the full response before truncating, logging or publishing a rejection.</summary>
    internal static async Task<string> ReadRedactedErrorAsync(this HttpContent content, CancellationToken ct) =>
        RuntimeDiagnosticRedactor.SanitizeText(await content.ReadAsStringAsync(ct).ConfigureAwait(false));
}
