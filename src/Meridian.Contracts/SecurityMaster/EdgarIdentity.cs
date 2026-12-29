namespace Meridian.Contracts.SecurityMaster;

/// <summary>Canonical SEC identities. Never repair embedded characters, truncate digits or infer an issuer from an accession prefix.</summary>
public static class EdgarIdentity
{
    public static string NormalizeCik(string? value)
    {
        var digits = value?.Trim();
        if (digits is null || digits.Length is < 1 or > 10 ||
            digits.Any(c => c is < '0' or > '9') || digits.All(c => c == '0'))
            return string.Empty;

        return digits.PadLeft(10, '0');
    }

    public static bool IsAccession(string? value)
        => value is { Length: 20 } && value[10] == '-' && value[13] == '-' &&
           value.Where((_, i) => i != 10 && i != 13).All(c => c is >= '0' and <= '9');
}
