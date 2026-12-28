namespace Meridian.Optimization;

/// <summary>Neumaier summation retains small terms between large opposing exposures or multipliers.</summary>
internal struct CompensatedSum
{
    private double _sum;
    private double _correction;
    internal readonly double Value => _sum + _correction;

    internal void Add(double term)
    {
        var next = _sum + term;
        _correction += Math.Abs(_sum) >= Math.Abs(term) ? (_sum - next) + term : (term - next) + _sum;
        _sum = next;
    }

    internal void AddProduct(double coefficient, double value)
    {
        // Opposing products can round to the same magnitude before summation.
        // Accumulate the multiplication residual as a separate term.
        var high = coefficient * value;
        Add(high);
        Add(Math.FusedMultiplyAdd(coefficient, value, -high));
    }

    internal static double Dot(IReadOnlyList<double> coefficients, IReadOnlyList<double> values)
    {
        var sum = new CompensatedSum();
        for (var i = 0; i < coefficients.Count; i++)
            sum.AddProduct(coefficients[i], values[i]);
        return sum.Value;
    }
}
