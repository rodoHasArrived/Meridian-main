namespace Meridian.Storage.Export;

public sealed partial class AnalysisExportService
{
    private const string ParquetLoader = """
'''Read Meridian's exact Parquet exports using pandas and PyArrow.'''
import hashlib
import json
from pathlib import Path

import pandas as pd
import pyarrow as pa
import pyarrow.parquet as pq

EVENT_TYPES = __EVENT_TYPES__
DATA_DIR = Path(__file__).resolve().parent


def _artifacts():
    manifest = json.loads((DATA_DIR / "lineage_manifest.json").read_text(encoding="utf-8-sig"))
    outputs = manifest["outputs"]
    if (manifest.get("parquetProfile") != "exact-v1" or not outputs
            or not isinstance(manifest.get("splitBySymbol"), bool)
            or manifest["exportProfile"]["format"] != "parquet"
            or len(outputs) != manifest["summary"]["outputFileCount"]):
        raise ValueError("Unsupported or incomplete Meridian Parquet manifest")
    seen = set()
    for item in outputs:
        name = item["relativePath"]
        path = DATA_DIR / name
        if (path.name != name or path.is_symlink() or path.suffix != ".parquet"
                or name.casefold() in seen or item["format"] != "parquet"
                or not item["symbols"] or (manifest["splitBySymbol"] and item["symbols"] != [item["symbol"]])
                or not item["symbol"] or item["eventType"] not in EVENT_TYPES):
            raise ValueError(f"Invalid artifact membership: {name}")
        seen.add(name.casefold())
        yield item, path, manifest["splitBySymbol"]


def _read(item, path, split):
    data = path.read_bytes()
    if len(data) != item["sizeBytes"] or hashlib.sha256(data).hexdigest() != item["checksumSha256"]:
        raise ValueError(f"Artifact checksum mismatch: {path.name}")
    file = pq.ParquetFile(pa.BufferReader(data))
    metadata = file.metadata.metadata or {}
    if metadata.get(b"meridian.parquetProfile") != b"exact-v1":
        raise ValueError(f"Unsupported Parquet profile: {path.name}")
    if metadata.get(b"meridian.splitBySymbol") != (b"true" if split else b"false"):
        raise ValueError(f"Artifact partition mismatch: {path.name}")
    if json.loads(metadata.get(b"meridian.symbols", b"null")) != item["symbols"]:
        raise ValueError(f"Artifact symbol membership mismatch: {path.name}")
    for key in ("symbol", "eventType"):
        if metadata.get(("meridian." + key).encode()) != item[key].encode():
            raise ValueError(f"Artifact {key} mismatch: {path.name}")
    if file.metadata.num_rows != item["recordCount"]:
        raise ValueError(f"Artifact row count mismatch: {path.name}")
    return file.read()


def _load(events, symbol):
    tables = []
    types = {}
    names = {}
    for item, path, split in _artifacts():
        if item["eventType"] not in events:
            continue
        if split and symbol is not None and item["symbol"].casefold() != symbol.casefold():
            continue
        table = _read(item, path, split)
        if not split and symbol is not None:
            key = next((name for name in table.column_names if name.casefold() == "effectivesymbol"), None)
            if key is None:
                raise ValueError(f"Missing effective symbol column: {path.name}")
            table = table.filter(pa.array([s.casefold() == symbol.casefold() for s in table[key].to_pylist()]))
            if not table.num_rows:
                continue
        for field in table.schema:
            if names.setdefault(field.name.casefold(), field.name) != field.name:
                raise ValueError(f"Ambiguous column name: {field.name}")
            current = field.type
            previous = types.get(field.name, current)
            if pa.types.is_decimal128(current) and pa.types.is_decimal128(previous):
                types[field.name] = pa.decimal128(38, max(previous.scale, current.scale))
            elif current == previous and current in (pa.string(), pa.bool_()):
                types[field.name] = current
            else:
                raise ValueError(f"Unsupported or incompatible column: {field.name}")
        tables.append(table)
    if not tables:
        raise FileNotFoundError(f"No admitted {events} artifacts for {symbol}")
    # Check actual values at the common scale before pandas can infer float64.
    aligned = []
    for table in tables:
        arrays = [table[name].cast(dtype, safe=True) if name in table.column_names
                  else pa.nulls(table.num_rows, type=dtype) for name, dtype in types.items()]
        aligned.append(pa.Table.from_arrays(arrays, names=list(types)))
    return pa.concat_tables(aligned).to_pandas(types_mapper=pd.ArrowDtype)


def load_trades(symbol=None):
    return _load(("Trade",), symbol)


def load_quotes(symbol=None):
    return _load(("BboQuote", "Quote"), symbol)
""";
}
