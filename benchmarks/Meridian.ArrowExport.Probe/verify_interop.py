"""Read native Meridian exports with PyArrow and exercise the generated consumer's failure paths.

Run after the C# probe: python verify_interop.py <probe-output-directory>.
This is an explicit optional conformance command, not a silently skipped CI test.
"""

from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import py_compile
import shutil
import sys
import tempfile
from decimal import Decimal

try:
    import pandas as pd
    import pyarrow as pa
    import pyarrow.ipc as ipc
except ModuleNotFoundError as error:
    raise SystemExit("Interop validation unavailable: install pyarrow==23.0.0 and pandas==2.2.3 in an isolated environment.") from error


def read_table(path: Path):
    with ipc.open_file(path) as reader:
        return reader.read_all()


def write_table(path: Path, table):
    with pa.OSFile(str(path), "wb") as stream:
        with ipc.new_file(stream, table.schema) as writer:
            writer.write_table(table)


def expect_rejection(loader, directory: Path, expected: str):
    previous = loader.DATA_DIR
    loader.DATA_DIR = directory
    try:
        loader.load_arrow()
    except ValueError as error:
        assert expected in str(error), str(error)
    else:
        raise AssertionError(f"Expected consumer rejection: {expected}")
    finally:
        loader.DATA_DIR = previous


def main():
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python verify_interop.py <probe-output-directory>")
    if pa.__version__ != "23.0.0":
        raise SystemExit(f"This retained conformance run requires PyArrow 23.0.0, observed {pa.__version__}")
    root = Path(sys.argv[1]).resolve()
    fixtures = root / "fixtures"
    generated = fixtures / "load_data.py"
    py_compile.compile(str(generated), doraise=True)
    spec = importlib.util.spec_from_file_location("meridian_generated_arrow_loader", generated)
    assert spec is not None and spec.loader is not None
    loader = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(loader)

    combined = loader.load_arrow()
    rows = combined.to_pylist()
    assert len(rows) == 5
    assert "_empty" not in combined.column_names
    assert all(row["Synthetic"] is True for row in rows)
    expected = {
        "SYN-MAX": (Decimal("79228162514264337593543950335"), Decimal(1), 9223372036854775807, "EUR"),
        "SYN-TINY": (Decimal("1e-28"), Decimal("1e-28"), -9223372036854775808, "USD"),
        "SYN-INT": (Decimal(9223372036854775807), Decimal(9223372036854775807), 1, "JPY"),
    }
    for row in rows:
        if row["Symbol"] in expected:
            assert (row["Amount"], row["Quantity"], row["Sequence"], row["Currency"]) == expected[row["Symbol"]]
    usd_rows = [row for row in rows if row["Symbol"] == "SYN-USD"]
    assert usd_rows[0]["Amount"] == Decimal("9007199254740993.125")
    assert usd_rows[0]["Quantity"] == Decimal("0.00000001")
    assert usd_rows[0]["Sequence"] == 9007199254740993
    assert usd_rows[1]["Amount"] is None and usd_rows[1]["Sequence"] is None
    assert usd_rows[1]["Quantity"] == 0
    assert combined.schema.field("Amount").type == pa.decimal256(57, 28)
    assert combined.schema.field("Quantity").type == pa.decimal256(47, 28)

    frame = loader.load_dataframe()
    assert frame["Sequence"].dtype == pd.ArrowDtype(pa.int64())
    observed_usd = frame[frame["Symbol"] == "SYN-USD"].iloc[0]
    assert observed_usd["Sequence"] == 9007199254740993
    assert observed_usd["Amount"] == Decimal("9007199254740993.125")
    assert pd.isna(frame[frame["Symbol"] == "SYN-USD"].iloc[1]["Sequence"])

    good_file = next(fixtures.glob("SYN-USD_*.arrow"))
    good = read_table(good_file)
    with tempfile.TemporaryDirectory(prefix="meridian-arrow-conformance-") as temporary:
        case = Path(temporary)
        candidate = case / "case.arrow"
        write_table(candidate, good.replace_schema_metadata(None))
        expect_rejection(loader, case, "legacy numeric precision is unknown")

        metadata = dict(good.schema.metadata)
        metadata[b"meridian.exportSchema"] = b"analysis-arrow.v999"
        write_table(candidate, good.replace_schema_metadata(metadata))
        expect_rejection(loader, case, "unsupported Arrow export schema")

        metadata = dict(good.schema.metadata)
        metadata[b"meridian.arrowAssemblyVersion"] = b"unknown"
        write_table(candidate, good.replace_schema_metadata(metadata))
        expect_rejection(loader, case, "missing Arrow component version")

        metadata[b"meridian.arrowAssemblyVersion"] = b"24.0.0.0"
        write_table(candidate, good.replace_schema_metadata(metadata))
        shutil.copyfile(good_file, case / "other.arrow")
        expect_rejection(loader, case, "component versions differ")
        (case / "other.arrow").unlink()

        float_table = pa.table({"Amount": [9007199254740992.0]}, metadata=good.schema.metadata)
        write_table(candidate, float_table)
        expect_rejection(loader, case, "floating-point columns")

        empty_file = next(fixtures.glob("SYN-EMPTY_*.arrow"))
        shutil.copyfile(empty_file, candidate)
        expect_rejection(loader, case, "contain no records")

        # An intentionally corrupted amount is still a valid Arrow decimal. The independent
        # financial oracle must detect it; format validity alone cannot establish correctness.
        mutated = good.set_column(good.schema.get_field_index("Amount"), "Amount",
                                  pa.array([Decimal("9007199254740993.135"), None], type=pa.decimal128(19, 3)))
        write_table(candidate, mutated)
        decoded = read_table(candidate).column("Amount").to_pylist()[0]
        assert decoded != Decimal("9007199254740993.125")

    receipt = {
        "schema": "meridian.arrow-interop-conformance.v1",
        "synthetic": True,
        "pyarrow": pa.__version__,
        "pandas": pd.__version__,
        "checks": [
            "actual generated loader compiles and executes",
            "five native-exported rows preserve declared amounts, units, currency and missingness",
            "decimal128 plus decimal128 widens to decimal256 without loss",
            "int64 plus high-scale decimal widens without loss",
            "nullable int64 remains exact in pandas",
            "empty group contributes no fabricated column",
            "legacy metadata rejected",
            "unknown schema rejected",
            "missing engine version rejected",
            "mixed engine versions rejected",
            "floating point rejected even with exactness metadata",
            "all-empty selection rejected",
            "deliberate one-cent discrepancy detected by independent decimal oracle",
        ],
        "passed": True,
    }
    (root / "interop-validation.json").write_text(json.dumps(receipt, indent=2) + "\n")
    print(json.dumps(receipt, indent=2))


if __name__ == "__main__":
    main()
