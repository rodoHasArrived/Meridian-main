# Exact Arrow acquisition — validation and acceptance

**Reviewed:** 2026-12-11, America/Phoenix

**Baseline:** `2daa2fe7e26b3a8234865be83b4f4c0c3d6757ab`

**Rebased publication base:** `d31f5c51c64be7b9850f303509a9d47ba3ec85f8`

**Risk:** Level 2

**Scope:** Storage analysis export, invariant text-table compatibility, generated consumer and
reproducible synthetic probe; no financial database schema or live provider change.

## Executed evidence

| Check | Result | Meaning and limit |
| --- | --- | --- |
| Baseline Storage Release build | Passed, zero errors | Actual `Meridian.Storage` and dependencies compiled with SDK 10.0.100 on Debian x64. Existing warnings remain. |
| Baseline negative-control regression | Failed as intended: one failed, zero passed/skipped | Original exporter returned `DoubleArray` for an amount requiring exact decimal representation. This establishes the old behavior; it is not a current red test. |
| Initial focused implementation run | 90 passed, one failed, zero skipped | The failing fixture incorrectly classified an exactly representable 29-digit decimal as invalid. The fixture was corrected to 30 significant digits, and a positive 29-digit case was added. No financial tolerance was widened. |
| Corrected focused run | 92 passed, zero failed/skipped | Pre-readiness implementation and existing export behavior. |
| Final focused export/precision/text run | 93 passed, zero failed/skipped; repeated after rebase | Includes the later invariant text historical-basis regression. Final producer build and 13 consumer checks also repeated on the rebased code. See retained summary/source hashes. |
| Native probe build and execution | Passed | Actual Storage code emitted five synthetic rows plus an empty group and ran both resource workloads. |
| Native C# → generated Python loader | 13 checks passed | Actual produced files and actual generated script, PyArrow 23.0.0 and pandas 2.2.3. No rewritten equivalent loader. |
| Deliberately wrong amount | Detected | A one-cent change remains a structurally valid Arrow decimal; the independent Python Decimal expectation detects it. Format validity alone is insufficient. |
| Independent numerical/consumer agent review | Completed; material findings resolved | Executed independent synthetic consumer cases and reviewed source/staging. AI review is distinct from user-required human approval. |
| Independent verification/readiness agent review | Completed; material findings resolved | Twelve consumer checks passed; test discovery and notice configuration inspected. |
| NuGet signatures, Arrow and Scalars 23.0.0 | Passed | `dotnet nuget verify --all` reported valid NuGet.org repository signatures. Not a source-to-binary reproducibility proof. |
| Scoped known-vulnerability query | Passed; no vulnerabilities reported | Successful query of resolved Storage direct/transitive packages using the NuGet feed. No complete repository or deferred-candidate audit is claimed. |

The successful dependency query used `--no-restore` against the freshly compiled resolved graph.
An initial auto-restore form returned “Restore failed”; it was not recorded as a successful audit.
An initial `dotnet run` build invocation also failed without actionable diagnostics; explicit
project build succeeded and the built probe was then executed. These tooling failures are
separate from the retained successful commands.

### Focused command

```bash
dotnet test tests/Meridian.Storage.Tests/Meridian.Storage.Tests.csproj \
  -c Release --disable-build-servers -m:1 /p:UseSharedCompilation=false \
  --filter 'FullyQualifiedName~AnalysisExportServiceTests|FullyQualifiedName~AnalysisArrowPrecisionTests' \
  --logger 'trx;LogFileName=arrow-final-focused.trx'
```

The linked source roster includes `Analysis*Tests.cs` in `Meridian.Storage.Tests`. The new suite
is not silently left in the monolithic test project. The probe is a separate explicit command,
not an automatic CI test; see its [run guide](../../../benchmarks/Meridian.ArrowExport.Probe/README.md).

### Financial and compatibility scenarios

| Scenario | Independent expectation / observed outcome |
| --- | --- |
| Amount above `2^53` | `9007199254740993.125` is preserved as a scaled integer coefficient, not rounded to a double. |
| CLR extremes in one column | Maximum decimal magnitude and `1e-28` require `Decimal256(57,28)`; raw little-endian signed integer decoding checks both coefficients. |
| Int64 limits and nulls | Both signed limits and an integer above `2^53` retain identity; pandas Arrow-backed columns preserve null without float conversion. |
| Scientific notation and boundaries | Exactly representable exponents/29-digit values accepted; underflow `1e-29`, overflow, excess significant digits and extreme exponents reject. |
| Late fractional values | Full-column inference prevents first-sample integer inference from losing fractions. |
| Missing versus zero | Null and absent known fields stay null; actual zero remains zero. |
| Currency | USD/EUR/JPY labels remain with rows; no aggregation or implied FX occurs. |
| Type/schema defects | Duplicate case-insensitive fields, numeric/text/Boolean mixtures and unknown later fields fail explicitly. |
| Timestamps | A later unparseable value remains text with its column instead of becoming an invented null. Existing timezone policy remains. |
| Invariant text tables | Numeric/date/basis-looking names remain supplied string fields; no new companion columns are invented. Empty text-schema provenance was verified by source inspection; separate ledger text-schema tests were not part of these 93 cases. |
| Failed replacement/cancellation | Existing output bytes survive invalid replacement; cancellation does not publish a partial output. |
| Consumer schema/version drift | Missing/legacy encoding, unknown schema, missing/unknown version, mixed producer versions and floating fields reject. Empty groups are ignored; all-empty selection rejects explicitly. |
| Decimal merge | Decimal128 scale widening and Int64-to-decimal conversion are checked through the actual PyArrow path, including widening to Decimal256. |

The C# oracle reads Arrow signed coefficient bytes with `BigInteger`; it does not merely feed
Arrow's CLR decimal reader back into Arrow's own writer. Native C#→PyArrow adds a different
implementation and explicit Python expectations. Neither test proves the original observations
are economically correct; it verifies the admitted value was transported without alteration.

## Review findings and resolution

Separate reviewers found: invalid escaped Python docstrings in the baseline raw template;
Int64/high-scale decimal concatenation failure; unsafe legacy floating-point concatenation;
missing metadata/empty table handling; mixed producer versions losing attribution; and invariant
text-table augmentation/type inference. All were corrected and independently rechecked. Final
readiness review additionally requested portable Python setup/version guidance and exact wording
for integral values outside Int64; both are now emitted with the export.

Research review corrected an overbroad QLNet/XIRR assertion, a stale Math.NET symbol, a vague
“incomplete records” rejection claim, generic upstream-test wording and partial-delivery status
for the consumer validation opportunity. Candidate counts, required fields, references, weights
and computed scores were checked independently. These corrections improve evidence accuracy;
they do not imply all 75 candidates were executed or approved for distribution.

## Measured resource costs

The probe used .NET 10.0.0, SDK 10.0.100, Debian 13 x64 and `DOTNET_PROCESSOR_COUNT=2`.
Each workload uses a deterministic synthetic JSONL source with an amount, quantity, sequence,
currency and synthetic flag. One warm-up precedes five measured runs. Allocation is cumulative
managed allocation; peak working set is for the whole process, not one case.

| Rows | Median elapsed | Range | Median allocated bytes | Output bytes |
| ---: | ---: | ---: | ---: | ---: |
| 10,000 | 286.4 ms | 269.8–313.8 ms | 45,576,896 | 472,842 |
| 100,000 | 1,142.1 ms | 1,106.7–1,274.5 ms | 422,657,720 | 4,714,122 |

Whole-process peak working set was **251,682,816 bytes**. Full source read, exact admission,
column inference, IPC serialization and staged filesystem replacement are included. Source
generation, cold host startup, network storage, other languages and production datasets are not.
There is no baseline timing comparison and no speedup claim. The result supports explicit
resource disclosure, not unbounded scalability. The inherited whole-group buffer is a concrete
future optimization target. [Raw runs](evidence/measurements.json).

The acquired functionality avoids implementing Arrow buffers, exact decimal coefficient
encoding, null bitmaps and IPC interoperability from scratch. Candidate effort savings are
judgment estimates. No measured development-time saving is reported.

## Repository and release gates

After rebasing, `verify-docs` exposed an existing-main orphan type-module failure from #4158.
The added type-only barrel export restores public module registration without changing the
validator, adding a standalone exception, duplicating declarations or moving runtime behavior.
A separate reviewer checked the exact repair: 87 modules, 2,103 exports, zero duplicate bindings,
zero orphan-module findings. Browser build/type validation covers this small integration repair.

`buildctl.py recommend-validation` was executed. Its transitive project graph recommends broad
consumer lanes; it explicitly says recommendations do not replace hosted final gates. The
focused Storage tests exercise the changed paths. Broad consumer suites were not represented
as locally executed. The standalone Python/probe files have no automatic test mapping; their
explicit conformance command provides the focused proof.

Complete maintained generation passed and converged in two passes, including browser governance, TypeScript/Vite build and every required documentation-automation step. Docker was unavailable for the explicitly advisory PlantUML renderer; no required check was bypassed. See the [generation receipt](evidence/generation-validation.json). Reviewed hashes cover Storage and the directly changed dashboard/ancestor UI modules. Final documentation-lane, whitespace and native pre-push outcomes are recorded in the draft PR delivery evidence. No skip flag, weakened
gate or updated unrelated reviewed-source baseline is permitted. Hosted quality/integration,
Windows and operator outcomes must be taken from the draft PR's current head, not inferred from
local compilation.

### Not executed or not applicable locally

| Check | Status / reason |
| --- | --- |
| Full solution, broad transitive consumers, Golden Path and Demo Smoke | Not executed locally for this scoped export change; hosted lanes remain authoritative. |
| Windows desktop build/WPF installed acceptance | Unavailable in the Linux environment; source wiring inspected, no GUI/Windows pass claimed. |
| Browser end-to-end acceptance | Not executed; existing shared endpoint/workflow inspected and unchanged. No new browser implementation. |
| PostgreSQL schema/integration | No schema, migration or database-backed authority changed; no PostgreSQL scenario was executed. |
| Live provider/FIX/execution conformance | Outside selected implementation; no live accounts, credentials, financial orders or funds used. |
| Arrow preview-specific assertion | Not separately exercised; the preview opts into the same tested exact admission helper. Browser numeric rendering is outside the wire-precision guarantee. |
| Missing Arrow assembly injection | Not executed. The existing export failure boundary was inspected; no new optional runtime is added. |
| Complete upstream test suites | Not executed; exact selected source/test/license files were inspected. |
| All-candidate transitive/security/license distribution review | Not performed; only selected resolved Arrow/Storage graph received the recorded audit. Future incorporation requires candidate-specific review. |
| Source-to-binary reproducible build | Not performed; repository signatures, exact package hashes and recorded source commit were checked. |
| Final installer/package notice inclusion | Project copy/pack configuration and built outputs checked; release artifacts still require operator verification. |
| Independent human approval | Outstanding by explicit user instruction. AI agent reviews are not human approval. |

The precision guarantee is scoped to Arrow analysis exports. Generic numeric CSV/XLSX/Parquet exports retain their prior binary floating-point parser; invariant text tables receive strings through a separate path. These other numeric formats need an independently scoped follow-up.

## Draft acceptance criteria

- Exact supported Int64/CLR-decimal values, nulls and currency labels survive native export and the
  generated consumer; deliberate discrepancies are detected independently.
- Incompatible values, schema drift and version/legacy uncertainty fail explicitly; prior output
  is preserved on failure and cancellation.
- Existing invariant text-table contracts and shared export surfaces remain compatible.
- Package pin, source identity, notices, parser/consumer limits and upgrade procedure are retained.
- Focused tests, reproducible native/consumer proof, measured costs and repository checks are
  reviewable; unavailable checks are explicitly distinguished.
- Hosted required gates and applicable Windows/operator acceptance pass on the reviewed head;
  independent human review is obtained before any separate merge authorization.

This document is a delivery/validation record, not a financial-model certification or authority
to merge. See the [assessment](README.md), [test receipt](evidence/test-summary.json) and
[component record](../../reference/third-party-components.md#apache-arrow-exact-financial-interchange).
