namespace Meridian.Reporting;

/// <summary>
/// Physical file metadata shared by the reporting declaration and report-pack downloads.
/// Only ReportingArtifactDeclaration decides which files a certified run may produce.
/// </summary>
public sealed class ReportingDocumentFormat
{
    private ReportingDocumentFormat(string extension, string contentType)
    {
        Extension = extension;
        ContentType = contentType;
    }

    public string Extension { get; }
    public string ContentType { get; }

    public static ReportingDocumentFormat Pdf { get; } = new("pdf", "application/pdf");
    public static ReportingDocumentFormat Workbook { get; } =
        new("xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
    public static ReportingDocumentFormat Csv { get; } = new("csv", "text/csv");
    public static ReportingDocumentFormat Html { get; } = new("html", "text/html");
    public static ReportingDocumentFormat Json { get; } = new("json", "application/json");
    public static ReportingDocumentFormat EvidenceVault { get; } =
        new("evidence-vault.json", "application/vnd.meridian.reporting-evidence+json");
}
