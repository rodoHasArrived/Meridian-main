using System.Text;

namespace Meridian.Storage.Packaging;

/// <summary>
/// Language-specific database import script generation (Python, R, Spark).
/// </summary>
public sealed partial class PortableDataPackager
{
    // Bind the original JSON before any client-side numeric conversion.
    private static string GeneratePythonImport(PackageManifest manifest) => $$""""
        #!/usr/bin/env python3
        import gzip
        import json
        import os
        from pathlib import Path

        import psycopg2
        from psycopg2.extras import execute_values

        DDL = """{{Export.AnalysisExportService.ObservationDdl}}"""
        ROOT = Path(__file__).resolve().parent.parent
        INSERT = """
        INSERT INTO meridian_observation_v2
        SELECT encode(sha256(convert_to(line, 'UTF8')), 'hex'), line
        FROM (VALUES %s) AS src(line) ON CONFLICT DO NOTHING
        """

        def observations(files):
            for entry in files:
                path = (ROOT / entry['path']).resolve()
                if ROOT / 'data' not in path.parents:
                    raise ValueError('Invalid data path')
                if not path.name.endswith(('.jsonl', '.jsonl.gz')):
                    raise ValueError('Observation import requires JSONL or gzip JSONL')
                opener = gzip.open if path.suffix == '.gz' else open
                with opener(path, 'rt', encoding='utf-8-sig') as stream:
                    for line in stream:
                        if line.strip():
                            yield (line.rstrip('\r\n'),)

        def import_package():
            files = json.loads((ROOT / 'manifest.json').read_text(encoding='utf-8-sig'))['files']
            conn = psycopg2.connect(host=os.getenv('DB_HOST', 'localhost'), port=os.getenv('DB_PORT', '5432'),
                                    dbname=os.getenv('DB_NAME', 'marketdata'), user=os.getenv('DB_USER', 'postgres'),
                                    password=os.getenv('DB_PASSWORD', ''))
            try:
                with conn, conn.cursor() as cursor:
                    cursor.execute(DDL)
                    execute_values(cursor, INSERT, observations(files), page_size=500)
            finally:
                conn.close()

        if __name__ == '__main__':
            import_package()
        """";

    private static string GenerateRImport(PackageManifest manifest) => $$"""
        # Run with Rscript from the extracted package directory.
        library(DBI)
        library(RPostgres)
        library(jsonlite)

        import_package <- function(root = getwd()) {
          files <- fromJSON(file.path(root, 'manifest.json'))$files
          conn <- dbConnect(Postgres(), host=Sys.getenv('DB_HOST', 'localhost'),
            port=as.integer(Sys.getenv('DB_PORT', '5432')), dbname=Sys.getenv('DB_NAME', 'marketdata'),
            user=Sys.getenv('DB_USER', 'postgres'), password=Sys.getenv('DB_PASSWORD', ''))
          on.exit(dbDisconnect(conn))
          dbWithTransaction(conn, {
            ddl <- "{{Export.AnalysisExportService.ObservationDdl.Replace("\n", "\\n", StringComparison.Ordinal)}}"
            for (statement in strsplit(ddl, ';', fixed=TRUE)[[1]]) dbExecute(conn, statement)
            for (path in files$path) {
              file <- normalizePath(file.path(root, path), mustWork=TRUE)
              stopifnot(startsWith(file, paste0(normalizePath(file.path(root, 'data')), .Platform$file.sep)))
              stopifnot(endsWith(file, '.jsonl') || endsWith(file, '.jsonl.gz'))
              stream <- if (endsWith(file, '.gz')) gzfile(file, 'rt') else base::file(file, 'rt')
              tryCatch(repeat {
                lines <- readLines(stream, n=500, warn=FALSE)
                if (length(lines) == 0) break
                for (line in lines[nzchar(trimws(lines))]) {
                  dbExecute(conn, "INSERT INTO meridian_observation_v2
                    VALUES (encode(sha256(convert_to($1::text, 'UTF8')), 'hex'), $1::text)
                    ON CONFLICT DO NOTHING", params=list(line))
                }
              }, finally=close(stream))
            }
          })
        }
        import_package()
        """;

    private string GenerateSparkImport(PackageManifest manifest)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#!/usr/bin/env python3");
        sb.AppendLine("\"\"\"");
        sb.AppendLine($"Apache Spark Import Script for {manifest.Name}");
        sb.AppendLine($"Package ID: {manifest.PackageId}");
        sb.AppendLine($"Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine();
        sb.AppendLine("This script loads market data from the package into Spark DataFrames.");
        sb.AppendLine("Requires: pyspark");
        sb.AppendLine("\"\"\"");
        sb.AppendLine();
        sb.AppendLine("import json");
        sb.AppendLine("from pathlib import Path");
        sb.AppendLine("from pyspark.sql import SparkSession, functions as F");
        sb.AppendLine("from pyspark.sql.types import (");
        sb.AppendLine("    StructType, StructField, StringType, DecimalType, LongType, TimestampType");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("PACKAGE_DIR = Path(__file__).parent.parent");
        sb.AppendLine("DATA_DIR = PACKAGE_DIR / 'data'");
        sb.AppendLine();
        sb.AppendLine("# Schema definitions");
        sb.AppendLine("TRADE_SCHEMA = StructType([");
        sb.AppendLine("    StructField('Timestamp', TimestampType(), False),");
        sb.AppendLine("    StructField('Symbol', StringType(), False),");
        sb.AppendLine("    StructField('Price', DecimalType(18, 8), False),");
        sb.AppendLine("    StructField('Size', DecimalType(26, 6), False),");
        sb.AppendLine("    StructField('ExactSize', DecimalType(26, 6), True),");
        sb.AppendLine("    StructField('Side', StringType(), True),");
        sb.AppendLine("    StructField('Exchange', StringType(), True),");
        sb.AppendLine("    StructField('SequenceNumber', LongType(), True)");
        sb.AppendLine("])");
        sb.AppendLine();
        sb.AppendLine("QUOTE_SCHEMA = StructType([");
        sb.AppendLine("    StructField('Timestamp', TimestampType(), False),");
        sb.AppendLine("    StructField('Symbol', StringType(), False),");
        sb.AppendLine("    StructField('BidPrice', DecimalType(18, 8), True),");
        sb.AppendLine("    StructField('BidSize', LongType(), True),");
        sb.AppendLine("    StructField('AskPrice', DecimalType(18, 8), True),");
        sb.AppendLine("    StructField('AskSize', LongType(), True)");
        sb.AppendLine("])");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def create_spark_session(app_name: str = 'MarketDataImport') -> SparkSession:");
        sb.AppendLine("    \"\"\"Create a Spark session.\"\"\"");
        sb.AppendLine("    return SparkSession.builder \\");
        sb.AppendLine("        .appName(app_name) \\");
        sb.AppendLine("        .config('spark.sql.session.timeZone', 'UTC') \\");
        sb.AppendLine("        .getOrCreate()");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def load_manifest():");
        sb.AppendLine("    \"\"\"Load the package manifest.\"\"\"");
        sb.AppendLine("    with open(PACKAGE_DIR / 'manifest.json', encoding='utf-8-sig') as f:");
        sb.AppendLine("        return json.load(f)");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def load_trades(spark: SparkSession):");
        sb.AppendLine("    \"\"\"Load all trade data into a Spark DataFrame.\"\"\"");
        sb.AppendLine("    manifest = load_manifest()");
        sb.AppendLine("    trade_files = [");
        sb.AppendLine("        str(PACKAGE_DIR / f['path'])");
        sb.AppendLine("        for f in manifest['files']");
        sb.AppendLine("        if f.get('eventType', '').lower() == 'trade'");
        sb.AppendLine("    ]");
        sb.AppendLine("    ");
        sb.AppendLine("    if not trade_files:");
        sb.AppendLine("        return spark.createDataFrame([], TRADE_SCHEMA)");
        sb.AppendLine("    ");
        sb.AppendLine("""
                lines = spark.read.text(trade_files)
                def field(name):
                    native = name[0].lower() + name[1:]
                    return F.coalesce(*[F.get_json_object('value', '$.' + prefix + key)
                                        for prefix in ['payload.', 'Payload.', ''] for key in [native, name]])
                return lines.select(
                    field('Timestamp').cast('timestamp').alias('Timestamp'), field('Symbol').alias('Symbol'),
                    field('Price').cast('decimal(18,8)').alias('Price'),
                    F.coalesce(field('ExactSize'), field('Size')).cast('decimal(26,6)').alias('Size'),
                    field('ExactSize').cast('decimal(26,6)').alias('ExactSize'),
                    F.coalesce(field('Side'), field('Aggressor')).alias('Side'),
                    F.coalesce(field('Exchange'), field('Venue')).alias('Exchange'),
                    field('SequenceNumber').cast('long').alias('SequenceNumber'))
            """);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def load_quotes(spark: SparkSession):");
        sb.AppendLine("    \"\"\"Load all quote data into a Spark DataFrame.\"\"\"");
        sb.AppendLine("    manifest = load_manifest()");
        sb.AppendLine("    quote_files = [");
        sb.AppendLine("        str(PACKAGE_DIR / f['path'])");
        sb.AppendLine("        for f in manifest['files']");
        sb.AppendLine("        if f.get('eventType', '').lower() in ('bboquote', 'quote')");
        sb.AppendLine("    ]");
        sb.AppendLine("    ");
        sb.AppendLine("    if not quote_files:");
        sb.AppendLine("        return spark.createDataFrame([], QUOTE_SCHEMA)");
        sb.AppendLine("    ");
        sb.AppendLine("    return spark.read.json(quote_files, schema=QUOTE_SCHEMA)");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def load_all_data(spark: SparkSession):");
        sb.AppendLine("    \"\"\"Load all data from the package (infers schema).\"\"\"");
        sb.AppendLine("    return spark.read.json(str(DATA_DIR / '**' / '*.jsonl'))");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def save_to_parquet(df, output_path: str, partition_by: list = None):");
        sb.AppendLine("    \"\"\"Save DataFrame to Parquet format.\"\"\"");
        sb.AppendLine("    writer = df.write.mode('overwrite')");
        sb.AppendLine("    if partition_by:");
        sb.AppendLine("        writer = writer.partitionBy(*partition_by)");
        sb.AppendLine("    writer.parquet(output_path)");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def main():");
        sb.AppendLine("    \"\"\"Main entry point.\"\"\"");
        sb.AppendLine("    manifest = load_manifest()");
        sb.AppendLine("    print(f\"Loading package: {manifest['name']}\")");
        sb.AppendLine("    print(f\"Files: {manifest['totalFiles']}, Events: {manifest['totalEvents']:,}\")");
        sb.AppendLine("    ");
        sb.AppendLine("    spark = create_spark_session()");
        sb.AppendLine("    ");
        sb.AppendLine("    # Load trades");
        sb.AppendLine("    trades_df = load_trades(spark)");
        sb.AppendLine("    print(f\"\\nLoaded {trades_df.count():,} trades\")");
        sb.AppendLine("    trades_df.printSchema()");
        sb.AppendLine("    trades_df.show(5)");
        sb.AppendLine("    ");
        sb.AppendLine("    # Load quotes");
        sb.AppendLine("    quotes_df = load_quotes(spark)");
        sb.AppendLine("    print(f\"\\nLoaded {quotes_df.count():,} quotes\")");
        sb.AppendLine("    quotes_df.printSchema()");
        sb.AppendLine("    quotes_df.show(5)");
        sb.AppendLine("    ");
        sb.AppendLine("    # Example: Save to Parquet with partitioning");
        sb.AppendLine("    # save_to_parquet(trades_df, 'output/trades.parquet', ['Symbol'])");
        sb.AppendLine("    ");
        sb.AppendLine("    spark.stop()");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("if __name__ == '__main__':");
        sb.AppendLine("    main()");

        return sb.ToString();
    }
}
