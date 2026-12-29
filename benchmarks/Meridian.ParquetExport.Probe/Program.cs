using System.Globalization;
using DuckDB.NET.Data;
using Meridian.Storage.Export;

if (args.Length != 1 || Directory.Exists(args[0]))
    throw new ArgumentException("Specify a new directory for synthetic Parquet fixtures.");
var root = Path.GetFullPath(args[0]);
var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
await File.WriteAllTextAsync(Path.Combine(source, "AAA.Trade.jsonl"), """
    {"Symbol":"AAA-RAW","CanonicalSymbol":"AAA","EffectiveSymbol":"AAA","Price":9007199254740993.01,"Code":"001"}
    {"Symbol":"AAA","Price":null,"Late":1e-8}
    """);
await File.WriteAllTextAsync(Path.Combine(source, "AAA.BboQuote.jsonl"), """
    {"Symbol":"AAA","Bid":10.1,"Ask":10.2}
    """);
await File.WriteAllTextAsync(Path.Combine(source, "BBB.Trade.jsonl"), """
    {"Symbol":"BBB","Price":-1.234,"Late":100}
    """);
var service = new AnalysisExportService(source);
foreach (var mode in new[] { "split", "combined", "overflow" })
{
    if (mode == "overflow")
        await File.WriteAllTextAsync(Path.Combine(source, "CCC.Trade.jsonl"), """
            {"Symbol":"CCC","Price":99999999999999999999999999999999999999}
            """);
    var profile = ExportProfile.PythonPandas;
    profile.SplitBySymbol = mode != "combined";
    var result = await service.ExportAsync(new ExportRequest
    {
        CustomProfile = profile,
        OutputDirectory = Path.Combine(root, mode),
        ValidateBeforeExport = false
    });
    if (!result.Success || result.TotalRecords != (mode == "overflow" ? 5 : 4))
        throw new InvalidOperationException($"Fixture export failed for {mode}: {result.Error}");
}

// Exercise all 38 significant digits with signed coefficients at a fixed scale.
var generated = Enumerable.Range(-1000, 2000).Select(i =>
{
    var token = (i < 0 ? "-" : "") + (1000 + Math.Abs(i)).ToString(CultureInfo.InvariantCulture)
        + "1234567890123456789012345678901234e-18";
    return $$"""{"Price":{{token}}}""";
});
await File.WriteAllLinesAsync(Path.Combine(source, "GEN.Trade.jsonl"), generated);
var wide = await service.ExportAsync(new ExportRequest
{
    Symbols = ["GEN"],
    OutputDirectory = Path.Combine(root, "generated"),
    ValidateBeforeExport = false
});
if (!wide.Success || wide.TotalRecords != 2000)
    throw new InvalidOperationException($"Generated export failed: {wide.Error}");

using var connection = new DuckDBConnection("Data Source=:memory:");
connection.Open();
using var command = connection.CreateCommand();
command.CommandText = """
    SELECT version(), decimal_division(1.005, 1::DECIMAL(18,0), 2)::VARCHAR,
           decimal_division(-1.015, 1::DECIMAL(18,0), 2)::VARCHAR,
           decimal_average(price)::VARCHAR,
           decimal_division(SUM(price * quantity)::DECIMAL(30,2),
                            SUM(quantity)::DECIMAL(18,0), 6)::VARCHAR
    FROM (VALUES (99.99,100), (100.01,300)) AS trades(price,quantity)
    """;
using (var reader = command.ExecuteReader())
{
    if (!reader.Read() || reader.GetString(1) != "1.00" || reader.GetString(2) != "-1.02"
        || reader.GetString(3) != "100.00" || reader.GetString(4) != "100.005000")
        throw new InvalidOperationException("Native decimal conformance failed.");
    Console.WriteLine($"DuckDB {reader.GetString(0)} decimal examples passed.");
}

// Even and odd half-cent ties on both sides of zero, checked outside DuckDB.
command.CommandText = """
    SELECT i, decimal_division((10*i+5)::DECIMAL(10,0), 1000::DECIMAL(4,0), 2)::VARCHAR
    FROM range(-1000,1000) AS cases(i) ORDER BY i
    """;
using var cases = command.ExecuteReader();
for (var i = -1000; i < 1000; i++)
{
    var expected = decimal.Round((10 * i + 5) / 1000m, 2, MidpointRounding.ToEven);
    if (!cases.Read() || cases.GetInt64(0) != i || cases.GetString(1) != expected.ToString("F2", CultureInfo.InvariantCulture))
        throw new InvalidOperationException($"Half-even rounding failed at case {i}.");
}
Console.WriteLine("2,000 generated decimal division checks passed.");
