# Exact Arrow export conformance and resource probe

This explicit manual probe calls the production `AnalysisExportService`, writes synthetic
financial IPC files and exercises the **actual generated Python loader**. It also measures
end-to-end warm local export costs for 10,000 and 100,000 rows. It is not in the automatic test
roster and makes no baseline speedup or production capacity claim.

## Run the producer

Use the repository's .NET 10 SDK and a new output directory. The probe refuses to overwrite
retained evidence from a previous run.

```bash
dotnet build benchmarks/Meridian.ArrowExport.Probe/Meridian.ArrowExport.Probe.csproj -c Release
dotnet run --no-build --project benchmarks/Meridian.ArrowExport.Probe/Meridian.ArrowExport.Probe.csproj -c Release -- /tmp/meridian-arrow-probe
```

The producer writes `fixtures/`, including the generated `load_data.py`, five nonempty rows
across four symbol groups, an empty group, a data dictionary and manifest. Fixtures cover
`decimal.MaxValue`, `1e-28`, fractional lots, signed Int64 limits, integers above `2^53`, nulls,
zero and three explicit currencies. Every record is marked synthetic. Nothing is posted or
sent to a financial provider.

`measurements.json` records runtime/OS/architecture, Arrow assembly version, output checksums,
five timed runs after one warm-up for each row count, cumulative allocated bytes and whole-process
peak working set. Parsing, exact admission, schema construction, IPC and staged replacement are
inside the timing boundary. Synthetic fixture generation is outside it. The two row counts and
warm filesystem are not a scalability model; full-group buffering remains a limitation.

## Run the independent consumer

Python is optional for Meridian. For this conformance command, use an isolated environment with
the exact reviewed consumer packages; no accounts, credentials, database or provider access are
needed. Dependency download requires access to your approved Python package source.

```bash
python3 -m venv /tmp/meridian-arrow-consumer
/tmp/meridian-arrow-consumer/bin/python -m pip install pyarrow==23.0.0 pandas==2.2.3
/tmp/meridian-arrow-consumer/bin/python benchmarks/Meridian.ArrowExport.Probe/verify_interop.py /tmp/meridian-arrow-probe
```

On Windows, use the virtual environment's `Scripts/python.exe` and a suitable new output path.
The reviewed execution used PyArrow 23.0.0 and pandas 2.2.3; a package change is a new conformance
run. Missing dependencies produce an actionable error and a nonzero result, not a skipped pass.

The script compiles and imports the generated loader, compares native C# output against explicit
Python Decimal/integer expectations, verifies Decimal256 promotion and nullable pandas Int64,
and checks legacy/missing/unknown/mixed-version/floating/all-empty rejection. It also introduces
a one-cent error into an otherwise valid IPC file and demonstrates that the independent expected
amount detects the discrepancy. `interop-validation.json` is emitted only after all checks pass.

## Acceptance and interpretation

The wire value, null bitmap, currency string and numeric schema are the interchange boundary.
No currency conversion, portfolio aggregation, valuation or accounting inference is performed.
Original JSON spelling, trailing-zero notation and signed zero are not separate economic facts
preserved by this contract. Python's later Decimal arithmetic can round according to its context;
exact transport does not certify downstream calculations.

The generated loader requires `analysis-arrow.v2` and `exact-clr-decimal-v1` metadata, refuses
mixed producer versions, and rejects legacy floating-point exports. Regenerate legacy output
from source; changing a metadata label cannot recover lost digits. Invariant text-table Arrow
exports have a separate `invariant-text-v1` encoding and are intentionally not admitted by this
numeric loader.

See the [assessment](../../docs/engineering/open-source-acquisition-2026-12-11/README.md) and
[validation record](../../docs/engineering/open-source-acquisition-2026-12-11/validation.md)
for retained results and platform/release limitations.
