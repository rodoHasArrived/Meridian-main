using System.Globalization;
using System.Numerics;

namespace Meridian.Storage.Export;

/// <summary>Exact base-ten coefficient and scale from a validated JSON number token.</summary>
internal readonly record struct ExactNumber(BigInteger Coefficient, int Scale)
{
    public const int Precision = 38;

    public static ExactNumber Parse(string token, string column)
    {
        var exponentAt = token.AsSpan().IndexOfAny('e', 'E');
        var mantissa = exponentAt < 0 ? token : token[..exponentAt];
        var exponent = 0;
        if (exponentAt >= 0 && !int.TryParse(token.AsSpan(exponentAt + 1),
                NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            throw Overflow(column);

        var point = mantissa.IndexOf('.');
        var scale = (point < 0 ? 0 : mantissa.Length - point - 1) - (long)exponent;
        var digits = mantissa.TrimStart('-').Replace(".", "").TrimStart('0');
        if (scale > Precision || scale < -Precision || digits.Length - Math.Min(scale, 0) > Precision)
            throw Overflow(column);

        var coefficient = digits.Length == 0 ? BigInteger.Zero : BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        if (token[0] == '-')
            coefficient = -coefficient;
        if (scale < 0)
            coefficient *= BigInteger.Pow(10, (int)-scale);
        return new(coefficient, (int)Math.Max(scale, 0));
    }

    public string ToInvariantString()
    {
        var digits = BigInteger.Abs(Coefficient).ToString(CultureInfo.InvariantCulture).PadLeft(Scale + 1, '0');
        return (Coefficient.Sign < 0 ? "-" : "") + (Scale == 0 ? digits : digits.Insert(digits.Length - Scale, "."));
    }

    public BigInteger AtScale(int scale, string column)
    {
        var value = Coefficient * BigInteger.Pow(10, scale - Scale);
        if (BigInteger.Abs(value) >= Limit)
            throw Overflow(column);
        return value;
    }

    private static readonly BigInteger Limit = BigInteger.Pow(10, Precision);

    private static InvalidDataException Overflow(string column) =>
        new($"Column '{column}' exceeds the exact DECIMAL(38) precision or scale limit.");
}
