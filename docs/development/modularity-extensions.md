# Add a compiled extension

Start in a clean Meridian checkout with the repository .NET SDK and Python.
The commands below use synthetic data. Registration makes a definition visible
to a host. Execution, release and posting each have their own authorization.

## Create a review strategy

From the repository root, preview the outputs, create them and run the contract.

```sh
python3 build/python/cli/buildctl.py scaffold-strategy sample-income --dry-run
python3 build/python/cli/buildctl.py scaffold-strategy sample-income
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~SampleIncomeStrategyTests"
```

Choose a unique lowercase suffix with digits or single hyphens. The example ID
is `synthetic-sample-income`. This prefix keeps it separate from production IDs
such as the Designer's `options-payoff` revision 1. The generator writes
four new files and refuses to replace an existing one, including a case variant.
It leaves the running workstation unchanged.

| Directory | New file after generation | What to review |
| --- | --- | --- |
| [`src/Meridian.Strategies/Services`](../../src/Meridian.Strategies/Services/) | `SampleIncomeStrategyDefinitionProvider.cs` | Stable ID, opaque version, owner, required data and review mode. |
| [`src/Meridian.Ui.Shared/Services`](../../src/Meridian.Ui.Shared/Services/) | `SampleIncomeStrategyRegistration.cs` | One opt-in DI registration. It can be called twice. |
| [`tests/Meridian.Tests/Extensibility`](../../tests/Meridian.Tests/Extensibility/) | `SampleIncomeStrategyTests.cs` | Fixed dates and a synthetic completed-bars input, with the built-in registry. |
| [`docs/development`](./) | `strategy-sample-income.md` | The example's test, adoption and removal instructions. |

The inherited cases inject a duplicate provider and require an exception naming
the ID and revision. They remove each blocking input and check the exact
`dependency-missing` target. An unavailable revision must produce
`strategy-definition-missing`. The generated case requests paper validation
and expects `unsupported-mode`. Repeating one registration is safe. Providing a
second definition for the same ID and revision fails.

For a real definition, use `StrategyDefinitionContractTests` when at least one
input blocks validation. Override `Register`, `ValidRequest` and `CompleteInputs`.
Keep earlier versions available for replay. The composition owner opts into the
new provider before building the service provider. Keep the registry, validator
and dispatchers unchanged. Submit any new execution mode for separate review.
To discard this unpublished exercise, delete just the four files in the preview.

## Add a reconciliation check

Implement `IReconciliationCheckContributor` and register it alongside the existing
contributors. State the scope and cash classification explicitly. The ID must be
unique even when a built-in check has no comparable inputs. The service owns
eligibility, the F# comparison, continuity and commit.

Use `ReconciliationContributorContract.Verify` with normalized inputs, one
expected check ID and its scope. It reverses registration order, checks every
mandatory row and rejects duplicate and missing contributors. Add your own
fixtures for unavailable evidence, tolerance and first-observation identity.
See [the domain rules](../architecture/modularity-domain.md).

## Add a statement parser

Implement `IStatementConnector`. Supply a descriptor and a bounded probe.
Require explicit selection for competing matches. Provide a valid source, an
equivalent renamed source and competing formats to `StatementConnectorContract.VerifyAsync`.
It checks both registration orders, explicit resolution, duplicate IDs, records,
mapping and provenance on replay. Add invalid encoding, cancellation, size and
review tests for the format. Use the existing import workflow to commit.
See [ingestion and recovery](../architecture/modularity-ingestion.md).

Run the shipped examples together.

```sh
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~StrategyEngineValidationServiceTests|FullyQualifiedName~ReconciliationProjectionServiceTests|FullyQualifiedName~StatementImportServiceTests"
python3 tests/scripts/test_buildctl_strategy_scaffold.py
```

All three contracts are in [the test project](../../tests/Meridian.Tests/Extensibility/).
No assembly scanning, remote installation or runtime code loading is involved.
