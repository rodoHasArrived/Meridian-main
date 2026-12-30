using Meridian.Contracts.PrivateCapital;

namespace Meridian.PortfolioRecords.PrivateCapital;

/// <summary>Accepts ordinary documents only, and only when the bytes look like the kind the name claims.</summary>
internal static class PrivateAssetDocumentFile
{
    private static readonly Dictionary<string, (string ContentType, byte[] Signature)> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = ("application/pdf", "%PDF-"u8.ToArray()),
        [".png"] = ("image/png", [0x89, 0x50, 0x4E, 0x47]),
        [".jpg"] = ("image/jpeg", [0xFF, 0xD8, 0xFF]),
        [".jpeg"] = ("image/jpeg", [0xFF, 0xD8, 0xFF]),
        [".docx"] = ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", "PK"u8.ToArray()),
        [".xlsx"] = ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "PK"u8.ToArray()),
        [".txt"] = ("text/plain", []),
        [".csv"] = ("text/csv", [])
    };

    public static (byte[] Content, string ContentType) Read(string? fileName, string? base64)
    {
        // Checked first: this is the rule the whole record rests on.
        if (string.IsNullOrWhiteSpace(base64) || string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("A valuation needs its document. Attach the statement, appraisal or calculation behind the value.");
        if (!Kinds.TryGetValue(Path.GetExtension(SafeName(fileName)), out var kind))
            throw new ArgumentException("Attach a PDF, PNG, JPEG, Word (.docx), Excel (.xlsx), text or CSV file.");
        if (base64.Length > (PrivateAssetValuationPolicy.MaxDocumentBytes / 3 + 1) * 4)
            throw TooLarge();
        byte[] content;
        try
        { content = Convert.FromBase64String(base64); }
        catch (FormatException) { throw new ArgumentException("The attached document could not be read. Choose the file again."); }
        if (content.Length == 0)
            throw new ArgumentException("The attached document is empty.");
        if (content.Length > PrivateAssetValuationPolicy.MaxDocumentBytes)
            throw TooLarge();
        if (!content.AsSpan().StartsWith(kind.Signature))
            throw new ArgumentException("The attached document's content does not match its file type.");
        return (content, kind.ContentType);
    }

    /// <summary>The last path segment without control characters; it is shown and offered as a download name.</summary>
    public static string SafeName(string? fileName)
    {
        var name = new string((fileName ?? "").Where(static character => !char.IsControl(character)).ToArray());
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        return PrivateCapitalRecordService.RequiredText(name, "Document name", 200);
    }

    private static ArgumentException TooLarge()
        => new($"The attached document is larger than {PrivateAssetValuationPolicy.MaxDocumentBytes / (1024 * 1024)} MB.");
}
