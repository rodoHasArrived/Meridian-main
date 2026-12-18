"""Run against a fresh fixture directory from the .NET probe."""
from decimal import Decimal
import json
from pathlib import Path
import runpy
import shutil
import sys
from tempfile import TemporaryDirectory

import pandas as pd
import pyarrow as pa


def rejected(call, expected):
    try:
        call()
    except expected:
        return
    raise AssertionError(f"Expected {expected}")


root = Path(sys.argv[1])
for mode in ("split", "combined"):
    with TemporaryDirectory() as temp:
        folder = Path(temp) / mode
        shutil.copytree(root / mode, folder)
        loader = runpy.run_path(str(folder / "load_data.py"))
        trades, quotes = loader["load_trades"], loader["load_quotes"]
        # A stale or unrelated file must never join the selected population.
        (folder / "AAA_quote_stale.parquet").write_bytes(b"unrelated")
        assert len(trades()) == 3 and len(quotes()) == 1
        assert quotes("AAA").Bid.iloc[0] == Decimal("10.1")
        rejected(lambda: quotes("BBB"), FileNotFoundError)
        rejected(lambda: trades("*"), FileNotFoundError)
        assert trades("AAA").Price.iloc[0] == Decimal("9007199254740993.01")
        assert trades("AAA").Symbol.iloc[0] == "AAA-RAW"
        rejected(lambda: trades("AAA-RAW"), FileNotFoundError)
        assert pd.isna(trades("AAA").Price.iloc[1])
        assert trades("BBB").Price.iloc[0] == Decimal("-1.234")
        assert trades().Price.dtype.pyarrow_dtype == pa.decimal128(38, 3)
        assert trades().Late.iloc[1] == Decimal("1e-8")
        assert trades().Code.iloc[0] == "001"
        manifest = folder / "lineage_manifest.json"
        original = manifest.read_text(encoding="utf-8-sig")
        assert json.loads(original)["summary"]["distinctSymbols"] == 2
        for key, value in (("eventType", "Trade"), ("eventType", None), ("symbols", ["BBB"]),
                           ("relativePath", "../other.parquet"), ("checksumSha256", "0" * 64),
                           ("recordCount", 100)):
            data = json.loads(original)
            quote = next(i for i in data["outputs"] if i["eventType"] == "BboQuote")
            quote[key] = value
            manifest.write_text(json.dumps(data))
            rejected(trades if value == "Trade" else quotes, ValueError)
        manifest.unlink()
        rejected(trades, FileNotFoundError)

overflow = runpy.run_path(str(root / "overflow" / "load_data.py"))["load_trades"]
assert overflow("CCC").Price.iloc[0] == Decimal("9" * 38)
rejected(overflow, pa.ArrowInvalid)
wide = runpy.run_path(str(root / "generated" / "load_data.py"))["load_trades"]()
source = (root / "source" / "GEN.Trade.jsonl").read_text().splitlines()
assert len(wide) == len(source) == 2000
assert wide.Price.tolist() == [json.loads(row, parse_float=Decimal)["Price"] for row in source]
print(f"PyArrow {pa.__version__} and pandas {pd.__version__} exact loader checks passed.")
